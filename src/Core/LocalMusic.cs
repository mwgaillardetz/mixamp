using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mixamp.Core;

public sealed record LocalPlaylist(string Id, string Name);

public sealed partial class Store
{
    static void InitializeLocalMusic(SqliteConnection db) => Sql(db, """
        CREATE TABLE IF NOT EXISTS local_tracks(id TEXT PRIMARY KEY, data TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS local_playlists(id TEXT PRIMARY KEY, name TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS local_plays(track TEXT PRIMARY KEY REFERENCES local_tracks(id) ON DELETE CASCADE, plays INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS local_members(playlist TEXT REFERENCES local_playlists(id) ON DELETE CASCADE,
            track TEXT REFERENCES local_tracks(id) ON DELETE CASCADE, PRIMARY KEY(playlist,track));
        """).ExecuteNonQuery();

    static string LocalId(string value) => "local-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static bool IsLocal(Track track) => track.Id.StartsWith("local-", StringComparison.Ordinal);

    public void AddLocalFiles(IEnumerable<string> files)
    {
        var tracks = new List<Track>();
        foreach (var file in files.Distinct())
        {
            var path = Path.GetFullPath(file);
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (!MusicImport.Extensions.Contains(ext)) throw new IOException("Unsupported audio file: " + path);
            using var audio = TagLib.File.Create(path);
            if (!audio.Properties.MediaTypes.HasFlag(TagLib.MediaTypes.Audio)) throw new IOException("No audio in " + path);
            var tag = audio.Tag;
            string performer = tag.FirstPerformer ?? "", artist = tag.FirstAlbumArtist ?? performer, album = tag.Album ?? "";
            string artistId = artist.Length == 0 ? "" : LocalId(artist.ToUpperInvariant());
            string albumId = album.Length == 0 ? "" : LocalId(JsonSerializer.Serialize(new[]{artistId,album.ToUpperInvariant()}));
            var id = LocalId(OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path);
            tracks.Add(new(id,string.IsNullOrWhiteSpace(tag.Title) ? Path.GetFileNameWithoutExtension(path) : tag.Title,
                performer,artist,album,albumId,artistId,(int)tag.Disc,(int)tag.Track,(int)tag.Year,
                (long)audio.Properties.Duration.TotalMilliseconds,string.Join(", ",tag.Genres),ext[1..],audio.Properties.AudioBitrate,"",
                 [new("", "", path, new FileInfo(path).Length, ext[1..])]) { ReleaseType=LocalReleaseType(audio),
                     HasEmbeddedCover=tag.Pictures.Length>0, AddedAt=DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
        }
        using var db = Open(settings);
        using var tx = db.BeginTransaction();
        foreach (var track in tracks)
            Sql(db,"""
                INSERT INTO local_tracks VALUES($id,$data) ON CONFLICT(id) DO UPDATE SET
                data=json_set(excluded.data,'$.AddedAt',json_extract(local_tracks.data,'$.AddedAt'))
                """,
                ("$id",track.Id),("$data",JsonSerializer.Serialize(track))).ExecuteNonQuery();
        tx.Commit();
    }

    public bool HasLocalMusic
    {
        get { using var db=Open(settings);return Sql(db,"SELECT 1 FROM local_tracks LIMIT 1").ExecuteScalar()!=null; }
    }

    public Track[] LocalTracks(string playlist = "")
    {
        using var db = Open(settings);
        using var rows = Sql(db,playlist == "" ? "SELECT data FROM local_tracks ORDER BY json_extract(data,'$.Title') COLLATE NOCASE,id"
            : "SELECT data FROM local_members m JOIN local_tracks t ON t.id=m.track WHERE m.playlist=$p ORDER BY m.rowid",
            ("$p",playlist)).ExecuteReader();
        List<Track> tracks = [];
        while (rows.Read()) tracks.Add(JsonSerializer.Deserialize<Track>(rows.GetString(0))!);
        return tracks.ToArray();
    }

    public Track LocalTrack(string id)
    {
        using var db = Open(settings);
        var data = Sql(db,"SELECT data FROM local_tracks WHERE id=$id",("$id",id)).ExecuteScalar() as string;
        return data == null ? throw new IOException("This track is no longer in the Local library.") : JsonSerializer.Deserialize<Track>(data)!;
    }

    public LocalPlaylist[] LocalPlaylists()
    {
        using var db = Open(settings);
        using var rows = Sql(db,"SELECT id,name FROM local_playlists ORDER BY name COLLATE NOCASE,id").ExecuteReader();
        List<LocalPlaylist> playlists = [];
        while (rows.Read()) playlists.Add(new(rows.GetString(0),rows.GetString(1)));
        return playlists.ToArray();
    }

    public string CreateLocalPlaylist(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new IOException("Enter a playlist name.");
        using var db = Open(settings);
        string id = Guid.NewGuid().ToString("N");
        Sql(db,"INSERT INTO local_playlists VALUES($id,$name)",("$id",id),("$name",name.Trim())).ExecuteNonQuery();
        return id;
    }

    public void UpdateLocalPlaylist(string playlist, IEnumerable<string> tracks, bool remove = false)
    {
        using var db = Open(settings);
        Sql(db,"PRAGMA foreign_keys=ON").ExecuteNonQuery();
        using var tx = db.BeginTransaction();
        foreach (var id in tracks)
            Sql(db,remove ? "DELETE FROM local_members WHERE playlist=$p AND track=$id"
                : "INSERT INTO local_members VALUES($p,$id) ON CONFLICT DO NOTHING",("$p",playlist),("$id",id)).ExecuteNonQuery();
        tx.Commit();
    }

    public void DeleteLocalPlaylist(string playlist)
    {
        using var db = Open(settings);
        Sql(db,"PRAGMA foreign_keys=ON").ExecuteNonQuery();
        Sql(db,"DELETE FROM local_playlists WHERE id=$id",("$id",playlist)).ExecuteNonQuery();
    }

    public void RemoveLocalMusic(IEnumerable<string> tracks)
    {
        using var db = Open(settings);
        Sql(db,"PRAGMA foreign_keys=ON").ExecuteNonQuery();
        using var tx = db.BeginTransaction();
        foreach (var id in tracks) Sql(db,"DELETE FROM local_tracks WHERE id=$id",("$id",id)).ExecuteNonQuery();
        tx.Commit();
    }
}

public sealed record MusicCredit(string Kind, string Id, string Name, bool Local)
{
    public static MusicCredit? For(Track track, string field)
    {
        bool local = Store.IsLocal(track);
        var (kind,id,name) = field switch {
            "album" => ("Album", track.AlbumId, track.Album),
            "performer" when !string.Equals(track.ArtistDisplay,track.AlbumArtistDisplay,StringComparison.OrdinalIgnoreCase)
                => ("Performer",track.ArtistDisplay,track.ArtistDisplay),
            _ => ("Artist", track.ArtistId, track.AlbumArtistDisplay)
        };
        return string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) ? null : new(kind,id,name,local);
    }

    public bool Matches(Track track) => Kind switch {
        "Album" => track.AlbumId == Id,
        "Artist" => track.ArtistId == Id,
        "Performer" => string.Equals(track.ArtistDisplay,Name,StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    public Track[] Ordered(IEnumerable<Track> tracks) => tracks.Where(Matches)
        .OrderBy(t=>t.Album,StringComparer.CurrentCultureIgnoreCase).ThenBy(t=>t.AlbumId,StringComparer.Ordinal)
        .ThenBy(t=>t.Disc).ThenBy(t=>t.Number).ThenBy(t=>t.Title,StringComparer.CurrentCultureIgnoreCase).ToArray();
}
