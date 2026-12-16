namespace Mixamp.Core;

public sealed partial class Library
{
    public async Task<Track> InspectorTrack(string id, CancellationToken ct)
    {
        var track = await api.Fresh(id,ct);
        if (track.LibraryId != scope.Library) throw new IOException("Select a track in the connected library.");
        if (track.AlbumId.Length == 0 || track.Thumb.Length != 0 && track.Album.Length != 0) return track;
        try
        {
            var album = await ReadAlbumCover(track.AlbumId,ct);
            return track with
            {
                Thumb = track.Thumb.Length == 0 ? album.Thumb : track.Thumb,
                Album = track.Album.Length == 0 ? album.Title : track.Album
            };
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            return track; // Album art is optional; keep the playback controls available.
        }
    }
}

public sealed partial class Store
{
    // Local IDs are derived from paths; Navidrome IDs include their server and user.
    // Plex rating keys, by contrast, are only unique within a server.
    static string FavoriteScope(Scope scope, string id) =>
        id.StartsWith("local-", StringComparison.Ordinal) || id.StartsWith("nav:", StringComparison.Ordinal)
            ? "installation" : scope.Key;

    public bool IsFavorite(Scope scope, string id) => Get(FavoriteScope(scope,id), "favorite/"+id) == "on";

    public void SetFavorite(Scope scope, string id, bool favorite)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Choose a track first.");
        Set(FavoriteScope(scope,id), "favorite/"+id, favorite ? "on" : "off");
    }

    public long? LocalPlays(string id)
    {
        if (!id.StartsWith("local-", StringComparison.Ordinal)) return null;
        using var db = Open(settings);
        return Sql(db, "SELECT plays FROM local_plays WHERE track=$id", ("$id",id)).ExecuteScalar() as long? ?? 0;
    }

    // Never open a path supplied by the web UI or a remote media server.
    string? InspectorFile(Scope scope, string id) => id.StartsWith("local-", StringComparison.Ordinal)
        ? LocalTrack(id).FilePath : new OfflineLibrary(this,scope).Get(id)?.File;

    public byte[]? InspectorCover(Scope scope, string id) => EmbeddedCover(() => InspectorFile(scope,id));

    public async Task<string> LyricsAsync(Scope scope, string id, Plex? plex, Navidrome? nav, CancellationToken ct)
    {
        if (id.StartsWith("nav:", StringComparison.Ordinal))
            return nav == null ? "" : await nav.Lyrics(id,ct);

        var lyrics = await Task.Run(() =>
        {
            try
            {
                if (InspectorFile(scope,id) is not { } path) return "";
                using var file = TagLib.File.Create(path);
                return file.Tag.Lyrics?.Trim() ?? "";
            }
            catch (Exception ex) when (IsMediaReadError(ex)) { return ""; }
        }, ct);
        if (lyrics.Length != 0 || plex == null || id.StartsWith("local-",StringComparison.Ordinal)) return lyrics;
        return await plex.Lyrics(id,scope.Library,ct);
    }
}
