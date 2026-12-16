using System.Net;
using System.Text.Json.Nodes;

namespace Mixamp.Core;

public sealed record FileMove(Track Original,string Destination)
{
    internal string? MatchAlbum { get; init; }
    public static FileMove Reversing(Change change) =>
        new(change.Track with { Parts=[change.Track.Parts.Single() with {File=change.To}] },change.From)
        {
            MatchAlbum=change.MatchAlbum==null ? null :
                change.From==change.Track.FilePath ? change.Track.Album : change.MatchAlbum
        };
}

public sealed record MoveCheck(Dictionary<string,Track> Updated,string Message,bool Confirmed)
{
    public bool Partial {get;init;}
    public bool Watch {get;init;}
}

public static class MovedFiles
{
    // A Fix Match check asks what Plex has indexed, not whether the NAS is
    // reachable. The replacement already verified the file. Do not use the
    // ordinary move path (checkFiles=1, audio probes or retiring old media).
    static async Task<Dictionary<string,JsonNode>> IndexedTracks(Plex api,Scope scope,IEnumerable<string> ids,CancellationToken ct)
    {
        Dictionary<string,JsonNode> result=[];
        foreach(var chunk in ids.Chunk(64))
        {
            JsonNode page;
            try
            {
                page=await api.Call("/library/metadata/"+string.Join(",",chunk.Select(Plex.E))+
                    "?excludeElements=Stream",ct:ct,window:(0,chunk.Length)).ConfigureAwait(false);
            }
            catch(HttpRequestException ex) when(ex.StatusCode==HttpStatusCode.NotFound)
            {
                // A moved recording can be assigned a new rating key.
                continue;
            }
            if(page.Num("offset")!=0 || page.Num("totalSize")>chunk.Length)
                throw new IOException("Plex returned an unexpected track range.");
            foreach(var n in page.Items("Metadata"))
            {
                var id=n.Str("ratingKey");
                var section=n.Str("librarySectionID") is {Length:>0} lib ? lib : page.Str("librarySectionID");
                if(n.Str("type")!="track" || section!=scope.Library || !chunk.Contains(id) || !result.TryAdd(id,n))
                    throw new IOException("Plex returned an unexpected track while checking the match.");
            }
        }
        return result;
    }

    static bool Live(JsonNode? row)=>row!=null && row.Num("deletedAt")==0 && Parts(row).Any(p=>!IsFalse(p,"exists"));

    static string? Difference(MatchItem item,Track track)
    {
        List<string> differences=[];
        void Compare(string field,string current,string expected)
        {
            if(current!=expected)differences.Add($"{field} is “{current}” instead of “{expected}”");
        }
        Compare("album",track.Album,item.Tags["ALBUM"]);
        Compare("album artist",track.AlbumArtistDisplay,item.Tags["ALBUMARTIST"]);
        Compare("title",track.Title,item.Song.Title);
        Compare("track artist",track.ArtistDisplay,item.Song.Artist);
        Compare("track number",track.Number.ToString(),item.Song.Number.ToString());
        Compare("disc",Math.Max(track.Disc,1).ToString(),item.Song.Disc.ToString());
        if(item.Tags.TryGetValue("DATE",out var year))Compare("year",track.Year.ToString(),year);
        return differences.Count==0 ? null : string.Join("; ",differences);
    }

    internal static async Task<MoveCheck> VerifyMatches(Plex api,Scope scope,IReadOnlyList<MatchItem> items,
        CancellationToken ct,IReadOnlyDictionary<string,Track>? confirmed=null)
    {
        var updated=confirmed==null ? new Dictionary<string,Track>() : new(confirmed);
        var pending=items.Where(i=>!updated.ContainsKey(i.Track.Id)).ToArray();
        var entries=await IndexedTracks(api,scope,pending.Select(i=>i.Track.Id),ct).ConfigureAwait(false);
        // One release per approval. Only look it up if a key has disappeared;
        // a still-live old copy is not proof that the move was indexed.
        Dictionary<string,string> replacements=[];
        if(pending.Any(i=>!Live(entries.GetValueOrDefault(i.Track.Id))))
        {
            var album=await Find(api,scope,"album.title",pending[0].Tags["ALBUM"],ct,firstPageOnly:true).ConfigureAwait(false);
            var paths=pending.Where(i=>!Live(entries.GetValueOrDefault(i.Track.Id)))
                .ToDictionary(i=>i.Destination,i=>i.Track.Id);
            var originals=items.Select(i=>i.Track.Id).ToHashSet();
            foreach(var group in album.Where(Live).SelectMany(n=>Parts(n).Where(p=>paths.ContainsKey(p.Str("file")))
                .Select(p=>(Path:p.Str("file"),Id:n.Str("ratingKey")))).GroupBy(x=>x.Path))
            {
                var id=group.First().Id;
                if(group.Count()==1 && id.Length is >0 and <=128 && id.All(c=>char.IsAsciiLetterOrDigit(c) || c is '_' or '-') &&
                    !updated.ContainsKey(id) &&
                    (id==paths[group.Key] || !originals.Contains(id)))
                    replacements[group.Key]=id;
            }
            foreach(var (id,n) in await IndexedTracks(api,scope,replacements.Values.Distinct(),ct).ConfigureAwait(false))
                entries[id]=n;
        }
        List<string> differences=[];
        foreach(var item in pending)
        {
            var entry=entries.GetValueOrDefault(item.Track.Id);
            if(!Live(entry) && replacements.TryGetValue(item.Destination,out var replacement))
                entry=entries.GetValueOrDefault(replacement);
            string? reason;
            if(!Live(entry))reason="new file not indexed yet";
            else if(Parts(entry!).ToArray() is not [var part])reason="Plex lists multiple files";
            else if(part.Str("file")!=item.Destination)reason="Plex still lists a different file path";
            else if(IsFalse(part,"accessible"))reason="Plex reports the file as unavailable";
            else
            {
                var track=Track.Read(entry!) with {LibraryId=scope.Library};
                reason=Difference(item,track);
                if(reason==null)
                {
                    updated[track.Id]=updated[item.Track.Id]=track;
                    continue;
                }
            }
            differences.Add($"“{item.Song.Title}” · {reason}.");
        }
        if(differences.Count==0)return new(updated,"Plex confirmed the new album, tracks and file paths.",true);
        var message=$"Plex shows {items.Count-differences.Count} of {items.Count} matches.\n"+
            string.Join("\n",differences.Take(3));
        if(differences.Count>3)message+=$"\nAnd {differences.Count-3} more awaiting confirmation.";
        return new(updated,message,false);
    }

    // A refresh of a loose file's parent would scan the entire library.
    // Use the track endpoint for in-place changes. For moves only request
    // folders at least two levels down (artist/album), once per folder.
    internal static async Task NotifyMatches(Plex api,Scope scope,
        IEnumerable<(Track Track,string Destination,Mapping Mapping)> changes,CancellationToken ct)
    {
        var folders=new HashSet<string>(StringComparer.Ordinal);
        var tracks=new HashSet<string>();
        foreach(var (track,destination,map) in changes)
        {
            if(track.FilePath==destination)
            {
                tracks.Add(track.Id);
                continue;
            }
            foreach(var path in new[]{destination,track.FilePath})
            {
                var parts=map.Parts(path);
                if(parts.Length>=3)folders.Add(map.ServerPath(parts[..^1]));
            }
        }
        if(folders.Count>0)
        {
            // Older PMS versions can ignore `path`. If we can't prove that a
            // partial scan is supported and below a current Location, skip it.
            var identity=await api.Call("/identity",ct:ct);
            if(Version.TryParse(identity.Str("version").Split('-')[0],out var version) && version>=new Version(1,20,0,3125))
            {
                var sections=await api.Call("/library/sections",ct:ct);
                var section=sections.Items("Directory").FirstOrDefault(s=>s.Str("key")==scope.Library);
                var roots=section==null ? [] : MusicImport.Roots(section);
                foreach(var folder in folders)
                {
                    if(!roots.Any(r=>Mapping.Contains(r,folder)) ||
                        roots.Any(r=>new Mapping(r,"").MapsRoot(folder) || Mapping.Contains(folder,r)))continue;
                    await api.Call($"/library/sections/{Plex.E(scope.Library)}/refresh?path={Plex.E(folder)}",
                        HttpMethod.Post,ct).ConfigureAwait(false);
                }
            }
        }
        foreach(var id in tracks)
            await api.Call($"/library/metadata/{Plex.E(id)}/refresh",HttpMethod.Put,ct).ConfigureAwait(false);
    }

    public static async Task NotifyHistory(Plex api,Scope scope,Store store,List<UndoStep> steps,
        List<string> files,List<FileMove> moves)
    {
        if(!steps.Any(s=>s.IsMatch))
        {
            await Scan(api,scope,files);
            return;
        }
        if(steps.Any(s=>s.DeferredMatch))return;
        var maps=Mapping.Saved(store,scope);
        var changed=moves.Select(m=>(m.Original,m.Destination))
            .Concat(steps.Where(s=>s.Change.Type=="Tags" && files.Contains(s.Change.From) &&
                !moves.Any(m=>m.Original.Id==s.Change.Track.Id)).Select(s=>(s.Change.Track,s.Change.From)));
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            await NotifyMatches(api,scope,changed.Select(m=>(m.Item1,m.Item2,MappedFiles.Match(m.Item2,maps))),timeout.Token);
        }
        catch(Exception ex) when(ex is IOException or HttpRequestException or OperationCanceledException)
        {
            // History has already been committed. Never retry as a library scan.
        }
    }

    // These are Plex server paths. The server and the desktop can use different separators.
    public static async Task Scan(Plex api,Scope scope,IEnumerable<string> files,Action<string>? report=null)
    {
        var folders=new HashSet<string>(StringComparer.Ordinal);
        foreach(var path in files)
        {
            int slash=path.LastIndexOfAny(['/','\\']);
            if(slash<0 || slash==path.Length-1)throw new IOException("Plex did not provide a full file path.");
            var folder=slash==0 || slash==2 && path[1]==':' ? path[..(slash+1)] : path[..slash];
            if(!folders.Add(folder))continue;
            report?.Invoke("Asking Plex to scan folder · "+folder);
            await api.Call($"/library/sections/{Plex.E(scope.Library)}/refresh?path={Plex.E(folder)}").ConfigureAwait(false);
        }
    }

    public static async Task<MoveCheck> Verify(Plex api,Scope scope,IEnumerable<FileMove> changes,string? artist=null,
        bool wait=true,Action<string>? report=null)
    {
        var pending=changes.ToDictionary(m=>m.Original.Id);
        if(pending.Values.Any(m=>m.MatchAlbum!=null))wait=false;
        var updated=new Dictionary<string,Track>();
        var submitted=new Dictionary<string,string>();
        string detail="";
        var elapsed=System.Diagnostics.Stopwatch.StartNew();
        var retryWindow=TimeSpan.FromMinutes(2);
        var delay=TimeSpan.FromSeconds(1);
        while(pending.Count>0)
        {
            foreach(var move in pending.Values.ToArray())
            {
                try
                {
                    var replacements=await Check(api,scope,move,artist,submitted,report).ConfigureAwait(false);
                    foreach(var (id,track) in replacements)updated[id]=track;
                    if(artist!=null && !replacements.Values.Any(t=>t.Artist==artist && t.Parts.Any(p=>p.File==move.Destination)))
                    {
                        detail=$"Plex shows the file at its destination and has not yet indexed Artist “{artist}”.";
                        continue;
                    }
                    pending.Remove(move.Original.Id);
                }
                catch(HttpRequestException ex) when(ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                { return new(updated,"Plex denied access while confirming the move. "+ex.Message,false); }
                catch(Exception ex) when(ex is HttpRequestException or IOException or OperationCanceledException)
                { detail=ex.Message; }
            }
            var remaining=retryWindow-elapsed.Elapsed;
            if(!wait || pending.Count==0 || remaining<=TimeSpan.Zero)break;
            report?.Invoke($"Waiting for Plex · {pending.Count} remaining. {detail}");
            await Task.Delay(delay<remaining ? delay : remaining).ConfigureAwait(false);
            delay=TimeSpan.FromSeconds(Math.Min(10,delay.TotalSeconds*2));
        }
        var message=pending.Count==0 ? (artist==null?"Plex confirmed the file changes.":$"Plex confirmed Artist “{artist}” and the file paths.") :
            $"Plex still has {pending.Count} file change(s) to confirm. {detail}";
        return new(updated,message,pending.Count==0);
    }

    static async Task<Dictionary<string,Track>> Check(Plex api,Scope scope,FileMove move,string? artist,
        Dictionary<string,string> submitted,Action<string>? report)
    {
        var original=move.Original;
        var old=await Read(api,scope,original.Id);
        bool moved=move.Destination!=original.FilePath;
        bool Destination(JsonNode? n)=>n!=null &&
            Parts(n).Any(p=>p.Str("file")==move.Destination && !IsFalse(p,"exists") && !IsFalse(p,"accessible"));
        var dest=old;
        // Match Undo and Redo may cross both album and rating keys. Never
        // retire a Plex entry or a media version during either operation.
        if(move.MatchAlbum is {} album)
        {
            if(!Destination(dest))
            {
                var hits=(await Find(api,scope,"album.title",album,firstPageOnly:true)).Where(Destination).Take(2).ToArray();
                dest=hits.Length==1 ? await Read(api,scope,hits[0].Str("ratingKey")) : null;
            }
            if(dest==null || !Destination(dest) || Parts(dest).Count()!=1)
                throw new IOException("Plex has not confirmed the restored path yet.");
            var restored=Track.Read(dest) with {LibraryId=scope.Library};
            return new(){[original.Id]=restored,[restored.Id]=restored};
        }
        var sources=new HashSet<string>{original.Id};
        // An artist edit can allocate another rating key for either path. Titles only narrow the
        // lookup; every match is checked against its exact Plex path and library.
        if(moved || !Destination(old))
        {
            var matches=await Find(api,scope,"track.title",original.Title);
            foreach(var n in matches.Where(n=>Parts(n).Any(p=>p.Str("file")==original.FilePath)))
                sources.Add(n.Str("ratingKey"));
            if(!Destination(dest))
            {
                var match=matches.FirstOrDefault(Destination);
                if(match==null && !string.IsNullOrEmpty(original.Album))
                    match=(await Find(api,scope,"album.title",original.Album)).FirstOrDefault(Destination);
                if(match==null && !string.IsNullOrEmpty(artist))
                    match=(await Find(api,scope,"artist.title",artist)).FirstOrDefault(Destination);
                dest=match==null ? null : await Read(api,scope,match.Str("ratingKey"));
            }
        }
        if(dest==null || !Destination(dest))throw new IOException("Plex has not indexed the destination file yet.");
        string destinationId=dest.Str("ratingKey");
        var updated=new Dictionary<string,Track>();
        foreach(var id in sources)
        {
            var entry=id==original.Id ? old : await Read(api,scope,id);
            if(moved && entry!=null)
            {
                if(Parts(entry).Any(p=>p.Str("file")==original.FilePath))
                {
                    // Re-read both items immediately before retiring a media version. Plex can regroup
                    // the two paths while a scan is running.
                    var current=await Read(api,scope,id);
                    dest=await Read(api,scope,destinationId);
                    if(dest==null || !Destination(dest))throw new IOException("Plex is updating the moved track.");
                    if(current!=null)
                        await RetireMedia(api,current,original,await ReadablePart(api,dest,move.Destination),submitted,report);
                    entry=await Read(api,scope,id);
                    dest=await Read(api,scope,destinationId);
                    if(dest==null || !Destination(dest))throw new IOException("Plex is updating the moved track.");
                }
                if(entry!=null && id!=destinationId && Tombstone(entry))
                {
                    var replacement=await Read(api,scope,destinationId);
                    var empty=await Read(api,scope,id);
                    if(empty!=null && Tombstone(empty) && Destination(replacement) && await ReadablePart(api,replacement!,move.Destination))
                        await SubmitOnce(api,$"/library/metadata/{Plex.E(id)}",submitted);
                    entry=await Read(api,scope,id);
                }
                if(entry!=null && (!Parts(entry).Any() || Parts(entry).Any(p=>p.Str("file")==original.FilePath)))
                    throw new IOException("Plex still lists the unavailable entry.");
            }
            updated[id]=entry!=null && id!=destinationId ? Track.Read(entry) : Track.Read(dest);
        }
        updated[destinationId]=Track.Read(dest);
        return updated;
    }

    static bool Tombstone(JsonNode entry)=>entry.Num("deletedAt")>0 && !entry.Objects("Media").Any();
    static async Task<bool> ReadablePart(Plex api,JsonNode entry,string path)
    {
        var part=Parts(entry).FirstOrDefault(p=>p.Str("file")==path && !IsFalse(p,"exists") && !IsFalse(p,"accessible"));
        if(part==null)return false;
        if(part.Str("exists").ToLowerInvariant() is "true" or "1")return true;
        var key=Track.CleanKey(part.Str("key"));
        if(key.Length==0)return false;
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response=await api.OpenAudio(key,new(0,0),timeout.Token);
        if(!response.IsSuccessStatusCode)return false;
        using var audio=await response.Content.ReadAsStreamAsync(timeout.Token);
        return await audio.ReadAsync(new byte[1],timeout.Token)==1;
    }

    static async Task RetireMedia(Plex api,JsonNode entry,Track original,bool destinationAvailable,
        Dictionary<string,string> submitted,Action<string>? report)
    {
        foreach(var media in entry.Objects("Media").Where(m=>m.Objects("Part").Any(p=>p.Str("file")==original.FilePath)))
        {
            var parts=media.Objects("Part").ToArray();
            if(!destinationAvailable || media.Str("id").Length==0 || parts.Length!=1 || !IsFalse(parts[0],"exists") ||
                original.Parts.Length!=1 || parts[0].Str("id").Length==0 ||
                (parts[0].Str("id")!=original.Parts[0].Id && (parts[0].Num("size")!=original.Parts[0].Size || entry.Num("duration")!=original.Duration)))
                throw new IOException("Plex has not verified that the original file is missing and the destination is available.");
            report?.Invoke("Removing the unavailable Plex entry · "+original.FilePath);
            await SubmitOnce(api,$"/library/metadata/{Plex.E(entry.Str("ratingKey"))}/media/{Plex.E(media.Str("id"))}",submitted);
        }
    }

    static async Task SubmitOnce(Plex api,string url,Dictionary<string,string> submitted)
    {
        // A lost acknowledgement can still mean success. The next pass checks the server before doing anything else.
        if(submitted.TryAdd(url,"Plex still lists the unavailable entry."))
        {
            try { await api.Call(url,HttpMethod.Delete);return; }
            catch(HttpRequestException ex) when(ex.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized))
            { submitted[url]="Plex did not confirm removal of the unavailable entry. "+ex.Message; }
        }
        throw new IOException(submitted[url]);
    }

    static IEnumerable<JsonObject> Parts(JsonNode track)=>track.Objects("Media").SelectMany(m=>m.Objects("Part"));
    static bool IsFalse(JsonNode node,string key)=>node.Str(key).ToLowerInvariant() is "0" or "false";

    static async Task<List<JsonNode>> Find(Plex api,Scope scope,string field,string value,
        CancellationToken ct=default,bool firstPageOnly=false)
    {
        List<JsonNode> results=[];
        if(value.Length==0)return results;
        for(int offset=0;;)
        {
            var page=await api.Call($"/library/sections/{Plex.E(scope.Library)}/all?type=10&{field}={Plex.E(value)}&X-Plex-Container-Start={offset}&X-Plex-Container-Size={SongPage.Size}",ct:ct,window:(offset,SongPage.Size));
            if(page["offset"]!=null && page.Num("offset")!=offset)throw new IOException("Plex returned the wrong track range.");
            var rows=page.Items("Metadata").ToArray();
            results.AddRange(rows);
            offset+=rows.Length;
            if(firstPageOnly || rows.Length==0 || (page["totalSize"]!=null ? offset>=page.Num("totalSize") : rows.Length<SongPage.Size))return results;
        }
    }

    static async Task<JsonNode?> Read(Plex api,Scope scope,string id,CancellationToken ct=default)
    {
        try
        {
            var page=await api.Call($"/library/metadata/{Plex.E(id)}?checkFiles=1",ct:ct);
            var rows=page.Items("Metadata").ToArray();
            if(rows.Length==0)return null;
            if(rows.Length!=1 || rows[0].Str("ratingKey")!=id || rows[0].Str("type")!="track" ||
                (rows[0].Str("librarySectionID") is {Length:>0} lib?lib:page.Str("librarySectionID"))!=scope.Library)
                throw new IOException("Plex returned an unexpected library entry.");
            return rows[0];
        }
        catch(HttpRequestException ex) when(ex.StatusCode==HttpStatusCode.NotFound){return null;}
    }
}
