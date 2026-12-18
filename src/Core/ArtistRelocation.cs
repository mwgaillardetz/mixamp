namespace Mixamp.Core;

// The artist directory is the first component under the mapped music root.
// Preserve the physical album/disc layout even when Plex's album title differs.
public sealed record ArtistRelocation(Track Track, Mapping Mapping, string To, string Source, string Target, DateTime Modified)
{
    internal string? MatchAlbum { get; init; }
    public static string Destination(Track track, Mapping mapping, string artist)
    {
        var folder = MusicImport.PortableName(artist);
        if (folder.Length == 0) throw new IOException("Enter an artist name for the destination folder.");
        var parts = mapping.Parts(track.FilePath);
        bool albumAtRoot = parts.Length > 1 &&
            string.Equals(parts[0], MusicImport.PortableName(track.Album), StringComparison.OrdinalIgnoreCase) &&
            !new[] { track.Artist, track.ArtistDisplay }.Any(a => string.Equals(parts[0], MusicImport.PortableName(a), StringComparison.OrdinalIgnoreCase));
        var tail = parts.Length == 1 || albumAtRoot ? parts : parts[1..];
        return mapping.ServerPath([folder,..tail]);
    }

    static string Resolve(string path, Mapping[] maps, bool missing) => OperatingSystem.IsWindows()
        ? MappedFiles.Resolve(path, maps, missing) : MappedFiles.ResolveMount(path, MappedFiles.Match(path, maps));

    public static Dictionary<string,ArtistRelocation> Plan(Store store, Scope scope, IEnumerable<Track> tracks, string? artist, string? albumArtist = null)
    {
        var plans = new Dictionary<string,ArtistRelocation>();
        if (artist == null && albumArtist == null) return plans;
        var maps = Mixamp.Core.Mapping.Saved(store, scope);
        var settings = OperatingSystem.IsWindows() ? "Library → Settings…" : "Mixamp → Settings…";
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var track in tracks)
        {
            var name = albumArtist == null
                ? Track.ArtistCredit(artist!.Trim(), track.Artist)
                : Track.ArtistCredit(albumArtist.Trim(), artist?.Trim() ?? track.Performer);
            if (name == (albumArtist == null ? track.ArtistDisplay : track.AlbumArtistDisplay)) continue;
            if (track.Parts.Length != 1) throw new IOException("The track must have one mapped audio file: " + track.Title);
            if (maps.Length == 0) throw new IOException($"Open {settings} and connect the music folder under Library to move the audio file when changing its artist.");
            var map = MappedFiles.Match(track.FilePath, maps);
            var source = Resolve(track.FilePath, maps, false);
            var to = Destination(track, map, name);
            if (MappedFiles.Match(to, maps) != map) throw new IOException("The destination belongs to another mapping.");
            var target = Resolve(to, maps, true);
            if (target == source) continue;
            var file = new FileInfo(source);
            if (!file.Exists) throw new IOException($"Could not find {source}. Check the music folder under Library in {settings}");
            if (file.Length != track.Parts[0].Size) throw new IOException($"Size mismatch for {source}. Plex reports {track.Parts[0].Size:N0} bytes, the shared file has {file.Length:N0}. Sync and reopen Edit.");
            if (!sources.Add(source) || !targets.Add(target) || Path.Exists(target))
                throw new IOException("The destination is occupied or the selection has conflicting file paths: " + target);
            plans.Add(track.Id, new(track, map, to, source, target, file.LastWriteTimeUtc));
        }
        return plans;
    }

    public void Commit(Store store, Scope scope, string batch, Func<string,IDisposable>? pin = null, string? editedDigest = null)
    {
        var maps = Mixamp.Core.Mapping.Saved(store, scope);
        if (MappedFiles.Match(To,maps) != Mapping || Resolve(Track.FilePath,maps,false) != Source || Resolve(To,maps,true) != Target)
            throw new IOException("The share mapping changed. Reopen Edit.");
        using var sourceLease = pin?.Invoke(Source);
        var file = new FileInfo(Source);
        long size = file.Length;
        var modified = file.LastWriteTimeUtc;
        if (editedDigest == null && (size != Track.Parts[0].Size || modified != Modified))
            throw new IOException("The audio file changed. Reopen Edit.");
        var hash = Replacement.Digest(Source);
        if (editedDigest != null && hash != editedDigest) throw new IOException("The edited file changed before the move.");
        var dir = Path.GetFullPath(Mapping.Share);
        foreach (var part in Path.GetRelativePath(dir, Path.GetDirectoryName(Target)!).Split(Path.DirectorySeparatorChar))
        {
            dir = Path.Combine(dir, part);
            using var parent = pin?.Invoke(dir);
            Directory.CreateDirectory(dir);
        }
        using var targetLease = pin?.Invoke(Target);
        if (Resolve(To,maps,true) != Target || Path.Exists(Target)) throw new IOException("Destination already occupied: " + Target);
        file.Refresh();
        if (Resolve(Track.FilePath,maps,false) != Source || file.Length != size || file.LastWriteTimeUtc != modified)
            throw new IOException("The source changed before the move.");
        var movedTrack = Track with { Parts = [Track.Parts[0] with { Size = size }] };
        new Replacement(store,scope,Track.Id).ClearVerifiedSource(Source,hash);
        var id = store.Remember(scope,batch,MatchAlbum==null ? "Edit track artist" : "Fix match",
            new(movedTrack,"Move",Track.FilePath,To,hash,hash,Source,Target){MatchAlbum=MatchAlbum});
        try { Replacement.MoveVerified(Source,Target,hash); }
        catch (UnverifiedMoveException) { throw; }
        catch { store.Forget(scope,id); throw; }
    }
}
