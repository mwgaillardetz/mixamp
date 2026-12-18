namespace Mixamp.Core;

public sealed partial class Store
{
    // Discovery is scoped to this connection, not permission to move or tag files.
    // Re-derive on reconnect: a NAS can mount at a different path next time.
    sealed class RangeFolders(Scope scope, string[] roots, bool owned, Func<string, Track, Task<Mapping?>>? locate)
    {
        public readonly Scope Scope = scope;
        readonly string[] rootsByLength = roots.OrderByDescending(r => r.Length).ToArray();
        readonly Dictionary<string, (string? Import, Task<string?> Probe, long Started)> probes = new();

        public string? Root(Track track) =>
            rootsByLength.FirstOrDefault(root => Mapping.Contains(root, track.FilePath));

        public Task<string?> Resolve(string root, Track track, string? import)
        {
            if ((!owned && import == null) || track.Parts is not [{ Size: > 0 }])
                return Task.FromResult<string?>(null);
            lock (probes)
            {
                // Coalesce the first page, inspector and playback. Retry failed
                // discovery after a short delay in case the mount comes online.
                long now = Environment.TickCount64;
                if (probes.TryGetValue(root, out var prior) && prior.Import == import &&
                    (!prior.Probe.IsCompleted || now - prior.Started < 30000 ||
                     prior.Probe.IsCompletedSuccessfully && prior.Probe.Result != null))
                    return prior.Probe;
                var probe = Task.Run(() => Discover(root, track, import));
                probes[root] = (import, probe, now);
                return probe;
            }
        }

        async Task<string?> Discover(string root, Track track, string? import)
        {
            bool Matches(Mapping map) => map.MapsRoot(root) && Path.IsPathFullyQualified(map.Share)
                && ShareDiscovery.Matches(map, [track]);
            try
            {
                if (import != null && Matches(new(root, import))) return import;
                if (!owned || root.Split('/', '\\').Any(p => p is "." or "..")) return null;
                // A server-provided UNC path must pass platform SMB policy before
                // any filesystem call, including checking whether the path exists.
                if (SmbFolder.FromRoot(root) == null && Path.IsPathFullyQualified(root)
                    && (!OperatingSystem.IsWindows() || root[1] == ':')
                    && Path.GetDirectoryName(root) != null && Matches(new(root, root)))
                    return root;
                if (locate == null) return null;
                var found = await locate(root, track).ConfigureAwait(false);
                return found != null && Matches(found) ? found.Share : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or OperationCanceledException or TimeoutException or FormatException
                or System.Net.Sockets.SocketException or System.Runtime.InteropServices.ExternalException)
            {
                return null;
            }
        }
    }

    volatile RangeFolders? rangeFolders;

    public void ConfigureRangeFolders(Scope scope, string[] roots, bool owned,
        Func<string, Track, Task<Mapping?>>? locate = null) =>
        rangeFolders = new(scope, roots, owned, locate);

    Task<string?> RangeRoot(Scope scope, Track track)
    {
        if (track.FilePath.Length == 0) return Task.FromResult<string?>(null);
        var map = Mapping.Saved(this, scope)
            .Where(m => Mapping.Contains(m.ServerRoot, track.FilePath))
            .MaxBy(m => m.ServerRoot.Length);
        if (map != null) return Task.FromResult<string?>(map.Share);
        var setup = rangeFolders;
        if (setup?.Scope != scope || setup.Root(track) is not string root)
            return Task.FromResult<string?>(null);
        return setup.Resolve(root, track, Get(scope.Key, "import-folder:" + root));
    }

    // The compact setup index omits file paths. Use the first full song page
    // without fetching extra tracks or blocking startup on a network mount.
    void WarmRangeFolders(Scope scope, SongPage page)
    {
        var setup = rangeFolders;
        if (setup?.Scope != scope) return;
        foreach (var track in page.Tracks.Where(t => t.Parts is [{ Size: > 0 }]).DistinctBy(setup.Root))
            _ = RangeRoot(scope, track);
    }
}
