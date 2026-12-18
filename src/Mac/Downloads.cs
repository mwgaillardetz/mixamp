using Microsoft.AspNetCore.Http;
using Mixamp.Core;

namespace Mixamp;

sealed partial class MacLibrary
{
    sealed record LocalAudio(string Name, Scope? Scope, string File);
    volatile LocalAudio? localAudio;

    public IResult DownloadedAudio(string name)
    {
        var audio=localAudio;
        if(audio==null || audio.Name!=name || audio.Scope!=null && audio.Scope!=scope || !File.Exists(audio.File))return Results.NotFound();
        var types=new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
        string mime=types.TryGetContentType(audio.File,out var value) ? value : "application/octet-stream";
        return Results.File(audio.File,mime,enableRangeProcessing:true);
    }

    async Task<object> OfflineCommand(Request r,CancellationToken ct)
    {
        var selected=scope;
        var cache=new OfflineLibrary(store,selected);
        if(r.Action=="downloadedIds")return new {scope=selected.Key, ids=cache.AvailableIds()};
        if(r.Action=="downloads")
            return new { scope=selected.Key, tracks=cache.Tracks(r.Id), playlists=cache.Playlists().Select(p=>new {p.Id,p.Name}) };
        if(selected.Key!=r.Extra)throw new IOException("The library changed. Reopen Downloads.");
        if(r.Action=="removeDownloadList"){cache.RemovePlaylist(r.Id);return true;}
        if(r.Action=="removeDownloads"){cache.Remove(r.Ids ?? []);return true;}
        if(r.Action=="prepareDownload")
        {
            var entry=cache.Get(r.Id) ?? throw new IOException("This download is missing. Download the track again.");
            var (cue,_) = await store.FindCueAsync(selected,entry.Track,ct,entry.Cue);
            if (selected != scope) throw new IOException("The library changed. Reopen Downloads.");
            var audio=new LocalAudio(Guid.NewGuid().ToString("N"),selected,entry.File);
            SetStream(null,r.Play);
            localAudio=audio;
            return new {track=entry.Track,cue,url="/offline-audio/"+audio.Name,artwork=(string?)null};
        }
        var session=browse ?? throw new IOException("Connect to Plex to download music.");
        if(session.Scope!=selected)throw new IOException("The library changed. Select the tracks again.");
        if(!session.AllowDownloads)throw new IOException("Ask the server owner to enable downloads for this library.");
        return await cache.Download(session.Server,r.Ids ?? [],r.Id,r.Value,
            message=>{if(browse==session)ImportProgress?.Invoke(message);},ct);
    }
}
