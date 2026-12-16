using System.Text.Json.Nodes;

namespace Mixamp.Core;

public sealed record ArtistRelease(string Id,string Title,int Year,string Kind,string Cover,long Popularity=0)
{
    public string Caption => Year>0 ? $"{Year} · {Kind}" : Kind;
}

public sealed record ArtistOverview(Track[] Tracks,string[] Popular,ArtistRelease[] Releases)
{
    internal static ArtistOverview Build(Track[] tracks,Func<Track[],ArtistRelease> release)
    {
        var useListeners=tracks.Any(t=>t.ListenerCount>0);
        long Score(Track t)=>useListeners ? t.ListenerCount : t.PlayCount;
        var popular=tracks.Where(t=>Score(t)>0).OrderByDescending(Score).ThenByDescending(t=>t.PlayCount)
            .ThenBy(t=>t.Title,StringComparer.CurrentCultureIgnoreCase).DistinctBy(t=>t.Title,StringComparer.OrdinalIgnoreCase)
            .Take(5).Select(t=>t.Id).ToArray();
        var releases=tracks.Where(t=>t.AlbumId!="" && t.Album!="").GroupBy(t=>t.AlbumId)
            .Select(g=>release(g.ToArray()) with {Popularity=g.Max(Score)})
            .OrderByDescending(r=>r.Popularity).ThenByDescending(r=>r.Year)
            .ThenBy(r=>r.Title,StringComparer.CurrentCultureIgnoreCase).ThenBy(r=>r.Id,StringComparer.Ordinal).ToArray();
        return new(tracks,popular,releases);
    }

    internal static string Kind(string? value)
    {
        var types=(value??"").ToLowerInvariant().Split([';',',','/',' '],StringSplitOptions.RemoveEmptyEntries);
        if(types.Contains("compilation"))return "Compilation";
        if(types.Contains("ep"))return "EP";
        return types.Contains("single") ? "Single" : "Album";
    }
}

public sealed partial class Library
{
    public async Task<ArtistOverview> ArtistReleases(MusicCredit artist,CancellationToken ct)
    {
        var tracks=await CreditTracks(artist,ct);
        Dictionary<string,JsonNode> albums=[];
        foreach(var ids in tracks.Select(t=>t.AlbumId).Where(id=>id!="").Distinct().Chunk(64))
        {
            try
            {
                var result=await api.Call("/library/metadata/"+string.Join(",",ids.Select(E)),ct:ct);
                foreach(var album in result.Items("Metadata"))
                    if(album.Str("type")=="album" && (album.Str("librarySectionID")=="" || album.Str("librarySectionID")==scope.Library))
                        albums[album.Str("ratingKey")]=album;
            }
            catch(HttpRequestException ex) when(ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Forbidden)
            { /* Tracks can outlive their album metadata. */ }
        }
        return ArtistOverview.Build(tracks,group=>{
            var t=group[0];
            var album=albums.GetValueOrDefault(t.AlbumId);
            string type=album==null ? "" : string.Join(" ",album.Objects("Format").Concat(album.Objects("Subformat")).Select(n=>n.Str("tag")));
            var thumb=album==null ? "" : Track.CleanKey(album.Str("thumb"));
            int year=(int)(album?.Num("year")??0);
            return new(t.AlbumId,t.Album,year>0 ? year : t.Year,
                ArtistOverview.Kind(type),thumb.Length>0 ? thumb : t.Thumb);
        });
    }
}

public sealed partial class Store
{
    internal static string LocalReleaseType(TagLib.File audio)
    {
        if(audio.GetTag(TagLib.TagTypes.Id3v2) is TagLib.Id3v2.Tag { IsCompilation:true } ||
            audio.GetTag(TagLib.TagTypes.Apple) is TagLib.Mpeg4.AppleTag { IsCompilation:true } ||
            audio.GetTag(TagLib.TagTypes.Xiph) is TagLib.Ogg.XiphComment { IsCompilation:true })return "Compilation";
        return ArtistOverview.Kind(audio.Tag.MusicBrainzReleaseType);
    }

    public void RecordLocalPlay(string id)
    {
        using var db=Open(settings);
        Sql(db,"INSERT INTO local_plays SELECT id,1 FROM local_tracks WHERE id=$id ON CONFLICT(track) DO UPDATE SET plays=plays+1",
            ("$id",id)).ExecuteNonQuery();
    }

    public ArtistOverview LocalArtistReleases(MusicCredit artist,CancellationToken ct)
    {
        var tracks=artist.Ordered(LocalTracks());
        using var db=Open(settings);
        Dictionary<string,long> plays=[];
        using(var rows=Sql(db,"SELECT track,plays FROM local_plays").ExecuteReader())
            while(rows.Read())plays[rows.GetString(0)]=rows.GetInt64(1);
        return ArtistOverview.Build(tracks.Select(t=>t with {PlayCount=plays.GetValueOrDefault(t.Id)}).ToArray(),group=>{
            ct.ThrowIfCancellationRequested();
            var track=group[0];
            string? kind=group.Select(t=>t.ReleaseType).FirstOrDefault(type=>type!=null);
            string cover=group.FirstOrDefault(t=>t.HasEmbeddedCover==true)?.Id ?? "";
            // Older catalog entries have neither of these tag fields.
            if(kind==null || (cover=="" && group.Any(t=>t.HasEmbeddedCover==null)))
            {
                foreach(var legacy in group.Where(t=>t.ReleaseType==null || t.HasEmbeddedCover==null))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using var file=TagLib.File.Create(legacy.FilePath);
                        var type=LocalReleaseType(file);
                        bool hasCover=file.Tag.Pictures.Length>0;
                        Sql(db,"UPDATE local_tracks SET data=json_set(data,'$.ReleaseType',$type,'$.HasEmbeddedCover',json($pic)) WHERE id=$id AND json_extract(data,'$.ReleaseType') IS NULL",
                            ("$type",type),("$pic",hasCover?"true":"false"),("$id",legacy.Id)).ExecuteNonQuery();
                        kind??=type;
                        if(hasCover){cover=legacy.Id;break;}
                    }
                    catch(Exception ex) when(IsMediaReadError(ex)) { }
                }
            }
            return new(track.AlbumId,track.Album,track.Year,kind??"Album",cover);
        });
    }

    static bool IsMediaReadError(Exception ex)=>ex is IOException or UnauthorizedAccessException or TagLib.CorruptFileException or TagLib.UnsupportedFormatException;

    public byte[]? LocalCover(string id) => EmbeddedCover(() => LocalTrack(id).FilePath);

    static byte[]? EmbeddedCover(Func<string?> resolveFile)
    {
        try
        {
            if (resolveFile() is not { } path) return null;
            using var file=TagLib.File.Create(path);
            var pictures=file.Tag.Pictures;
            var cover=pictures.FirstOrDefault(p=>p.Type==TagLib.PictureType.FrontCover) ?? pictures.FirstOrDefault();
            return cover?.Data.Count is >0 and <=8*1024*1024 ? cover.Data.Data : null;
        }
        catch(Exception ex) when(IsMediaReadError(ex)){return null;}
    }
}
