using System.Text.Json.Nodes;
using System.Collections.Concurrent;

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
        bool artist = IsArtistColumn(column);
        var path = SongPath(column,descending,search,searchField);
        if(artist)
            return await ArtistPage(path,offset,column.Equals("artistDisplay",StringComparison.OrdinalIgnoreCase),descending,ct).ConfigureAwait(false);
        return await ReadVisiblePage(path,offset,start=>ReadSongsPage(path,column,start,ct)).ConfigureAwait(false);
    }

    static bool IsArtistColumn(string column) => column.ToLowerInvariant() is "artist" or "artistdisplay";

    string SongPath(string column, bool descending, string search, string searchField)
    {
        string field=column.ToLowerInvariant() switch {
            "title"=>"track.titleSort", "artistdisplay"=>"track.originalTitle", "artist"=>"artist.titleSort",
            "album"=>"album.titleSort", "disc"=>"track.parentIndex", "number"=>"track.index", "year"=>"album.year",
            "length"=>"track.duration", "genre"=>"track.genre", "filepath"=>"track.file",
            "addedat"=>"track.addedAt",
            "format"=>"track.audioCodec", "bitrate"=>"track.bitrate", _=>throw new ArgumentException("Unknown sort column.")
        };
        var order = IsArtistColumn(column) ? "id" : field + (descending ? ":desc" : ":asc");
        var path=$"/library/sections/{E(scope.Library)}/all?type=10&sort={order}";
        var terms=MusicSearch.Words(search);
        if(terms.Length>0)
        {
            string? key = searchField switch { "" => null, "title" => "track.title", "artist" => "artist.title",
                "album" => "album.title", _ => throw new ArgumentException("Unknown search field.") };
            var groups=terms.Select(E).Select(term=>key != null ? $"{key}={term}" :
                $"push=1&track.title={term}&or=1&album.title={term}&or=1&artist.title={term}&pop=1");
            path+="&"+string.Join("&and=1&",groups);
        }
        return path;
    }

    public async Task<Track[]> CreditTracks(MusicCredit credit, CancellationToken ct = default)
    {
        if (credit.Kind == "Album") return await ReadAlbumQueue(credit.Id,ct);
        List<Track> tracks = [];
        if (credit.Kind == "Artist")
        {
            var path = $"/library/sections/{E(scope.Library)}/all?type=10&artist.id={E(credit.Id)}&sort=id";
            for (int offset = 0;;)
            {
                var page = await ReadSongsPage(path,"artist",offset,ct);
                tracks.AddRange(page.Tracks);
                if (!page.More) break;
                offset += page.Tracks.Count;
            }
        }
        else if (credit.Kind == "Performer")
        {
            // A guest performer credit has no Plex artist rating key.
            string[] ids;
            await artistGate.WaitAsync(ct);
            try
            {
                var index = libraryArtists?.Rows ?? await ReadArtistIndex(AllArtistsPath,ct);
                string key = Track.ArtistSortKey(credit.Name);
                ids = index.Where(r=>string.Equals(r.Performer,key,StringComparison.OrdinalIgnoreCase)).Select(r=>r.Id).ToArray();
            }
            finally { artistGate.Release(); }
            foreach (var chunk in ids.Chunk(64))
            {
                var page = await api.Call("/library/metadata/"+string.Join(",",chunk.Select(E)),ct:ct);
                tracks.AddRange(page.Items("Metadata").Select(Track.Read));
            }
        }
        else throw new ArgumentException("Unknown music credit.");
        return credit.Ordered(tracks.Where(t=>!IsDeleted(t.Id) && (t.LibraryId=="" || t.LibraryId==scope.Library)));
    }

    async Task<SongPage> ReadSongsPage(string path,string column,int offset,CancellationToken ct)
    {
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
    sealed record ArtistRow(string Id,string AlbumArtist,string Performer,string Album,long Disc,long Number,string Title);
    sealed class ArtistIndex(string path,int version,List<ArtistRow> rows)
    {
        public readonly string Path=path;
        public readonly int Version=version;
        public readonly DateTime Built=DateTime.UtcNow;
        public bool JustEdited;
        public readonly List<ArtistRow> Rows=rows;
        public readonly Dictionary<(bool Performer,bool Descending),ArtistRow[]> Orders=[];

        public void Remove(IReadOnlySet<string> deleted)
        {
            JustEdited=true;
            if(Rows.RemoveAll(row=>deleted.Contains(row.Id))==0)return;
            foreach(var key in Orders.Keys.ToArray())
                Orders[key]=Orders[key].Where(row=>!deleted.Contains(row.Id)).ToArray();
        }
    }
    ArtistIndex? libraryArtists, filteredArtists;
    int artistMutation;
    Store? browseStore;
    sealed record ArtistSnapshot(int Schema, List<ArtistRow> Rows);
    string AllArtistsPath => $"/library/sections/{E(scope.Library)}/all?type=10&sort=id";

    public async Task<bool> PrepareBrowse(Store store, CancellationToken ct = default)
    {
        browseStore = store;
        var saved = await Task.Run(() => store.ReadBrowseCache<ArtistSnapshot>(scope), ct).ConfigureAwait(false);
        await artistGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool cached = saved is { Schema: 1, Rows: not null } &&
                saved.Rows.All(row => row != null && !string.IsNullOrEmpty(row.Id)) &&
                saved.Rows.Select(row => row.Id).Distinct().Count() == saved.Rows.Count;
            var rows = cached ? saved!.Rows! : await ReadArtistIndex(AllArtistsPath, ct).ConfigureAwait(false);
            libraryArtists = new(AllArtistsPath, Volatile.Read(ref artistVersion), rows);
            if (!cached) await Task.Run(() => store.SaveBrowseCache(scope, new ArtistSnapshot(1, rows)), ct).ConfigureAwait(false);
            return cached;
        }
        finally { artistGate.Release(); }
    }

    // Compare a compact metadata manifest: full media is fetched only for visible tracks.
    // Scan outside artistGate so cached browsing never waits behind this network request.
    public async Task<bool> CheckBrowseChanges(CancellationToken ct = default)
    {
        int version = Volatile.Read(ref artistVersion);
        int mutation = Volatile.Read(ref artistMutation);
        var observed = libraryArtists;
        var rows = await ReadArtistIndex(AllArtistsPath, ct).ConfigureAwait(false);
        await artistGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (version != artistVersion || mutation != artistMutation || observed != libraryArtists) return false;
            rows.RemoveAll(row => IsDeleted(row.Id));
            var prior = observed?.Rows.ToDictionary(row => row.Id);
            // Filter membership may depend on fields outside the artist-sort manifest.
            filteredArtists = null;
            bool changed = prior == null || prior.Count != rows.Count || rows.Any(row => !prior.TryGetValue(row.Id, out var old) || old != row);
            if (!changed) return false;
            libraryArtists = new(AllArtistsPath, version, rows);
            filteredArtists = null;
            if (browseStore != null) await Task.Run(() => browseStore.SaveBrowseCache(scope, new ArtistSnapshot(1, rows)), ct).ConfigureAwait(false);
            return true;
        }
        finally { artistGate.Release(); }
    }
    // A metadata DELETE can be confirmed before every Plex listing drops its row.
    readonly ConcurrentDictionary<string,byte> deletedIds=new();
    readonly ConcurrentDictionary<string,ConcurrentDictionary<int,byte>> stalePages=new();
    internal bool IsDeleted(string id)=>deletedIds.ContainsKey(id);

    internal async Task<SongPage> ReadVisiblePage(string view,int offset,Func<int,Task<SongPage>> read)
    {
        if(deletedIds.IsEmpty)
        {
            var initial=await read(offset).ConfigureAwait(false);
            if(deletedIds.IsEmpty || !initial.Tracks.Any(t=>IsDeleted(t.Id)))return initial;
        }
        stalePages.TryGetValue(view,out var stale);
        int CountDeleted(int start,SongPage page)
        {
            int count=page.Tracks.Count(t=>IsDeleted(t.Id));
            if(count>0)
            {
                stale??=stalePages.GetOrAdd(view,_=>new());
                stale.TryAdd(start,0);
            }
            else stale?.TryRemove(start,out _);
            return count;
        }

        // Deleted rows shift visible offsets. Recheck only pages that previously
        // contained such rows, so scrolling far down never scans the intervening library.
        int skipped=0;
        if(stale!=null)
            foreach(var start in stale.Keys.Order())
            {
                if((long)start+SongPage.Size>(long)offset+skipped)break;
                skipped+=CountDeleted(start,await read(start).ConfigureAwait(false));
            }
        int rawOffset=checked(offset+skipped);
        int position=rawOffset-rawOffset%SongPage.Size;
        int skipInPage=rawOffset-position;
        List<Track> rows=[];
        while(true)
        {
            var page=await read(position).ConfigureAwait(false);
            skipped+=CountDeleted(position,page);
            rows.AddRange(page.Tracks.Where(t=>!IsDeleted(t.Id)).Skip(skipInPage).Take(SongPage.Size-rows.Count));
            if(!page.More)
            {
                int total=Math.Max(0,(page.Total ?? checked(position+page.Tracks.Count))-skipped);
                return new(rows,total,(long)offset+rows.Count<total);
            }
            if(rows.Count==SongPage.Size)
                return new(rows,stale is {IsEmpty:false} ? null : page.Total,true);
            if(page.Tracks.Count!=SongPage.Size)throw new IOException("Plex returned an incomplete track list.");
            skipInPage=Math.Max(0,skipInPage-page.Tracks.Count(t=>!IsDeleted(t.Id)));
            position=checked(position+page.Tracks.Count);
        }
    }
    int artistVersion;
    async Task PersistArtistIndex()
    {
        if (browseStore == null || libraryArtists == null) return;
        try { await Task.Run(() => browseStore.SaveBrowseCache(scope, new ArtistSnapshot(1,libraryArtists.Rows))).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { /* Cache failure must not undo a confirmed server edit. */ }
    }
    public event Action<int,int?>? ArtistIndexProgress;
    public void InvalidateArtistIndex() => Interlocked.Increment(ref artistVersion);

    public async Task RemoveDeletedTracks(IReadOnlySet<string> deleted)
    {
        if(deleted.Count==0)return;
        await artistGate.WaitAsync().ConfigureAwait(false);
        try
        {
            artistMutation++;
            foreach(var id in deleted)deletedIds.TryAdd(id,0);
            libraryArtists?.Remove(deleted);
            filteredArtists?.Remove(deleted);
            await PersistArtistIndex().ConfigureAwait(false);
        }
        finally { artistGate.Release(); }
    }

    public async Task UpdateArtistIndex(IReadOnlyDictionary<string,Track> changes)
    {
        if(changes.Count==0)return;
        await artistGate.WaitAsync().ConfigureAwait(false);
        try
        {
            artistMutation++;
            filteredArtists=null;
            // Plex can assign a new rating key while moving a track. An older list
            // response must not restore the retired key after the replacement is deleted.
            foreach(var (id,replacement) in changes)
                if(id!=replacement.Id)deletedIds.TryAdd(id,0);
            if(libraryArtists is not {} index)return;
            var ids=changes.Keys.Concat(changes.Values.Select(t=>t.Id)).ToHashSet();
            index.Rows.RemoveAll(row=>ids.Contains(row.Id));
            foreach(var t in changes.Values.DistinctBy(t=>t.Id).Where(t=>!IsDeleted(t.Id)))
                index.Rows.Add(new(t.Id,t.AlbumArtistSortKey,t.TrackArtistSortKey,t.Album,t.Disc,t.Number,t.Title));
            index.Orders.Clear();
            index.JustEdited=true;
            await PersistArtistIndex().ConfigureAwait(false);
        }
        finally {artistGate.Release();}
    }

    async Task<List<ArtistRow>> ReadArtistIndex(string path,CancellationToken ct,bool reportProgress=true)
    {
        const int batch=1024;
        async Task<(List<ArtistRow> Rows,int? Total)> Read(int offset,int size)
        {
            var page=await api.Call($"{path}&includeFields=ratingKey,grandparentTitle,originalTitle,parentTitle,parentIndex,index,title&excludeElements=Media&X-Plex-Container-Start={offset}&X-Plex-Container-Size={size}",
                ct:ct,window:(offset,size)).ConfigureAwait(false);
            if(page["offset"]!=null && page.Num("offset")!=offset)
                throw new IOException("The artist index changed. Refresh Songs.");
            List<ArtistRow> entries=[];
            foreach(var n in page.Objects("Metadata"))
            {
                var albumArtist=n.Str("grandparentTitle");
                var performer=n.Str("originalTitle");
                entries.Add(new(n.Str("ratingKey"),Track.ArtistSortKey(Track.ArtistCredit(albumArtist,performer)),
                    Track.ArtistSortKey(Track.ArtistCredit(performer,albumArtist)),n.Str("parentTitle"),n.Num("parentIndex"),n.Num("index"),n.Str("title")));
            }
            if(entries.Count>size)throw new IOException("Plex returned a different artist index range.");
            return (entries,page["totalSize"]==null?null:checked((int)page.Num("totalSize")));
        }

        var (rows,total)=await Read(0,batch).ConfigureAwait(false);
        var seen=new HashSet<string>(StringComparer.Ordinal);
        void Validate(List<ArtistRow> entries)
        {
            if(entries.Any(t=>t.Id.Length==0 || !seen.Add(t.Id)))
                throw new IOException("Track IDs changed. Refresh Songs.");
        }
        Validate(rows);
        if(reportProgress)ArtistIndexProgress?.Invoke(rows.Count,total);
        if(total<rows.Count || rows.Count==0 && total>0)
            throw new IOException("Plex returned an incomplete artist index.");
        // Respect smaller server page limits. When the total is known, independent
        // ranges can overlap in flight without retaining multiple full-library responses.
        int stride=Math.Min(batch,rows.Count);
        while(total.HasValue ? rows.Count<total : stride==batch)
        {
            ct.ThrowIfCancellationRequested();
            int start=rows.Count;
            int requests=total is int end ? Math.Min(3,1+(end-start-1)/stride) : 1;
            var pages=await Task.WhenAll(Enumerable.Range(0,requests).Select(i=>{
                int offset=start+i*stride;
                return Read(offset,total is int limit ? Math.Min(stride,limit-offset) : stride);
            })).ConfigureAwait(false);
            foreach(var (entries,count) in pages)
            {
                if(count!=null && total!=null && count!=total)
                    throw new IOException("The library changed. Refresh Songs.");
                total??=count;
                Validate(entries);
                rows.AddRange(entries);
                if(total<rows.Count || entries.Count==0 && total>rows.Count)
                    throw new IOException("Plex returned an incomplete artist index.");
                if(entries.Count<stride)
                {
                    if(total==null)return rows;
                    // A server may lower its cap mid-scan. Resume at the first unread row.
                    if(entries.Count>0)stride=entries.Count;
                    break;
                }
            }
            if(reportProgress)ArtistIndexProgress?.Invoke(rows.Count,total);
        }
        return rows;
    }

    async Task<ArtistRow[]> ArtistOrder(string path,bool first,bool performer,bool descending,CancellationToken ct)
    {
        await artistGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool unfiltered=path.EndsWith("&sort=id",StringComparison.Ordinal);
            var index=unfiltered?libraryArtists:filteredArtists;
            int version=Volatile.Read(ref artistVersion);
            if(index==null || index.Path!=path || index.Version!=version ||
                (!unfiltered || browseStore==null) && first && !index.JustEdited && DateTime.UtcNow-index.Built>TimeSpan.FromMinutes(5))
            {
                var rows=await ReadArtistIndex(path,ct).ConfigureAwait(false);
                if(!deletedIds.IsEmpty)rows.RemoveAll(row=>IsDeleted(row.Id));
                ct.ThrowIfCancellationRequested();
                index=new(path,version,rows);
                if(unfiltered)libraryArtists=index;else filteredArtists=index;
                if(unfiltered && browseStore!=null)
                    await Task.Run(() => browseStore.SaveBrowseCache(scope, new ArtistSnapshot(1,rows)), ct).ConfigureAwait(false);
            }
            if(first)index.JustEdited=false;
            if(!index.Orders.TryGetValue((performer,descending),out var cached))
            {
                cached=await Task.Run(()=>{
                    var comparer=StringComparer.CurrentCultureIgnoreCase;
                    string Key(ArtistRow row)=>performer?row.Performer:row.AlbumArtist;
                    var ordered=descending?index.Rows.OrderByDescending(Key,comparer):index.Rows.OrderBy(Key,comparer);
                    return ordered.ThenBy(t=>t.Album,comparer).ThenBy(t=>t.Disc).ThenBy(t=>t.Number)
                        .ThenBy(t=>t.Title,comparer).ThenBy(t=>t.Id,StringComparer.Ordinal).ToArray();
                },ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                index.Orders[(performer,descending)]=cached;
            }
            return cached;
        }
        finally{artistGate.Release();}
    }

    async Task<SongPage> ArtistPage(string path,int offset,bool performer,bool descending,CancellationToken ct,int repairAttempts=1)
    {
        var order=await ArtistOrder(path,offset==0,performer,descending,ct).ConfigureAwait(false);
        List<Track> tracks=[];
        foreach(var chunk in order.Skip(offset).Take(SongPage.Size).Select(row=>row.Id).Chunk(64))
        {
            var page=await api.Call("/library/metadata/"+string.Join(",",chunk.Select(E)),ct:ct).ConfigureAwait(false);
            var byId=page.Items("Metadata").Select(Track.Read).ToDictionary(t=>t.Id);
            foreach(var id in chunk)
            {
                if(!byId.TryGetValue(id,out var track))
                {
                    // A viewport read can overlap a confirmed deletion. A missing row in
                    // this response alone is insufficient to discard the whole artist index.
                    try { await api.Fresh(id,ct).ConfigureAwait(false); }
                    catch(HttpRequestException ex) when(ex.StatusCode==System.Net.HttpStatusCode.NotFound)
                    {
                        await RemoveDeletedTracks(new HashSet<string>{id}).ConfigureAwait(false);
                        if (repairAttempts > 0) return await ArtistPage(path,offset,performer,descending,ct,repairAttempts-1).ConfigureAwait(false);
                        throw new IOException("A track was removed. Refresh Songs.");
                    }
                    throw new IOException("Plex returned an incomplete page. Refresh Songs.");
                }
                if(track.LibraryId.Length>0 && track.LibraryId!=scope.Library)
                {
                    InvalidateArtistIndex();
                    throw new IOException("The library changed. Refresh Songs.");
                }
                tracks.Add(track);
            }
        }
        return new(tracks,order.Length,(long)offset+tracks.Count<order.Length);
    }

    public async Task<Cue> PlaybackCue(Store store,Track track,CancellationToken ct=default)
    {
        var (cue,verifyIdentity)=await store.FindCueAsync(scope,track,ct);
        if (!verifyIdentity) return cue;
        var matches=await api.Call($"/library/sections/{E(scope.Library)}/all?type=10&guid={E(track.Guid)}&X-Plex-Container-Size={SongPage.Size}",ct:ct);
        var rows=matches.Items("Metadata").ToArray();
        if (matches["totalSize"]==null || matches.Num("totalSize")!=rows.Length) return new();
        var same=rows.Select(Track.Read).Where(t=>t.Identity==track.Identity).ToArray();
        return same.Length==1 && same[0].Id==track.Id ? cue : new();
    }
}
