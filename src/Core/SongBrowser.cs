using System.Text.Json.Nodes;

namespace Mixamp.Core;

public sealed record SongPage(List<Track> Tracks,int? Total,bool More)
{
    public const int Size = 128;
}

public sealed partial class Library
{
    public async Task<SongPage> Songs(int offset,string column,bool descending,string search,CancellationToken ct=default,string searchField="")
    {
        if (offset<0) throw new ArgumentOutOfRangeException(nameof(offset));
        string field=column.ToLowerInvariant() switch {
            "title"=>"track.titleSort", "artistdisplay"=>"track.originalTitle", "artist"=>"artist.titleSort",
            "album"=>"album.titleSort", "disc"=>"track.parentIndex", "number"=>"track.index", "year"=>"album.year",
            "length"=>"track.duration", "genre"=>"track.genre", "filepath"=>"track.file",
            "format"=>"track.audioCodec", "bitrate"=>"track.bitrate", _=>throw new ArgumentException("Unknown sort column.")
        };
        var path=$"/library/sections/{E(scope.Library)}/all?type=10&sort={field}:{(descending?"desc":"asc")}";
        var terms=MusicSearch.Words(search);
        if(terms.Length>0)
        {
            string? key = searchField switch { "" => null, "title" => "track.title", "artist" => "artist.title",
                "album" => "album.title", _ => throw new ArgumentException("Unknown search field.") };
            var groups=terms.Select(E).Select(term=>key != null ? $"{key}={term}" :
                $"push=1&track.title={term}&or=1&album.title={term}&or=1&artist.title={term}&pop=1");
            path+="&"+string.Join("&and=1&",groups);
        }
        if(column.Equals("artist",StringComparison.OrdinalIgnoreCase) || column.Equals("artistDisplay",StringComparison.OrdinalIgnoreCase))
            return await ArtistPage(path.Replace($"sort={field}:{(descending?"desc":"asc")}","sort=id"),offset,
                column.Equals("artistDisplay",StringComparison.OrdinalIgnoreCase),descending,ct).ConfigureAwait(false);
        List<Track> tracks=[];
        int? total=null;
        while(tracks.Count<SongPage.Size)
        {
            int start=checked(offset+tracks.Count), size=SongPage.Size-tracks.Count;
            JsonNode page;
            try { page=await api.Call($"{path}&X-Plex-Container-Start={start}&X-Plex-Container-Size={size}",ct:ct); }
            catch(HttpRequestException ex) when(ex.StatusCode==System.Net.HttpStatusCode.BadRequest)
            { throw new IOException($"Plex could not apply this search or the {column} sort. Try another column or search.",ex); }
            var rows=page.Items("Metadata").ToArray();
            if (page["offset"]!=null && page.Num("offset")!=start || rows.Length>size)
                throw new IOException("Plex did not return the requested range.");
            if (page["totalSize"]!=null) total=checked((int)page.Num("totalSize"));
            if(total<0 || rows.Length>0 && (long)start+rows.Length>total)
                throw new IOException("The library changed during browsing. Refresh Songs.");
            tracks.AddRange(rows.Select(Track.Read));
            if(rows.Length==0 || start+rows.Length>=total || total==null && rows.Length<size)break;
        }
        bool more=total is int count ? offset+tracks.Count<count : tracks.Count==SongPage.Size;
        if(more && tracks.Count<SongPage.Size)throw new IOException("Plex returned an incomplete range of tracks.");
        return new(tracks,total,more);
    }

    readonly SemaphoreSlim artistGate=new(1);
    (string Path,bool Performer,bool Descending) artistSort;
    string[] artistIds=[];

    async Task<SongPage> ArtistPage(string path,int offset,bool performer,bool descending,CancellationToken ct)
    {
        // Plex's artist sort title and optional originalTitle can differ from the displayed credit.
        // Order lightweight entries globally, then fetch media details only for the visible page.
        string[] ids;
        await artistGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if(offset==0 || artistSort!=(path,performer,descending))
            {
                List<(string Id,string Artist,string Title)> rows=[];
                const int batch=1024;
                int? total=null;
                while(true)
                {
                    var page=await api.Call($"{path}&includeFields=ratingKey,grandparentTitle,originalTitle,title&excludeElements=Media&X-Plex-Container-Start={rows.Count}&X-Plex-Container-Size={batch}",ct:ct).ConfigureAwait(false);
                    if(page["offset"]!=null && page.Num("offset")!=rows.Count)
                        throw new IOException("The artist index changed. Refresh Songs.");
                    if(page["totalSize"]!=null)
                    {
                        int count=checked((int)page.Num("totalSize"));
                        if(total!=null && total!=count)throw new IOException("The library changed. Refresh Songs.");
                        total=count;
                    }
                    var before=rows.Count;
                    foreach(var n in page.Items("Metadata"))
                    {
                        string artist=n.Str("originalTitle");
                        if(!performer || artist.Length==0)artist=n.Str("grandparentTitle");
                        rows.Add((n.Str("ratingKey"),artist,n.Str("title")));
                    }
                    if(rows.Count==total || total==null && rows.Count-before<batch)break;
                    if(rows.Count==before || rows.Count>total)throw new IOException("Plex returned an incomplete artist index.");
                }
                var comparer=StringComparer.CurrentCultureIgnoreCase;
                var ordered=descending?rows.OrderByDescending(t=>t.Artist,comparer):rows.OrderBy(t=>t.Artist,comparer);
                ids=ordered.ThenBy(t=>t.Title,comparer).ThenBy(t=>t.Id,StringComparer.Ordinal).Select(t=>t.Id).ToArray();
                if(ids.Any(string.IsNullOrEmpty) || ids.Distinct().Count()!=ids.Length)throw new IOException("Track IDs changed. Refresh Songs.");
                artistIds=ids;artistSort=(path,performer,descending);
            }
            ids=artistIds;
        }
        finally{artistGate.Release();}
        List<Track> tracks=[];
        foreach(var chunk in ids.Skip(offset).Take(SongPage.Size).Chunk(64))
        {
            var page=await api.Call("/library/metadata/"+string.Join(",",chunk.Select(E)),ct:ct).ConfigureAwait(false);
            var byId=page.Items("Metadata").Select(Track.Read).ToDictionary(t=>t.Id);
            foreach(var id in chunk)
            {
                if(!byId.TryGetValue(id,out var track) || track.LibraryId.Length>0 && track.LibraryId!=scope.Library)
                    throw new IOException("The library changed. Refresh Songs.");
                tracks.Add(track);
            }
        }
        return new(tracks,ids.Length,(long)offset+tracks.Count<ids.Length);
    }

    public async Task<Cue> PlaybackCue(Store store,Track track,CancellationToken ct=default)
    {
        var cue=store.FindCue(scope,track,out bool verifyIdentity);
        if (!verifyIdentity) return cue;
        var matches=await api.Call($"/library/sections/{E(scope.Library)}/all?type=10&guid={E(track.Guid)}&X-Plex-Container-Size={SongPage.Size}",ct:ct);
        var rows=matches.Items("Metadata").ToArray();
        if (matches["totalSize"]==null || matches.Num("totalSize")!=rows.Length) return new();
        var same=rows.Select(Track.Read).Where(t=>t.Identity==track.Identity).ToArray();
        return same.Length==1 && same[0].Id==track.Id ? cue : new();
    }
}
