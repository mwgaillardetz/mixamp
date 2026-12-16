using Mixamp.Core;

namespace Mixamp;

sealed partial class MacLibrary
{
    sealed record ActiveMatch(BrowseSession Library,string Token,FixMatchSession Session,bool Saved=false);
    ActiveMatch? match;

    // Waiting for Plex must not lock the entire desktop command queue.
    // Bind both ends of the wait to the same library and completed edit.
    async Task<object> WatchMatch(string token,CancellationToken ct)
    {
        ActiveMatch active;
        CancellationToken libraryToken;
        await gate.WaitAsync(ct);
        try
        {
            if(match is not {Saved:true} current || current.Token!=token || current.Library!=browse)
                throw new IOException("This match is no longer open.");
            active=current;
            libraryToken=browseCheck.Token;
        }
        finally {gate.Release();}
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,libraryToken);
        var result=await active.Session.WatchPlex(linked.Token);
        await gate.WaitAsync(linked.Token);
        try
        {
            if(!ReferenceEquals(match,active) || active.Library!=browse)throw new IOException("The library or match changed.");
            return await MatchResult(active.Library,result);
        }
        finally {gate.Release();}
    }

    async Task<object> MatchResult(BrowseSession connected,MoveCheck result,bool saved=false)
    {
        try
        {
            if(saved || result.Updated.Count!=0)store.ClearLaunchSongs(connected.Scope);
            if(result.Updated.Count!=0)await connected.Library.UpdateArtistIndex(result.Updated);
        }
        catch(Exception) {result=result with {Message=result.Message+" Mixamp couldn’t refresh its local cache."};}
        return new {result.Message,result.Partial,result.Watch,pending=!result.Confirmed,indexed=result.Confirmed,updated=result.Updated};
    }

    async Task<MatchPreview> PreviewMatch(FixMatchSession fix,string[] ids,BrowseSession session,CancellationToken ct)
    {
        // Only a previously connected address can be retried silently.
        // A Plex path by itself is never an instruction to log in at preview.
        var attempted=new HashSet<string>();
        while(true)
        {
            Mapping? missing=null;
            var preview=await fix.Preview(ids,ct,session.ImportRoots,map=>{
                if(SmbVolume.Available(map))return true;
                missing=map;
                return false;
            });
            if(preview.Token!=null)return preview;
            if(missing==null)return preview;
            var root=missing.ServerRoot;
            var share=missing.SmbAddress is {} address ? new SmbFolder(address) : SmbFolder.FromRoot(root);
            if(share==null || missing.MountedOnly || missing.SmbAddress==null && !share.CanAutoConnect(session.OwnServer))
            {
                string folder=missing.Share.Length>0 ? missing.Share : root;
                return preview with {AccessAction="Choose music folder…",
                    AccessHint=$"Mixamp needs access to {folder}. Choose the music folder on your drive or under Network in Finder. If the server isn’t listed, press ⌘K in Finder to connect, then choose the folder."};
            }
            if(missing.SmbAddress!=null && attempted.Add(root))
            {
                try
                {
                    var mount=await Task.Run(()=>SmbVolume.Connect(share,true,silent:true),ct)
                        .WaitAsync(TimeSpan.FromSeconds(4),ct);
                    if(mount!=null)
                    {
                        var located=share.AtMount(root,mount);
                        var roots=session.ImportRoots.Concat(Mapping.Saved(store,scope).Select(m=>m.ServerRoot)).ToArray();
                        var group=preview.Items.Select(i=>i.Track).Where(t=>Mapping.RootFor(t.FilePath,roots)==root);
                        if(ShareDiscovery.Matches(located,group))
                        {
                            ct.ThrowIfCancellationRequested();
                            if(located!=missing)located.Save(store,scope);
                            continue;
                        }
                    }
                }
                catch(Exception ex) when(ex is IOException or TimeoutException or UnauthorizedAccessException) {}
            }
            return preview with {AccessAction="Connect & check files…",
                AccessHint=$"Your music share isn’t connected. Mixamp can connect to {share.Address} for you. Sign in if macOS asks."};
        }
    }

    // All commands here are serialized with library switches, tag edits and undo.
    async Task<object> MatchCommand(Request r,CancellationToken ct)
    {
        var connected=browse ?? throw new IOException("Connect to a Plex library first.");
        if(!connected.CanEdit)throw new IOException("Fix Match requires permission to edit this Plex library.");
        if(r.Action=="matchOpen")
        {
            match=null;
            if(r.Extra!=connected.Instance)throw new IOException("The Plex library changed. Select the track again.");
            var session=new FixMatchSession(connected.Library,store);
            var track=await session.Open(r.Id,ct);
            if(r.Value!="" && track.FilePath!=r.Value)
                throw new IOException("The file changed. Sync Plex and select the track again.");
            match=new(connected,Guid.NewGuid().ToString("N"),session);
            return new {match.Token,track,session.Artist,session.Title};
        }
        if(match is not {} active || active.Library!=connected || active.Saved!=(r.Action=="matchStatus") ||
            (r.Action!="matchApply" && r.Id!=active.Token))
            throw new IOException("The library or selection changed. Reopen Fix Match.");
        var fix=active.Session;
        switch(r.Action)
        {
            case "matchSearch" or "matchMusicBrainz":
                return await fix.Search(r.Value,r.Extra,r.SearchField,r.Action=="matchMusicBrainz",ct);
            case "matchSongs":
                var songs=await fix.Songs(r.Value,ct);
                return new {songs,fix.Suggested};
            case "matchChoose":
                return await fix.Choose(r.Offset,ct);
            case "matchPreview":
                return await PreviewMatch(fix,r.Ids ?? [],connected,ct);
            case "matchVerify":
                var ids=r.Ids ?? [];
                EnsureFolders(fix.Selection(ids).Select(c=>c.Track),checkingMatch:true);
                return await fix.Preview(ids,ct);
            case "matchApply" or "matchStatus":
                ct.ThrowIfCancellationRequested();
                var result=r.Action=="matchStatus" ? await fix.CheckPlex(ct) :
                    await fix.Apply(r.Id,(track,tags,batch,move,digests)=>WriteFileTags(track,tags,batch,move,approval:digests),
                        ()=>browse==connected && api==connected.Server && scope==connected.Scope,notifyPlex:r.Value!="defer");
                match=active with {Saved=true};
                return await MatchResult(connected,result,r.Action=="matchApply");
            default: throw new IOException("Unknown match command.");
        }
    }
}
