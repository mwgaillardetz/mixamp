using System.Security.Cryptography;
using System.Text.Json;

namespace Mixamp.Core;

// Callers establish the approved path and hold their source and directory handles through Commit.
public sealed class Replacement(Store store, Scope scope, string id)
{
    record Entry(
        string Path,
        string Before,
        string After,
        string Temp,
        string Backup,
        string Change
    );

    string Key => "write/" + id;

    public void ClearVerifiedSource(string path, string digest)
    {
        var saved = store.Get(scope.Key, Key);
        if (string.IsNullOrEmpty(saved)) return;
        var entry = JsonSerializer.Deserialize<Entry>(saved)!;
        if (entry.Path == path && (entry.Before == digest || entry.After == digest))
            store.Set(scope.Key, Key, "");
    }

    public static string Digest(string path)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(f));
    }

    public string? Reconcile(string path, string change)
    {
        var value = store.Get(scope.Key, Key);
        if (string.IsNullOrEmpty(value))
            return null;
        var entry = JsonSerializer.Deserialize<Entry>(value)!;
        if (entry.Path != path)
            throw new IOException(
                "Mapping changed after a replacement. Review the backup at " + entry.Backup
            );
        string current = Digest(path);
        if (current == entry.After && entry.Change == change)
            return "Previously completed file change verified. Backup at " + entry.Backup;
        if (current != entry.After && current != entry.Before)
            throw new IOException(
                "External change or incomplete replacement. Review the backup at " + entry.Backup
            );
        store.Set(scope.Key, Key, "");
        return null;
    }

    public string Commit(
        string path,
        string before,
        string temp,
        string change,
        Action<string, string, string>? replace = null,
        Action<string,string>? recordBackup = null
    )
    {
        var entry = new Entry(path, before, Digest(temp), temp, temp + ".bak", change);
        if (Digest(path) != before)
            throw new IOException("Source changed during staging.");
        store.Set(scope.Key, Key, JsonSerializer.Serialize(entry));
        recordBackup?.Invoke(entry.Backup, entry.After);
        (replace ?? ((source, target, backup) => File.Replace(source, target, backup, false)))(
            temp,
            path,
            entry.Backup
        );
        if (Digest(path) != entry.After || Digest(entry.Backup) != before)
            throw new IOException(
                "Replacement acknowledgement uncertain. Backup at " + entry.Backup
            );
        return "Verified file tags and encoded frames. Backup at " + entry.Backup;
    }

    public string CommitTags(Track track, string path, string before, string temp, string change, string? batch,
        ArtistRelocation? move = null, Func<string,IDisposable>? pin = null)
    {
        long journal = 0;
        string backup = "", after = "";
        var result = Commit(path, before, temp, change, recordBackup:(saved,digest) =>
        {
            backup = saved; after = digest;
            if (batch != null)
                journal = store.Remember(scope,batch,"Edit file tags",new(track,"Tags",track.FilePath,saved,before,digest,path));
        });
        if (move == null) return result;
        try { move.Commit(store,scope,batch!,pin,after); }
        catch
        {
            if (Digest(path) == after && Digest(backup) == before)
            {
                File.Replace(backup,path,null);
                store.Forget(scope,journal);
                store.Set(scope.Key,Key,"");
            }
            throw;
        }
        return "Saved file tags and moved the track to " + move.To;
    }
}
