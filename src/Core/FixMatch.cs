using System.Text;
using System.Text.RegularExpressions;

namespace Mixamp.Core;

public sealed record MatchRelease(string Key,string Title,string Artist,int Year,string Source,string Detail);
public sealed record MatchSong(string Title,string Artist,int Disc,int Number,long Duration);
public sealed record MatchChoice(Track Track,MatchSong Song);
public sealed record MatchItem(Track Track,MatchSong Song,string Destination,Dictionary<string,string> Tags);
public sealed record MatchDigests(string Original,string Edited);
// A review from Plex metadata alone is never an authorization to write.
public sealed record MatchPreview(string? Token,MatchItem[] Items,string? AccessHint=null,string? AccessAction=null);

public sealed partial class Library
{
    internal Plex MatchServer => api;
    internal Scope MatchScope => scope;

    internal async Task<Track[]> FindMatchCandidates(HashSet<string> titles,CancellationToken ct)
    {
        // The lightweight index includes track credits even when Plex grouped a
        // track under Various Artists. Fetch media details only for title hits.
        // Suggestions are optional. Never build a full index or fetch thousands
        // of files just to disambiguate common track names like "Intro".
        HashSet<string> ids;
        await artistGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if(libraryArtists==null)return [];
            ids=libraryArtists.Rows.Select(r=>(r.Id,Title:FixMatchSession.TitleKey(r.Title)))
                .Where(r=>titles.Contains(r.Title) && !IsDeleted(r.Id))
                .GroupBy(r=>r.Title).Where(g=>g.Count()<=32)
                .SelectMany(g=>g.Select(r=>r.Id)).ToHashSet();
        }
        finally {artistGate.Release();}
        List<Track> tracks=[];
        foreach(var chunk in ids.Chunk(64))
        {
            var page=await api.Call("/library/metadata/"+string.Join(",",chunk.Select(E)),ct:ct).ConfigureAwait(false);
            foreach(var item in page.Items("Metadata"))
            {
                if(item.Str("type")!="track" || !ids.Contains(item.Str("ratingKey")))continue;
                var track=Track.Read(item);
                if((track.LibraryId=="" ? page.Str("librarySectionID") : track.LibraryId)==scope.Library)
                    tracks.Add(track with {LibraryId=scope.Library});
            }
        }
        return tracks.ToArray();
    }
}

// A session belongs to one connected Plex library. UI requests choose among
// server-side results by key/index, never supply paths or a free-form tag patch.
public sealed class FixMatchSession(Library library,Store store,HttpClient? musicBrainz=null)
{
    readonly MatchCatalog catalog=new(library,musicBrainz);
    readonly Plex server=library.MatchServer;
    readonly Scope scope=library.MatchScope;
    Track? original;
    MatchRelease[] releases=[];
    MatchRelease? release;
    MatchSong[] songs=[];
    MatchChoice[] choices=[];
    sealed record Planned(MatchItem Item,Mapping Mapping,string Path,DateTime Modified,MatchDigests Digests,ArtistRelocation? Move);
    sealed record Approval(string Token,Planned[] Files);
    Approval? approval;
    MatchItem[] saved=[];
    string fileReceipt="";
    MoveCheck? awaitingIndex;

    public string Artist => MainArtist(original?.ArtistDisplay ?? "");
    public string Title => original?.Title ?? "";
    public int Suggested {get;private set;}=-1;
    static readonly Regex Guest=new(@"\s+(?:feat(?:uring)?|ft)\.?\s+",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    static readonly Regex TitleGuest=new(@"\s*[\[(](?:feat(?:uring)?|ft)\.?\s+[^\])]+[\])]\s*$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    static string MainArtist(string artist)=>Guest.Split(artist,2)[0].Trim();
    static string Key(string text)=>string.Concat(text.Normalize().Where(char.IsLetterOrDigit)).ToUpperInvariant();
    internal static string TitleKey(string title)=>Key(TitleGuest.Replace(title,""));
    static bool SameArtist(string left,string right)
    {
        var a=Key(Track.ArtistSortKey(MainArtist(left)));
        if(a.Length==0 || a!=Key(Track.ArtistSortKey(MainArtist(right))))return false;
        var l=Guest.Split(left,2);
        var r=Guest.Split(right,2);
        return l.Length==1 || r.Length==1 || Key(l[1])==Key(r[1]);
    }
    static bool Fits(Track track,MatchSong song)=>TitleKey(track.Title)==TitleKey(song.Title) &&
        SameArtist(track.ArtistDisplay,song.Artist) && track.Duration>0 && song.Duration>0 &&
        Math.Abs(track.Duration-song.Duration)<=3000;

    // Editions sometimes list just the lead artist. Keep an existing featured
    // credit for the same recording, but never transplant it to a different song.
    static MatchSong Credit(Track track,MatchSong song) =>
        Guest.IsMatch(track.ArtistDisplay) && !Guest.IsMatch(song.Artist) &&
        TitleKey(track.Title)==TitleKey(song.Title) && SameArtist(track.ArtistDisplay,song.Artist)
            ? song with {Artist=track.ArtistDisplay} : song;

    async Task<Track> Fresh(string id,CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(id) || !id.All(char.IsAsciiDigit))throw new IOException("Select a Plex library track.");
        var track=await server.Fresh(id,ct);
        if(track.LibraryId!=scope.Library)throw new IOException("This track is not in the connected Plex library.");
        if(track.Parts.Length!=1 || !TagEditor.Supported(track.FilePath))
            throw new IOException("Fix Match needs one MP3, FLAC or M4A file per track.");
        return track;
    }
    public async Task<Track> Open(string trackId,CancellationToken ct=default)
    {
        approval=null;release=null;releases=[];songs=[];choices=[];original=null;saved=[];awaitingIndex=null;
        return original=await Fresh(trackId,ct);
    }

    public async Task<MatchRelease[]> Search(string artist,string title,string album,bool external,CancellationToken ct=default)
    {
        if(original==null)throw new IOException("Reopen Fix Match.");
        // A failed public search must not invalidate the visible Plex results.
        approval=null;release=null;songs=[];choices=[];
        return releases=await catalog.Search(artist.Trim(),title.Trim(),album.Trim(),external,ct);
    }

    public async Task<MatchSong[]> Songs(string releaseKey,CancellationToken ct=default)
    {
        approval=null;songs=[];choices=[];Suggested=-1;
        release=releases.FirstOrDefault(r=>r.Key==releaseKey) ?? throw new IOException("Choose a release from the search results.");
        songs=await catalog.Songs(release,ct);
        int index=Array.FindIndex(songs,s=>Fits(original!,s));
        if(index>=0 && Array.FindLastIndex(songs,s=>Fits(original!,s))==index)Suggested=index;
        return songs;
    }

    public async Task<MatchChoice[]> Choose(int songIndex,CancellationToken ct=default)
    {
        approval=null;choices=[];
        if(original==null || release==null || (uint)songIndex>=songs.Length)throw new IOException("Choose a track on this release.");
        var selected=songs[songIndex];
        List<MatchChoice> rows=[new(original,Credit(original,selected))];
        // Only offer one-to-one matches. A different edition, remix, duplicate
        // file, or a second occurrence on the release is never silently chosen.
        var slots=songs.Where(s=>s.Number>0 && s.Disc>0).GroupBy(s=>TitleKey(s.Title))
            .Where(g=>g.Key!="" && g.Count()==1 && g.First()!=selected).ToDictionary(g=>g.Key,g=>g.Single());
        if(slots.Count!=0)
        {
            var candidates=await library.FindMatchCandidates(slots.Keys.ToHashSet(),ct);
            foreach(var slot in slots.Values)
            {
                var hits=candidates.Where(t=>Fits(t,slot)).Take(2).ToArray();
                if(hits.Length!=1)continue;
                var t=hits[0];
                var credited=Credit(t,slot);
                if(t.Id==original.Id || t.Parts.Length!=1 || !TagEditor.Supported(t.FilePath) ||
                    t.FilePath==original.FilePath || AlreadyMatched(t,release,credited))continue;
                rows.Add(new(t,credited));
            }
        }
        return choices=rows.ToArray();
    }

    static bool AlreadyMatched(Track track,MatchRelease album,MatchSong song)=>
        track.Album==album.Title && track.AlbumArtistDisplay==album.Artist && track.Title==song.Title &&
        track.Number==song.Number && Math.Max(1,track.Disc)==song.Disc && track.ArtistDisplay==song.Artist;

    static string Component(string text)
    {
        var safe=MusicImport.PortableName(text);
        if(safe.Length==0 || Encoding.UTF8.GetByteCount(safe)>255)
            throw new IOException("This release has an empty or overly long file or folder name.");
        return safe;
    }
    static string Resolve(string serverPath,Mapping map,bool missing)=>OperatingSystem.IsWindows()
        ? MappedFiles.Resolve(serverPath,[map],missing) : MappedFiles.ResolveMount(serverPath,map);

    MatchItem Proposal(MatchChoice choice,Mapping root)
    {
        var (track,song)=choice;
        var album=release!;
        if(song.Number<=0 || song.Disc<=0 || string.IsNullOrWhiteSpace(song.Artist) ||
            string.IsNullOrWhiteSpace(song.Title))throw new IOException("The release is missing a title, track number or performer.");
        var extension=Path.GetExtension(root.Parts(track.FilePath)[^1]);
        string prefix=songs.Any(s=>s.Disc>1) ? $"{song.Disc:00}-{song.Number:00}" : $"{song.Number:00}";
        var destination=root.ServerPath(Component(album.Artist),Component(album.Title),
            Component($"{prefix} - {Component(song.Title)}{extension}"));
        var tags=new Dictionary<string,string>{
            ["ALBUMARTIST"]=album.Artist,["ALBUM"]=album.Title,["TITLE"]=song.Title,["ARTIST"]=song.Artist,
            ["TRACKNUMBER"]=song.Number.ToString(),["DISCNUMBER"]=song.Disc.ToString()
        };
        if(album.Year is >0 and <=9999)tags["DATE"]=album.Year.ToString();
        return new(track,song,destination,tags);
    }

    static Planned Plan(MatchItem item,Mapping map,bool optional)
    {
        var track=item.Track;
        var path=Resolve(track.FilePath,map,false);
        var file=new FileInfo(path);
        if(!file.Exists || file.Length!=track.Parts[0].Size || file.IsReadOnly)
            throw new IOException("The file is missing, read-only or no longer matches Plex: "+track.FilePath);
        var destination=item.Destination;
        var target=Resolve(destination,map,true);
        ArtistRelocation? move=null;
        if(target!=path)
        {
            if(Path.Exists(target))throw new IOException("The destination is already occupied: "+destination);
            move=new(track,map,destination,path,target,file.LastWriteTimeUtc){MatchAlbum=item.Tags["ALBUM"]};
        }
        // Read the share once for preview. Test the exact edit locally, so a
        // tag format we can't preserve is caught before approving ANY track.
        var scratch=Directory.CreateTempSubdirectory("mixamp-match-");
        var copy=Path.Combine(scratch.FullName,"track"+file.Extension);
        try
        {
            File.Copy(path,copy);
            var digest=Replacement.Digest(copy);
            try { TagEditor.EditCopy(copy,item.Tags); }
            catch(Exception ex) when(ex is IOException or TagLib.CorruptFileException or TagLib.UnsupportedFormatException or ArgumentException)
            {
                throw new IOException($"No files changed. Mixamp couldn’t safely edit “{track.Title}” ({file.Extension}). "+
                    (ex.Message.Contains("unrelated metadata") ? "The test copy didn’t preserve the other tags or audio." : ex.Message)+
                    (optional ? " Deselect this track to continue with the others." : " The original is untouched. A Plex scan won’t fix this file format."),ex);
            }
            return new(item,map,path,file.LastWriteTimeUtc,new(digest,Replacement.Digest(copy)),move);
        }
        finally { scratch.Delete(true); }
    }

    public MatchChoice[] Selection(string[] ids)
    {
        approval=null;
        var selected=choices.Where(c=>ids.Contains(c.Track.Id)).ToArray();
        if(selected.Length==0 || selected.Length!=ids.Length || selected[0].Track.Id!=original?.Id)
            throw new IOException("Select the original track and only the proposed matches.");
        return selected;
    }

    // With library roots we can show the exact server destinations even
    // when the computer is disconnected. Without them verification is mandatory.
    public async Task<MatchPreview> Preview(string[] ids,CancellationToken ct=default,
        string[]? libraryRoots=null,Func<Mapping,bool>? available=null)
    {
        var selected=Selection(ids);
        var result=await Task.Run(()=>{
            var maps=Mapping.Saved(store,scope);
            var roots=maps.Select(m=>m.ServerRoot).Concat(libraryRoots ?? []).ToArray();
            var folders=selected.Select(c=>{
                var root=Mapping.RootFor(c.Track.FilePath,roots);
                return maps.FirstOrDefault(m=>m.MapsRoot(root)) ?? new Mapping(root,"");
            }).ToArray();
            var items=selected.Select((choice,i)=>Proposal(choice,folders[i])).ToArray();
            for(int i=0;i<items.Length;i++)
                if(!folders[i].MapsRoot(Mapping.RootFor(items[i].Destination,roots)))
                    throw new IOException("The new path crosses a mapped music folder.");
            foreach(var folder in folders.Distinct())
            {
                ct.ThrowIfCancellationRequested();
                if(available?.Invoke(folder) ?? Directory.Exists(folder.Share))continue;
                if(libraryRoots==null)throw new IOException("Connect the music folder and check the files again.");
                string hint=folder.Share.Length==0 ? "File access is needed for "+folder.ServerRoot :
                    "The saved music folder is unavailable: "+folder.Share;
                return (Items:items,Files:Array.Empty<Planned>(),Hint:(string?)hint);
            }
            var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var plans=items.Select((item,i)=>{ct.ThrowIfCancellationRequested();return Plan(item,folders[i],i>0);}).ToArray();
            foreach(var file in plans)
                if(!paths.Add(file.Path.Normalize()) || file.Move!=null && !paths.Add(file.Move.Target.Normalize()))
                    throw new IOException("Two tracks would use the same file. Review the selected matches.");
            return (Items:items,Files:plans,Hint:(string?)null);
        },ct);
        ct.ThrowIfCancellationRequested();
        if(result.Hint!=null)return new(null,result.Items,result.Hint);
        var token=Guid.NewGuid().ToString("N");
        approval=new(token,result.Files);
        return new(token,result.Items.Select(i=>i with {Tags=new(i.Tags)}).ToArray());
    }

    async Task Validate(Planned plan,bool preflight=false)
    {
        var track=plan.Item.Track;
        var current=await Fresh(track.Id,default);
        if(current.Identity!=track.Identity || current.Parts[0]!=track.Parts[0] ||
            current.Title!=track.Title || current.Album!=track.Album || current.Artist!=track.Artist ||
            current.Performer!=track.Performer || current.AlbumId!=track.AlbumId || current.Year!=track.Year ||
            current.Number!=track.Number || current.Disc!=track.Disc)
            throw new IOException("Plex metadata changed. Reopen Fix Match for "+track.Title+".");
        await Task.Run(()=>{
            var maps=Mapping.Saved(store,scope);
            if(MappedFiles.Match(track.FilePath,maps)!=plan.Mapping || MappedFiles.Match(plan.Item.Destination,maps)!=plan.Mapping ||
                Resolve(track.FilePath,plan.Mapping,false)!=plan.Path || File.GetLastWriteTimeUtc(plan.Path)!=plan.Modified ||
                new FileInfo(plan.Path).Length!=track.Parts[0].Size ||
                preflight && Replacement.Digest(plan.Path)!=plan.Digests.Original ||
                plan.Move is {} move && (Resolve(move.To,move.Mapping,true)!=move.Target || Path.Exists(move.Target)))
                throw new IOException("A file, destination or mapping changed. Review the match again.");
        });
    }

    public async Task<MoveCheck> Apply(string previewToken,
        Func<Track,Dictionary<string,string>,string,ArtistRelocation?,MatchDigests,Task> write,
        Func<bool> stillActive,Action<string>? report=null,bool notifyPlex=true)
    {
        var approved=Interlocked.Exchange(ref approval,null);
        if(approved==null || approved.Token!=previewToken)throw new IOException("Preview these matches again before applying.");
        void CheckConnection(){if(!stillActive())throw new IOException("The connected Plex library changed.");}
        var batch=(notifyPlex ? "match:" : "match-local:")+Guid.NewGuid().ToString("N");
        List<MatchItem> done=[];
        string? error=null;
        try
        {
            report?.Invoke("Checking the approved files and destinations…");
            // Check the entire selection before any write and check each item
            // at commit time. Check the primary last so it needn't be read twice.
            foreach(var file in approved.Files.Skip(1)){CheckConnection();await Validate(file,preflight:true);}
            foreach(var file in approved.Files)
            {
                var item=file.Item;
                CheckConnection();
                await Validate(file);
                CheckConnection();
                report?.Invoke($"Saving {done.Count+1} of {approved.Files.Length} · {item.Track.Title}");
                await write(item.Track,new(item.Tags),batch,file.Move,file.Digests);
                done.Add(item);
            }
        }
        catch(Exception ex) when(done.Count>0)
        {
            error=$"Stopped at “{approved.Files[done.Count].Item.Track.Title}”: {ex.Message}";
        }
        saved=done.ToArray();
        var summary=approved.Files.Length==1 ? "Saved and verified 1 file." : $"Saved and verified {saved.Length} of {approved.Files.Length} files.";
        summary+=" Final "+(saved.Length==1 ? "file matched" : "files matched")+" the preview byte for byte. "+
            (saved.Length==1 ? "Original backup verified." : "Original backups verified.");
        if(approved.Files.Take(saved.Length).Any(p=>p.Move!=null))summary+=" No copies remained at the old paths.";
        fileReceipt=summary;
        if(error!=null)summary+=" "+error;
        if(!notifyPlex)
            return new([],summary+" No Plex update requested. Plex may still show the previous album until its next automatic update.",false)
                {Partial=error!=null};
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(3));
        MoveCheck check;
        try
        {
            CheckConnection();
            report?.Invoke("Files saved. Notifying Plex about the affected tracks…");
            await MovedFiles.NotifyMatches(server,scope,approved.Files.Take(saved.Length)
                .Select(p=>(p.Item.Track,p.Item.Destination,p.Mapping)),timeout.Token);
            check=await ReadIndex(timeout.Token);
        }
        catch(Exception)
        {
            check=new([],"Plex hasn’t confirmed the update. You don’t need to apply the changes again.",false);
        }
        awaitingIndex=error==null && !check.Confirmed && stillActive() ? check : null;
        return check with {Message=summary+"\n"+check.Message,Confirmed=error==null && check.Confirmed,
            Partial=error!=null,Watch=awaitingIndex!=null};
    }

    // Read-only: a delayed scanner must never cause another write or scan.
    public async Task<MoveCheck> CheckPlex(CancellationToken ct)
    {
        if(saved.Length==0)throw new IOException("There are no saved matches to check.");
        awaitingIndex=null;
        var check=await ReadIndex(ct);
        return check with {Message=fileReceipt+"\n"+check.Message};
    }

    async Task<MoveCheck> ReadIndex(CancellationToken ct,Dictionary<string,Track>? confirmed=null)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try { return await MovedFiles.VerifyMatches(server,scope,saved,timeout.Token,confirmed); }
        catch(Exception ex) when(!ct.IsCancellationRequested &&
            ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return new(confirmed ?? [],"The files are saved. Plex hasn’t returned the updated tracks yet.",false);
        }
    }

    // One cancellable watch per successful save. The UI has already patched
    // its cache with the first response, so only return newly confirmed rows.
    public async Task<MoveCheck> WatchPlex(CancellationToken ct)
    {
        var first=Interlocked.Exchange(ref awaitingIndex,null) ?? throw new IOException("No match is awaiting automatic confirmation.");
        var check=first;
        foreach(int seconds in new[]{2,8})
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds),ct).ConfigureAwait(false);
            check=await ReadIndex(ct,check.Updated).ConfigureAwait(false);
            if(check.Confirmed)break;
        }
        return check with {Message=fileReceipt+"\n"+check.Message,
            Updated=check.Updated.Where(pair=>!first.Updated.ContainsKey(pair.Key)).ToDictionary()};
    }
}
