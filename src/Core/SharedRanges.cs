using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mixamp.Core;

public sealed partial class Store
{
    // A single, replaceable document per recording. Never put a Plex path, token,
    // account name or database on the share. A reset is an explicit empty range.
    sealed record SharedRange(int Version, string Key, Cue Range);
    static string CueKey(Track track) => $"cue/{track.Id}/{track.Identity}";

    static string RangePath(string root, Scope scope, string key, bool create)
    {
        if (!Path.IsPathFullyQualified(root)) throw new IOException("Choose a mounted music folder.");
        root = Path.GetFullPath(root);
        // Do not recreate a missing mount point or follow a redirect out of the share.
        for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
            CheckDirectory(dir.FullName);
        foreach (var name in new[] { ".mixamp", "playback-ranges" })
        {
            root = Path.Combine(root, name);
            if (create) Directory.CreateDirectory(root);
            CheckDirectory(root);
        }
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope.Key + "\n" + key)));
        return Path.Combine(root, hash + ".json");

        static void CheckDirectory(string path)
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("The playback range folder must be a direct directory.");
        }
    }

    static Cue? ReadRange(string path, long duration)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException("Unexpected playback range file.");
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length > 4096) throw new IOException("Unexpected playback range size.");
            var record = JsonSerializer.Deserialize<SharedRange>(file);
            if (record is not { Version: 1, Range: not null } || record.Key != Path.GetFileNameWithoutExtension(path))
                throw new IOException("Unrecognized playback range.");
            record.Range.Validate(duration);
            return record.Range;
        }
        catch (FileNotFoundException) { return null; }
    }

    // A disconnected SMB share can stall a filesystem call much longer than the
    // player can wait. Bound both the wait and the number of outstanding probes.
    readonly SemaphoreSlim rangeReads = new(4);

    public async Task<(Cue Cue, bool VerifyIdentity)> FindCueAsync(Scope scope, Track track,
        CancellationToken ct = default, Cue? downloaded = null)
    {
        ct.ThrowIfCancellationRequested();
        var key = CueKey(track);
        var folder = RangeRoot(scope, track);
        if ((!folder.IsCompletedSuccessfully || folder.Result != null) && rangeReads.Wait(0))
        {
            var probe = Task.Run(async () =>
            {
                try
                {
                    var root = await folder.ConfigureAwait(false);
                    return root == null ? null : ReadRange(RangePath(root, scope, key, false), track.Duration);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
                {
                    return null; // Unavailable or invalid metadata must not stop playback.
                }
                finally { rangeReads.Release(); }
            });
            try
            {
                var shared = await probe.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                if (shared != null)
                {
                    string json = JsonSerializer.Serialize(shared);
                    if (Get(scope.Key, key) != json) Set(scope.Key, key, json);
                    return (shared, false);
                }
            }
            catch (TimeoutException) { }
        }
        if (downloaded != null)
            return (Get(scope.Key, key) is string json ? JsonSerializer.Deserialize<Cue>(json)! : downloaded, false);
        var local = FindLocalCue(scope, track, out bool verify);
        return (local, verify);
    }

    public Cue FindCue(Scope scope, Track track, out bool verifyIdentity)
    {
        var result = FindCueAsync(scope, track).GetAwaiter().GetResult();
        verifyIdentity = result.VerifyIdentity;
        return result.Cue;
    }

    public void SaveCue(Scope scope, Track track, Cue cue) => SaveRange(scope, track, cue, null);

    public Task SaveCueAsync(Scope scope, Track track, Cue cue, Cue expected) =>
        Task.Run(() => SaveRange(scope, track, cue, expected));

    public Task<bool> SaveRangeAsync(Scope scope, Track track, Cue before, Cue cue, string batch) =>
        Task.Run(() =>
        {
            bool shared = SaveRange(scope, track, cue, before);
            if (before != cue)
                Remember(scope, batch, "Edit playback range", new(track, "Cue", "", "",
                    JsonSerializer.Serialize(before), JsonSerializer.Serialize(cue)));
            return shared;
        });

    bool SaveRange(Scope scope, Track track, Cue cue, Cue? expected)
    {
        cue.Validate(track.Duration);
        string key = CueKey(track);
        var root = RangeRoot(scope, track).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        if (root != null)
        {
            try
            {
                var path = RangePath(root, scope, key, true);
                // CreateNew reserves this recording while checking for a conflicting
                // edit. Rename in the same directory so readers never see partial JSON.
                string temp = path + ".tmp";
                var writer = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                try
                {
                    using (writer)
                    {
                        var current = ReadRange(path, track.Duration);
                        if (expected != null && current != null && current != expected)
                            throw new InvalidOperationException("The shared playback range changed. Reopen the track before saving.");
                        JsonSerializer.Serialize(writer, new SharedRange(1, Path.GetFileNameWithoutExtension(path), cue));
                        writer.Flush(true);
                    }
                    File.Move(temp, path, overwrite:true);
                }
                catch
                {
                    // After a successful rename the temp name can belong to another client.
                    File.Delete(temp);
                    throw;
                }
            }
            catch (InvalidOperationException ex) { throw new IOException(ex.Message, ex); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                throw new IOException("Could not save the shared playback range. Check the music folder, write access and .mixamp files, then retry.", ex);
            }
        }
        Set(scope.Key, key, JsonSerializer.Serialize(cue));
        return root != null;
    }
}
