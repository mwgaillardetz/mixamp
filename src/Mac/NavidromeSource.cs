using System.Text.Json;
using Mixamp.Core;
using Microsoft.AspNetCore.Http;

namespace Mixamp;

sealed partial class MacLibrary
{
    sealed record NavLogin(string Address,string Username,string Password);
    readonly Keychain navCredentials;
    readonly bool allowCredentialPrompt;
    volatile Navidrome? navServer;
    static readonly HttpClient stationClient=new();
    Navidrome NavServer()
    {
        if(navServer is {} active)return active;
        var saved=navCredentials.Read(allowCredentialPrompt);
        if(saved==null || JsonSerializer.Deserialize<NavLogin>(saved) is not {} login)
            throw new IOException("Reconnect to Navidrome using Add source.");
        lock (audioLock) return navServer ??= new(login.Address,login.Username,login.Password);
    }

    async Task<object> NavCommand(Request r,CancellationToken ct)
    {
        if(r.Action=="navConnect"){
            var server=new Navidrome(r.Id,r.Value,r.Extra);
            await server.Ping(ct);
            // Disposable fixture profiles keep their login in memory.
            if(!fixtureHost){
                navCredentials.Write(JsonSerializer.Serialize(new NavLogin(server.Address,server.Username,r.Extra)));
                if(navCredentials.SaveWarning!=null)throw new IOException("Keychain could not save the Navidrome login.");
                store.Set("installation","navAddress",server.Address);
            }
            lock (audioLock)
            {
                navServer=server;
                if (remote?.Nav != null) SetStream(null);
                queueAudio.Clear();
            }
            return server.Address;
        }
        var nav=NavServer();
        switch(r.Action){
            case "navSongs":return await nav.Songs(ct);
            case "navPlaylists":return await nav.Playlists(ct);
            case "navPlaylist":return await nav.Tracks(r.Id,true,ct);
            case "navAlbum":return await nav.Tracks(r.Id,false,ct);
            case "navArtist":return await nav.Artist(r.Id,ct);
            case "navStations":return (await nav.Stations(ct)).Select(s=>new {id=s.Id,title=s.Name,navStation=true,parts=Array.Empty<Part>()});
            default:throw new ArgumentException("Unknown Navidrome command.");
        }
    }

    public async Task NavMedia(string kind,string id,HttpContext ctx)
    {
        var ct=ctx.RequestAborted;
        var nav=NavServer();
        HttpResponseMessage response;
        long.TryParse(ctx.Request.Query["play"].ToString(),out var play);
        if(kind=="station"){
            lock(audioLock){
                if(play<currentPlay){ctx.Response.StatusCode=404;return;}
                SetStream(null,play,clearQueue:true);
            }
            var station=(await nav.Stations(ct)).FirstOrDefault(s=>s.Id==id);
            if(station.Url==null){ctx.Response.StatusCode=404;return;}
            using var request=new HttpRequestMessage(HttpMethod.Get,station.Url);
            response=await stationClient.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
        }else if(kind is "stream" or "cover"){
            if(kind=="stream"){
                CachedAudio? cached;
                lock (audioLock)
                {
                    // A late range request must not replace a newer track's relay or cached bytes.
                    if(play<currentPlay || nav!=navServer || !id.StartsWith(nav.Prefix,StringComparison.Ordinal)){ctx.Response.StatusCode=404;return;}
                    // Share one Take across HEAD and ranges, but not across consecutive plays of the same id.
                    var name=ctx.Request.Path+ctx.Request.QueryString;
                    var stream=remote;
                    if(stream==null || stream.Nav!=nav || stream.Name!=name){
                        stream=new(name,null,queueAudio.Take(null,scope,nav,id),nav);
                        SetStream(stream,play);
                    }
                    cached=stream.Cached;
                }
                if(cached!=null){await SendCached(cached,ctx);return;}
            }
            response=await nav.Media(id,kind=="cover",ctx.Request.Headers.Range,HttpMethods.IsHead(ctx.Request.Method),ct);
        }else{ctx.Response.StatusCode=404;return;}
        using(response){
            if(!response.IsSuccessStatusCode){ctx.Response.StatusCode=502;return;}
            var headers=response.Content.Headers;
            var type=headers.ContentType?.MediaType;
            if(kind=="cover" && type is not ("image/jpeg" or "image/png" or "image/webp" or "image/gif" or "image/avif")){ctx.Response.StatusCode=415;return;}
            ctx.Response.StatusCode=(int)response.StatusCode;
            ctx.Response.Headers.XContentTypeOptions="nosniff";
            ctx.Response.ContentType=kind=="cover" || type?.StartsWith("audio/",StringComparison.OrdinalIgnoreCase)==true ? type : "application/octet-stream";
            ctx.Response.ContentLength=headers.ContentLength;
            if(headers.ContentRange!=null)ctx.Response.Headers.ContentRange=headers.ContentRange.ToString();
            if(response.Headers.AcceptRanges.Count>0)ctx.Response.Headers.AcceptRanges=string.Join(",",response.Headers.AcceptRanges);
            if(!HttpMethods.IsHead(ctx.Request.Method))await response.Content.CopyToAsync(ctx.Response.Body,ct);
        }
    }
}
