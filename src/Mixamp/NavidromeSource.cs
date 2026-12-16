using System.Security.Cryptography;
using System.Text.Json;

namespace Mixamp;

sealed partial class Session
{
    sealed record NavLogin(string Address,string Username,string Password);
    Navidrome? navServer;
    internal Navidrome NavServer
    {
        get
        {
            if(navServer!=null)return navServer;
            var encoded=Store.Get("installation","navLogin") ?? throw new IOException("Connect to Navidrome using Add source.");
            var bytes=ProtectedData.Unprotect(Convert.FromBase64String(encoded),null,DataProtectionScope.CurrentUser);
            try{
                var login=JsonSerializer.Deserialize<NavLogin>(bytes) ?? throw new IOException("Reconnect to Navidrome using Add source.");
                return navServer=new(login.Address,login.Username,login.Password);
            }finally{CryptographicOperations.ZeroMemory(bytes);}
        }
    }
    internal static bool IsNav(string id)=>id.StartsWith("nav:",StringComparison.Ordinal);
    public bool HasNav => navServer!=null || Store.Get("installation","navLogin")!=null;
    public IReadOnlyList<NavPlaylist> NavPlaylists { get; private set; }=[];
    public bool HasNavRadio { get; private set; }
    public string NavLabel { get; private set; }="Navidrome";
    NavPlaylist? navPlaylist;
    CancellationTokenSource? navPageRequest;
    const string NavSongs="Navidrome library", NavLists="Navidrome playlists", NavRadio="Navidrome radio";
    bool IsNavPage => Section is NavSongs or NavLists or NavRadio;
    readonly Dictionary<string,Uri> stationUrls=[];
    async Task AddSource()
    {
        switch(Dialogs.Choose("Add source",["Plex","Local audio files","Navidrome"])){
            case 0:await OpenPlex();return;
            case 1:await LocalMusicAction("Add local audio files…");return;
        }
        var login=new NavLogin(Dialogs.Input("Navidrome server URL","https://"),Dialogs.Input("Navidrome username"),Dialogs.Password("Navidrome password"));
        var server=new Navidrome(login.Address,login.Username,login.Password);
        await server.Ping(default);
        var bytes=JsonSerializer.SerializeToUtf8Bytes(login);
        try{Store.Set("installation","navLogin",Convert.ToBase64String(ProtectedData.Protect(bytes,null,DataProtectionScope.CurrentUser)));}
        finally{CryptographicOperations.ZeroMemory(bytes);}
        queueAudio.Clear();
        navServer=server;stationUrls.Clear();NavPlaylists=[];
        WarmQueue();
        Changed(nameof(HasNav));Changed(nameof(NavPlaylists));
        await OpenNav(NavSongs);
    }
    async Task<Track[]> NavStations(CancellationToken ct)
    {
        var server=NavServer;
        var stations=await server.Stations(ct);
        ct.ThrowIfCancellationRequested();
        if(server!=NavServer)return [];
        stationUrls.Clear();
        foreach(var station in stations)stationUrls[station.Id]=station.Url;
        HasNavRadio=stations.Length>0;Changed(nameof(HasNavRadio));
        return stations.Select(s=>new Track(s.Id,s.Name,"","","","","",0,0,0,0,"","",0,"nav-radio",[])).ToArray();
    }
    internal async Task LoadNavPlaylists()
    {
        var server=NavServer;
        var lists=await server.Playlists(default);
        if(server!=NavServer)return;
        NavPlaylists=lists;Changed(nameof(NavPlaylists));
    }
    internal async Task OpenNav(string section,NavPlaylist? playlist=null)
    {
        navPlaylist=playlist;
        Section=section;Show([]);
        using var request=new CancellationTokenSource();
        navPageRequest=request;
        var ct=request.Token;
        Status="Loading "+ViewTitle+"…";
        try{
            var rows=section switch{
                NavRadio=>await NavStations(ct),
                NavLists when playlist!=null=>await NavServer.Tracks(playlist.Id,true,ct),
                NavSongs=>await NavServer.Songs(ct),
                _=>Array.Empty<Track>()
            };
            if(ct.IsCancellationRequested || Section!=section || playlist!=navPlaylist)return;
            Show(rows);Status=$"{rows.Length:N0} tracks";
            NavLabel="Navidrome";Changed(nameof(NavLabel));
            if(section==NavSongs)await RefreshNavStations();
        }catch(OperationCanceledException) when(ct.IsCancellationRequested){ }
        catch(Exception ex) when(!ct.IsCancellationRequested){
            NavLabel=ex is HttpRequestException or OperationCanceledException?"Navidrome · Offline":"Navidrome · Unavailable";Changed(nameof(NavLabel));throw;
        }finally{if(navPageRequest==request)navPageRequest=null;}
    }
    internal async Task RefreshNavStations()
    {
        try{await NavStations(default);}
        catch(Exception ex){Status=Message(ex);}
    }
    async Task<Uri> NavPlayback(Track track)
    {
        if(track.Guid!="nav-radio")return NavServer.StreamUri(track.Id);
        if(!stationUrls.ContainsKey(track.Id))await NavStations(default);
        return stationUrls.TryGetValue(track.Id,out var url)?url:throw new IOException("This radio station is unavailable.");
    }
    internal async Task<byte[]> NavImage(string id,CancellationToken ct)
    {
        using var response=await NavServer.Media(id,true,null,false,ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(ct);
    }
}
