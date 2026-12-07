using System.Net;
using System.Text.Json.Nodes;

namespace Mixamp.Core;

public sealed record FileMove(Track Original,string Destination)
{
    public static FileMove Reversing(Change change) =>
        new(change.Track with { Parts=[change.Track.Parts.Single() with {File=change.To}] },change.From);
}

public sealed record MoveCheck(Dictionary<string,Track> Updated,string Message,bool Confirmed);

public static class MovedFiles
{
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

    static async Task<List<JsonNode>> Find(Plex api,Scope scope,string field,string value)
    {
        List<JsonNode> results=[];
        if(value.Length==0)return results;
        for(int offset=0;;)
        {
            var page=await api.Call($"/library/sections/{Plex.E(scope.Library)}/all?type=10&{field}={Plex.E(value)}&X-Plex-Container-Start={offset}&X-Plex-Container-Size={SongPage.Size}",window:(offset,SongPage.Size));
            if(page["offset"]!=null && page.Num("offset")!=offset)throw new IOException("Plex returned the wrong track range.");
            var rows=page.Items("Metadata").ToArray();
            results.AddRange(rows);
            offset+=rows.Length;
            if(rows.Length==0 || (page["totalSize"]!=null ? offset>=page.Num("totalSize") : rows.Length<SongPage.Size))return results;
        }
    }

    static async Task<JsonNode?> Read(Plex api,Scope scope,string id)
    {
        try
        {
            var page=await api.Call($"/library/metadata/{Plex.E(id)}?checkFiles=1");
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
