using System.Text.Json;
using Mixamp.Core;

namespace Mixamp;

sealed partial class MacLibrary
{
    readonly Keychain assistantKey;
    sealed record AssistantLogin(string Url,string Token);
    readonly SemaphoreSlim assistantSettings=new(1);
    static readonly HttpClient artClient=new(new HttpClientHandler { AllowAutoRedirect=false,UseCookies=false })
        { Timeout=TimeSpan.FromSeconds(10),MaxResponseContentBufferSize=8*1024*1024 };

    AssistantLogin? SavedAssistant()
    {
        if(!assistantKey.HasItem)return null;
        if(assistantKey.Read(allowCredentialPrompt) is {} json && JsonSerializer.Deserialize<AssistantLogin>(json) is {} login)
            return login;
        throw new IOException("Music Assistant token missing. Save a new token or disable and forget.");
    }

    async Task<object> AssistantCommand(Request r,CancellationToken ct)
    {
        await assistantSettings.WaitAsync(ct);
        try
        {
            if(r.Action=="castDevices")
            {
                var instance=libraryInstance;
                string? warning=null;
                if(!cast.AssistantEnabled && assistantKey.HasItem)
                {
                    try
                    {
                        if(SavedAssistant() is {} login)cast.ConfigureAssistant(login.Url,login.Token);
                    }
                    catch(IOException e){warning=e.Message;} // Still allow Chromecast discovery.
                }
                return new {instance,devices=await cast.Discover(),status=warning??cast.AssistantStatus};
            }
            if(r.Action=="assistantForget")
            {
                assistantKey.ReplaceSecret(null);
                cast.ConfigureAssistant("","");
                return true;
            }
            if(r.Action=="assistantInfo")
                return new {url=SavedAssistant()?.Url??"",status=cast.AssistantEnabled?cast.AssistantStatus:assistantKey.HasItem?"Enabled":"Disabled"};

            var url=r.Id.Trim();
            if(!Uri.TryCreate(url,UriKind.Absolute,out var uri) || uri.Scheme is not ("http" or "https")
                || uri.UserInfo!="" || uri.Query!="" || uri.Fragment!="")
                throw new IOException("Enter an HTTP or HTTPS server address without credentials or query parameters.");
            var token=r.Value.Trim();
            if(token=="")
            {
                var saved=SavedAssistant();
                if(saved==null || saved.Url!=url)throw new IOException("Enter an access token for this server.");
                token=saved.Token;
            }
            var players=await CastSession.TestAssistant(url,token);
            if(r.Action=="assistantSave")
            {
                assistantKey.ReplaceSecret(JsonSerializer.Serialize(new AssistantLogin(url,token)));
                cast.ConfigureAssistant(url,token);
            }
            return players;
        }
        catch(UnauthorizedAccessException)
        {
            throw new IOException("Music Assistant rejected the access token. Create a new token in your Music Assistant profile and save it in Settings.");
        }
        finally { assistantSettings.Release(); }
    }

    // The webview only receives a local image handle. Never accept a URL from it.
    static string ImageId(string url)=>url.Length==0?"":"ma-"+Path.GetFileName(new Uri(url).AbsolutePath);
    static CastSong[] CastSongs(Request r)=>(r.Songs??[]).Select(CastSong.From).ToArray();

    async Task<object> CastPlaylist(Request r,CancellationToken ct)
    {
        var session=browse??throw new IOException("Connect to Plex first.");
        var browser=new PlaylistBrowser(session.Library,r.Id);
        var words=MusicSearch.Words(r.Value);
        List<Track> tracks=[];
        int index=-1,offset=0,visible=0;
        while(true)
        {
            var page=await browser.Read(offset,"",r.Extra,r.Descending,ct);
            if(session!=browse)throw new IOException("The library changed.");
            foreach(var track in page.Tracks)
            {
                if((words.Length==0 || track.Id!="" && MusicSearch.Matches(track,words)) && visible++==r.Offset)
                    index=tracks.Count;
                if(track.Id!="")tracks.Add(track);
            }
            if(!page.More || page.Tracks.Count==0)break;
            offset+=page.Tracks.Count;
        }
        return new {tracks,index};
    }

    readonly object castSnapshot=new();
    IReadOnlyList<CastSong> sentQueue=[];
    long queueVersion;
    object CastState(long version=-1)
    {
        var remote=cast.Remote;
        if(remote!=null)
        {
            var id=ImageId(remote.Artwork);
            remote=remote with { Artwork=id.Length==0?"":"/artwork/"+id };
        }
        lock(castSnapshot)
        {
            var songs=remote==null?Array.Empty<CastSong>():cast.Songs;
            if(!ReferenceEquals(songs,sentQueue) && !songs.SequenceEqual(sentQueue))queueVersion++;
            sentQueue=songs;
            return new {device=cast.DeviceName,target=cast.DeviceId,playing=cast.Playing,queueVersion,
                songs=remote==null || version==queueVersion?null:songs.Select(s=>s.SourceTrack ??
                    new Track("",s.Title,s.Artist,s.AlbumArtistDisplay,s.Album,"","",0,s.Number,0,
                        (long)(s.Duration*1000),"",s.Format,0,"",[])),
                index=cast.CurrentIndex,seconds=cast.Position,remote,status=cast.AssistantStatus};
        }
    }
}
