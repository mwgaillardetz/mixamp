using System.Text.Json;
using System.Text.Json.Nodes;
using Mixamp.Core;
using Microsoft.AspNetCore.Http;

namespace Mixamp;

sealed record Request(string Action, string Id = "", string Value = "", string Extra = "", string[]? Ids = null, int Offset = 0, bool Descending = false, string SearchField = "", Track[]? Songs = null, double Seconds = 0, bool Local = false, int? TrackCount = null, long Play = 0, Cue? ExpectedCue = null);

sealed partial class MacLibrary : IDisposable
{
    readonly CastSession cast=new();
    string libraryInstance="", libraryTitle="";
    int importing;
    public Func<string[], string[]>? PickMusicFiles { get; set; }
    public Func<string, string?>? PickMusicFolder { get; set; }
    public Action<int,int?>? ArtistIndexProgress { get; set; }
    public Action? BrowseChanges { get; set; }
    public Action<string>? ImportProgress { get; set; }
    TrackMetadata? editor;
    string editorId = "";
    readonly Store store;
    readonly Account account;
    readonly Keychain keychain, profileKeychain;
    readonly SemaphoreSlim gate = new(1);
    sealed record BrowseSession(Plex Server, Scope Scope, string Instance, string[] ImportRoots,bool AllowDownloads,bool CanEdit,bool OwnServer)
    {
        public Library Library { get; } = new(Server, Scope);
    }
    volatile BrowseSession? browse;
    volatile bool initializing;
    CancellationTokenSource browseCheck = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<string,PlaylistBrowser> playlistViews=new();
    Scope scope;
    Plex? api, candidate;
    JsonNode[] servers = [], sections = [];
    string user = "", machine = "";
    bool owner, candidateOwner, candidateOwned;
    Action? rememberConnection;
    bool? selectedRoute;
    readonly QueueAudioCache queueAudio = new();
    readonly object audioLock = new();
    sealed record StreamPart(string Name, AudioRelay? Relay, CachedAudio? Cached, Navidrome? Nav = null);
    volatile StreamPart? remote;
    long currentPlay;
    void SetStream(StreamPart? next, long play=0, bool clearQueue=false)
    {
        lock (audioLock)
        {
            remote?.Relay?.Dispose();
            remote = next;
            currentPlay = play;
            if (clearQueue) queueAudio.Clear();
        }
    }
    static Task SendCached(CachedAudio audio, HttpContext context)
    {
        context.Response.Headers.XContentTypeOptions="nosniff";
        return Results.Bytes(audio.Bytes,audio.ContentType,enableRangeProcessing:true).ExecuteAsync(context);
    }
    sealed record Cover(string Id, Plex Server, string Key, bool Expanded = false);
    volatile Cover? cover, albumCover, detailCover;
    sealed record FileCover(string Id, Scope Scope, string TrackId);
    volatile FileCover? inspectorFileCover;
    sealed record DiscographyCover(Plex? Server,string Key);
    volatile Dictionary<string,DiscographyCover> discographyCovers=[];
    int artistRequest;

    string planId = "";
    Func<Task<object>>? pending;
    List<RadioOption> radioStations = [];
    List<RadioChoice> radioChoices = [];
    RadioOption? selectedRadio;
    Library Library => new(api ?? throw new IOException("Connect to Plex first."), scope);
    readonly bool fixtureHost;
    public MacLibrary(string directory,bool allowKeychainPrompt,bool fixtureHost)
    {
        this.fixtureHost=fixtureHost;
        store = new Store(directory,useCatalog:false);
        keychain = new(store);
        assistantKey = new(store,"assistantKeychainAccount","Mixamp Music Assistant");
        navCredentials = new(store,"navKeychainAccount","Mixamp Navidrome");
        allowCredentialPrompt=allowKeychainPrompt;
        profileKeychain = new(store, "plexProfileKeychainAccount");
        account = new(store, ChooseProfile, HomePin, () => keychain.Read(allowKeychainPrompt), keychain.Write,
            () => profileKeychain.Read(allowKeychainPrompt), profileKeychain.Write);
        scope = JsonSerializer.Deserialize<Scope>(store.Get("installation","lastScope") ?? "null") ?? new("","","");
    }
    static string ProfileDialog(string script, params string[] args)
    {
        var start = new System.Diagnostics.ProcessStartInfo("/usr/bin/osascript")
            { UseShellExecute = false, RedirectStandardOutput = true };
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add(script);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        string result = process.StandardOutput.ReadToEnd().TrimEnd('\r', '\n');
        process.WaitForExit();
        if (process.ExitCode != 0 || result.Length == 0) throw new OperationCanceledException();
        return result;
    }

    static int ChooseProfile(string[] names)
    {
        var choices = names.Select((name, i) => $"{i + 1}. {name}").ToArray();
        var choice = ProfileDialog("""
            on run choices
                set picked to choose from list choices with prompt "Choose your Plex Home profile"
                if picked is false then return ""
                return item 1 of picked
            end run
            """, choices);
        return Array.IndexOf(choices, choice);
    }

    static string HomePin() => ProfileDialog("""
        text returned of (display dialog "Enter your Plex Home PIN" default answer "" with hidden answer)
        """);

    async Task SelectServer(string id,CancellationToken ct,bool? remoteOnly=null)
    {
        var server = servers.FirstOrDefault(s => s.Str("clientIdentifier") == id) ?? throw new IOException("The saved Plex server is unavailable.");
        candidate?.Dispose();
        candidate = await account.Connect(server,ct,remoteOnly);
        selectedRoute = remoteOnly;
        machine = id;
        candidateOwned = server.Str("owned").ToLowerInvariant() is "true" or "1";
        candidateOwner = server["canDelete"]?.GetValue<bool>() == true;
        sections = (await candidate.Call("/library/sections",ct:ct)).Items("Directory").Where(l => l.Str("type") == "artist").ToArray();
    }
    async Task SelectLibrary(string id, CancellationToken ct)
    {
        initializing = true;
        browseCheck.Cancel(); browseCheck = new();
        try
        {
        var section = sections.FirstOrDefault(s => s.Str("key") == id) ?? throw new IOException("The music library is unavailable.");
        libraryTitle = section.Str("title");
        var importRoots = MusicImport.Roots(section);
        browse = null;match=null;discographyCovers=[];Interlocked.Increment(ref artistRequest);
        SetStream(null,clearQueue:true);
        api?.Dispose(); api = candidate; candidate = null;
        owner = candidateOwner; scope = new(user,machine,id); libraryInstance=Guid.NewGuid().ToString("N");
        playlistViews.Clear();
        var session = new BrowseSession(api!,scope,libraryInstance,importRoots,
            candidateOwned || section.Str("allowSync").ToLowerInvariant() is "1" or "true",
            candidateOwned || section.Str("allowEdit").ToLowerInvariant() is "1" or "true",candidateOwned);
        Func<string,Track,Task<Mapping?>>? resolver =
            OperatingSystem.IsMacOS() && session.OwnServer && session.Scope.Server != "mixamp-demo"
                ? ResolveRangeFolder : null;
        store.ConfigureRangeFolders(session.Scope,session.ImportRoots,session.OwnServer,resolver);
        session.Library.ArtistIndexProgress += (done,total) => { if(browse==session)ArtistIndexProgress?.Invoke(done,total); };
        bool cached = await session.Library.PrepareBrowse(store, ct);
        browse=session;
        editor = null; lastEdit = null; pending = null; cover = null; albumCover = null; detailCover = null;
        radioStations.Clear(); radioChoices.Clear(); selectedRadio = null;
        rememberConnection?.Invoke();
        rememberConnection=null;
        if(selectedRoute is bool route)account.SaveRoute(machine,route);
        selectedRoute=null;
        store.Set(scope.Key,"libraryTitle",libraryTitle);
        if (servers.FirstOrDefault(s=>s.Str("clientIdentifier")==machine)?.Str("name") is { Length: > 0 } serverName)
            store.Set(scope.Key,"serverName",serverName);
        store.Set("installation","lastScope",JsonSerializer.Serialize(scope));
        if (cached) _ = CheckLibraryChanges(session, browseCheck.Token);
        }
        finally { initializing = false; }
    }
    async Task CheckLibraryChanges(BrowseSession session, CancellationToken ct)
    {
        try { if (await session.Library.CheckBrowseChanges(ct) && browse == session) BrowseChanges?.Invoke(); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or JsonException)
        { /* Keep the last complete snapshot available; Sync retries the comparison. */ }
    }
    async Task Demo(CancellationToken ct)
    {
        candidate?.Dispose();
        candidate = new Plex(new Uri("http://127.0.0.1:32491"),account.Identifier,"fixture-only");
        selectedRoute=null;rememberConnection=null;
        if ((await candidate.Call("/identity",ct:ct)).Str("machineIdentifier") != "mixamp-demo") throw new IOException("Demo server unavailable.");
        sections = (await candidate.Call("/library/sections",ct:ct)).Items("Directory").ToArray();
        machine = "mixamp-demo"; user = "demo"; candidateOwned = candidateOwner = true; await SelectLibrary("1", ct);
    }
    async Task<object> ImportMusic(Request r, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref importing, 1) != 0) throw new IOException("An import is already in progress.");
        try
        {
            var session = browse ?? throw new IOException("Connect to a Plex music library first.");
            if (session.Instance != r.Extra || !session.ImportRoots.Contains(r.Id))
                throw new IOException("The library changed. Open Import music again.");
            if (PickMusicFiles == null || PickMusicFolder == null) throw new IOException("Open the desktop app to import music.");
            if (r.Action == "importFolder")
            {
                var picked = PickMusicFolder("Choose the local or mounted folder for " + r.Id);
                if (picked == null) return new { canceled = true };
                store.Set(session.Scope.Key, "import-folder:" + r.Id, picked);
                return new { summary = "Import folder saved." };
            }
            var files = PickMusicFiles(MusicImport.Extensions);
            if (files.Length == 0) return new { canceled = true };
            var folder = MusicImport.SavedFolder(store, session.Scope, r.Id, Mapping.Saved(store,session.Scope));
            if (folder == null || !Directory.Exists(folder))
            {
                folder = PickMusicFolder("Choose the local or mounted folder for " + r.Id);
                if (folder == null) return new { canceled = true };
            }
            if (browse != session) throw new IOException("The library changed. Open Import music again.");
            store.Set(session.Scope.Key, "import-folder:" + r.Id, folder);
            var result = await MusicImport.Run(session.Server, session.Scope, r.Id, folder, files,
                (i, name) => ImportProgress?.Invoke($"Importing {i} of {files.Length} · {name}"), ct);
            if(result.Copied>0)session.Library.InvalidateArtistIndex();
            return result;
        }
        finally { Volatile.Write(ref importing, 0); }
    }

    async Task<object> InspectorCommand(Request r,CancellationToken ct)
    {
        switch (r.Action)
        {
            case "inspectorInfo":
            case "favorite":
            case "lyrics":
            {
                var selectedScope=scope;
                if (r.Extra.Length!=0 && r.Extra!=selectedScope.Key)
                    throw new IOException("The library changed. Reopen Downloads.");
                bool local=r.Id.StartsWith("local-",StringComparison.Ordinal);
                bool nav=r.Id.StartsWith("nav:",StringComparison.Ordinal);
                if (r.Action=="favorite")
                {
                    if (r.Value is not ("on" or "off")) throw new ArgumentException("Invalid favorite setting.");
                    store.SetFavorite(selectedScope,r.Id,r.Value=="on");
                    return r.Value=="on";
                }
                if (r.Action=="lyrics")
                {
                    var session=browse;
                    return await store.LyricsAsync(selectedScope,r.Id,
                        r.Extra.Length==0 && session?.Scope==selectedScope ? session.Server : null,
                        nav ? NavServer() : null,ct);
                }
                var server = local ? "On this Mac" : nav ? new Uri(NavServer().Address).Host :
                    store.Get(selectedScope.Key,"serverName") ?? api?.Origin.Host ?? "Plex";
                string? artwork=null;
                if (local || r.Extra.Length!=0)
                {
                    var image=new FileCover(Guid.NewGuid().ToString("N"),selectedScope,r.Id);
                    inspectorFileCover=image;
                    artwork="/artwork/"+image.Id;
                }
                return new { favorite=store.IsFavorite(selectedScope,r.Id),server,artwork,plays=store.LocalPlays(r.Id) };
            }
            case "trackDetails":
            {
                var session=browse ?? throw new IOException("Connect to Plex first.");
                var track=await session.Library.InspectorTrack(r.Id,ct);
                var range=await session.Library.PlaybackCue(store,track,ct);
                ct.ThrowIfCancellationRequested();
                if (session!=browse) throw new IOException("The library changed.");
                var image=track.Thumb.Length==0 ? null : new Cover(Guid.NewGuid().ToString("N"),session.Server,track.Thumb,true);
                detailCover=image;
                return new { track,range,artwork=image==null ? null : "/artwork/"+image.Id };
            }
            default: throw new ArgumentException("Unknown inspector command.");
        }
    }

    public async Task<object> Command(Request r,CancellationToken ct)
    {
        if(r.Action=="matchWatch")return await WatchMatch(r.Id,ct);
        if(r.Action.StartsWith("nav",StringComparison.Ordinal))return await NavCommand(r,ct);
        if(r.Action is "inspectorInfo" or "favorite" or "lyrics" or "trackDetails")return await InspectorCommand(r,ct);
        switch (r.Action)
        {
            case "warmQueue":
                lock (audioLock)
                {
                    if (r.Id != scope.Key || cast.DeviceName != null) return false;
                    // The cache owns the transfer lifetime, independent of this short command.
                    _ = queueAudio.WarmAsync(browse?.Server,scope,navServer,r.Ids ?? []);
                }
                return true;
            case "clearQueueAudio":
                if (r.Value=="release") SetStream(null,clearQueue:true);
                else queueAudio.Clear();
                return true;
            case "localTracks": return store.LocalTracks(r.Id);
            case "localPlaylists": return store.LocalPlaylists();
            case "createLocalPlaylist": return store.CreateLocalPlaylist(r.Value);
            case "addLocalMembers": case "removeLocalMembers":
                store.UpdateLocalPlaylist(r.Id,r.Ids ?? [],r.Action=="removeLocalMembers"); return true;
            case "deleteLocalPlaylist": store.DeleteLocalPlaylist(r.Id); return true;
            case "removeLocalMusic": store.RemoveLocalMusic(r.Ids ?? []); return true;
            case "addLocalFiles":
                var files = PickMusicFiles?.Invoke(MusicImport.Extensions) ?? throw new IOException("Open the desktop app to choose audio files.");
                await Task.Run(()=>store.AddLocalFiles(files),ct);
                return files.Length;
            case "prepareLocal":
                var track = store.LocalTrack(r.Id);
                if (!File.Exists(track.FilePath)) throw new IOException("The local audio file is missing: " + track.FilePath);
                var audio = new LocalAudio(Guid.NewGuid().ToString("N"),null,track.FilePath);
                SetStream(null,r.Play);
                localAudio = audio;
                return new {track,cue=new Cue(),url="/offline-audio/"+audio.Name,artwork=(string?)null};
            case "localPlayed": store.RecordLocalPlay(r.Id);return true;
            case "artistOverview":
                int request=Interlocked.Increment(ref artistRequest);
                var artist=new MusicCredit(r.Value,r.Id,r.Extra,r.Local);
                var session=browse;
                var overview=r.Local ? await Task.Run(()=>store.LocalArtistReleases(artist,ct),ct)
                    : await (session ?? throw new IOException("Connect to Plex first.")).Library.ArtistReleases(artist,ct);
                Dictionary<string,DiscographyCover> images=[];
                var releases=overview.Releases.Select(release=>{
                    if(release.Cover=="")return release;
                    string key=Guid.NewGuid().ToString("N");
                    images[key]=new(r.Local ? null : session!.Server,release.Cover);
                    return release with {Cover="/artwork/"+key};
                }).ToArray();
                ct.ThrowIfCancellationRequested();
                if(request==Volatile.Read(ref artistRequest))discographyCovers=images;
                return overview with { Releases=releases };
            case "creditTracks":
                var credit = new MusicCredit(r.Value,r.Id,r.Extra,r.Local);
                return credit.Local ? credit.Ordered(store.LocalTracks())
                    : await (browse ?? throw new IOException("Connect to Plex first.")).Library.CreditTracks(credit,ct);
        }
        if(r.Action=="checkUpdates")
        {
            var (installed,latest,available)=await AppUpdates.Check(ct);
            return new { installed,latest,available };
        }
        if(r.Action=="installUpdate"){await InstallUpdate(r.Value,ct);return true;}
        if(r.Action=="saveLibrarySearch")
        {
            if(r.Id!=scope.Key)return false;
            store.Set(r.Id,"librarySearch",r.Value);
            return true;
        }
        if (r.Action=="savePlayback")
        {
            if(r.Id!=scope.Key || !double.IsFinite(r.Seconds) || r.Seconds<0)return false;
            if(r.Value.Length>0)store.Set(r.Id,"playbackQueue",r.Value);
            store.Set(r.Id,"playbackClock",JsonSerializer.Serialize(new { track=r.Extra, seconds=r.Seconds }));
            return true;
        }
        if (initializing && r.Action is not ("config" or "launchSongs" or "setting" or "connectionInfo" or "endConnect"))
            throw new IOException("Library setup is still in progress.");
        if(r.Action is "downloadedIds" or "downloads" or "download" or "removeDownloads" or "removeDownloadList" or "prepareDownload")return await OfflineCommand(r,ct);
        if (r.Action == "editProgress")
        {
            var activity = lastEdit;
            return activity?.Id == r.Id ? activity.Steps() : Array.Empty<string>();
        }
        // Preferences can be saved while a Plex request is in flight.
        if (r.Action=="setting")
        {
            if (r.Id=="generatedTrackCount")
            {
                if (!int.TryParse(r.Value,out int count)) throw new ArgumentException("Choose a track count.");
                store.GeneratedTrackCount=count;
                return true;
            }
            if (r.Id is not ("sourceGroups" or "eq" or "columns" or "columnWidths" or "columnOrder" or "theme" or "clicktunesAccent" or "limeStyle" or "browseWidth" or "libraryWidth" or "sidebarWidth" or "detailsWidth" or "font" or "boldText" or "textSize" or "glass" or "songSort" or "nowPlayingVisualizer" or "startupUpdates")) throw new ArgumentException();
            if(r.Id=="startupUpdates" && r.Value is not ("on" or "off"))throw new ArgumentException("Invalid update preference.");
            if (r.Id=="sidebarWidth" && r.Value!="" && (!int.TryParse(r.Value,out int sidebarWidth) || sidebarWidth is <132 or >720))
                throw new ArgumentException("Invalid sidebar width.");
            if (r.Id=="detailsWidth" && r.Value!="" && (!int.TryParse(r.Value,out int detailsWidth) || detailsWidth is <180 or >720))
                throw new ArgumentException("Invalid track details width.");
            if (r.Id=="nowPlayingVisualizer" && !VisualizerStyles.All.Contains(r.Value)) throw new ArgumentException("Unknown visualizer.");
            if (r.Id=="textSize" && r.Value is not ("85" or "100" or "115" or "130")) throw new ArgumentException("Unknown text size.");
            if(r.Id is "browseWidth" or "libraryWidth" && (!int.TryParse(r.Value,out int width) || width is <190 or >4096))
                throw new ArgumentException("Invalid wing width.");
            if (r.Id=="limeStyle" && r.Value is not ("traditional" or "modern")) throw new ArgumentException("Unknown player layout.");
            if (r.Id=="font" && r.Value is not ("system" or "ubuntu" or "barlow" or "atkinson" or "theme")) throw new ArgumentException("Unknown font.");
            if (r.Id=="clicktunesAccent" && ThemeCatalog.ClicktunesAccents.All(a=>a.Name!=r.Value)) throw new ArgumentException("Unknown selection accent.");
            if (r.Id=="theme" && ThemeCatalog.All.All(t=>t.Name!=r.Value)) throw new ArgumentException("Unknown theme.");
            store.Set("installation",r.Id,r.Value); return true;
        }
        if (r.Action == "importLocations")
        {
            var session = browse ?? throw new IOException("Connect to a Plex music library first.");
            return new { instance = session.Instance, roots = session.ImportRoots };
        }
        if (r.Action is "importMusic" or "importFolder") return await ImportMusic(r, ct);
        if(r.Action is "assistantInfo" or "assistantTest" or "assistantSave" or "assistantForget" or "castDevices")
            return await AssistantCommand(r,ct);
        if(r.Action=="castPlaylist")return await CastPlaylist(r,ct);
        if(r.Action is "castControl" or "castEnqueue")
        {
            if(r.Extra!=cast.DeviceId || r.Value!=libraryInstance)throw new IOException("The player or library changed.");
            if(r.Action=="castEnqueue")await cast.Enqueue(scope,CastSongs(r),r.Id=="next");
            else await cast.Control(r.Id,r.Seconds);
            return CastState(r.Play);
        }
        if(r.Action=="castState")return CastState(r.Play);
        if (r.Action=="soundOutput")
        {
            using var settings=System.Diagnostics.Process.Start("/usr/bin/open","x-apple.systempreferences:com.apple.Sound-Settings.extension");
            return true;
        }
        if (r.Action == "refreshSongs") { if (browse is {} session) await session.Library.CheckBrowseChanges(ct); return true; }
        if (r.Action == "eq") return ToneProfile.Choose(r.Value,r.Extra);
        if (r.Action is "songLetters" or "playlistLetters" or "songs" or "playlists" or "playlist" or "openPlaylist" or "closePlaylist" or "albumCover" or "albumSongs" or "albumQueue")
        {
            var session = browse ?? throw new IOException("Connect to Plex first.");
            var library = session.Library;
            if (r.Action=="albumQueue") return await library.ReadAlbumQueue(r.Id,ct);
            if (r.Action=="albumSongs") return await library.ReadAlbumSongs(r.Id,ct);
            if (r.Action=="albumCover")
            {
                var album = await library.ReadAlbumCover(r.Id,ct);
                ct.ThrowIfCancellationRequested();
                if (session != browse) throw new IOException("The library changed.");
                var art = album.Thumb.Length == 0 ? null : new Cover(Guid.NewGuid().ToString("N"),session.Server,album.Thumb,true);
                albumCover = art;
                return new { album.Title,album.Artist,artwork=art==null ? null : "/artwork/"+art.Id };
            }
            if(r.Action=="openPlaylist"){
                var view=Guid.NewGuid().ToString("N");
                playlistViews[view]=new(library,r.Id); return view;
            }
            if(r.Action=="closePlaylist")return playlistViews.TryRemove(r.Id,out _);
            if(r.Action=="songLetters")return await library.SongLetters(r.Id,r.Extra=="-1",r.Value,r.SearchField,ct);
            if(r.Action is "playlist" or "playlistLetters"){
                if(!playlistViews.TryGetValue(r.Id,out var view))throw new IOException("Reopen the playlist to continue.");
                if(r.Action=="playlistLetters")return await view.Letters(r.Value,r.Extra,r.Descending,ct);
                return await view.Read(r.Offset,r.Value,r.Extra,r.Descending,ct);
            }
            if (r.Action == "playlists")
                return (await library.Playlists(ct)).Select(p => new { id=p.Str("ratingKey"), name=p.Str("title"),
                    smart=p.Str("smart").ToLowerInvariant() is "1" or "true" });
            var page = await library.Songs(r.Offset,r.Id,r.Extra=="-1",r.Value,ct,r.SearchField);
            if (r.Offset == 0 && string.IsNullOrWhiteSpace(r.Value) && browse == session && !ct.IsCancellationRequested)
                store.SaveLaunchSongs(session.Scope,r.Id,r.Extra=="-1",page);
            return page;
        }
        await gate.WaitAsync(ct);
        try
        {
            if(r.Action=="library" || r.Action=="demo" && fixtureHost)await cast.Control("stop");
            switch(r.Action)
            {
                case "castStart":
                    var castLibrary=browse ?? throw new IOException("Connect to Plex first.");
                    if(libraryInstance!=r.Extra)throw new IOException("The library changed. Choose the speaker again.");
                    await cast.Start(r.Id,castLibrary.Server,castLibrary.Scope,CastSongs(r),r.Seconds,r.Offset);
                    queueAudio.Clear();
                    return CastState();
                case "resume":
                case "reconnect":
                    if (scope.Library == "") return false;
                    if (scope.Account == "demo" && scope.Server == "mixamp-demo") await Demo(ct);
                    else
                    {
                        PlexDiscovery discovery;
                        try { discovery = await account.DiscoverSaved(scope,r.Action=="reconnect",ct); }
                        catch(PlexSignInRequired) when(r.Action=="resume") { return new { needsSignIn=true }; }
                        user=discovery.AccountId;servers=discovery.Servers;rememberConnection=discovery.Remember;
                        await SelectServer(scope.Server,ct,r.Action=="reconnect" ? r.Value=="remote" : null);
                        if(!sections.Any(s=>s.Str("key")==scope.Library))throw new IOException("The saved music library is unavailable.");
                        if(r.Action=="reconnect")await cast.Control("stop");
                        await SelectLibrary(scope.Library, ct);
                    }
                    return ConnectionInfo();
                case "connect":
                    var found=await account.Discover(ct,freshLogin:r.Value=="fresh");
                    user=found.AccountId;servers=found.Servers;sections=[];rememberConnection=found.Remember;
                    return servers.Select(s => new { id=s.Str("clientIdentifier"), name=s.Str("name"), remote=account.RemoteOnly(s.Str("clientIdentifier")) });
                case "endConnect":
                    candidate?.Dispose();candidate=null;rememberConnection=null;selectedRoute=null;servers=[];sections=[];return true;
                case "connectionInfo":
                    return new {saved=scope.Library.Length>0, name=store.Get(scope.Key,"libraryTitle")??libraryTitle, remote=account.RemoteOnly(scope.Server)};
                case "server":
                    await SelectServer(r.Id,ct,r.Value=="remote"); return sections.Select(s => new { id=s.Str("key"), name=s.Str("title") });
                case "library": await SelectLibrary(r.Id, ct); return ConnectionInfo();
                case "demo" when fixtureHost: await Demo(ct); return ConnectionInfo();
                case "shuffleCollection":
                    return await Library.ShuffleCollection(store,r.Value,r.Id,ct);
                case "shuffleQueue":
                    return Library.ShuffleOrder(store,"queue:"+r.Value,r.Ids ?? []);
                case "shuffleRadio":
                    var shuffleSize=store.GeneratedTrackCount;
                    var randomRadio=await Library.ShuffleRadio(store,r.Id=="" ? radioStations : [radioStations[int.Parse(r.Id)]],shuffleSize);
                    var entries=randomRadio.Queue.Items("Metadata").Take(shuffleSize).Select(Track.Read).ToList();
                    return new { name=randomRadio.Station.Name,id=randomRadio.Queue.Str("playQueueID"),limit=shuffleSize,
                        cursor=entries.LastOrDefault()?.QueueItem,tracks=entries,
                        order=Library.ShuffleOrder(store,"radio:"+randomRadio.Station.Name,entries.Select(t=>t.Id).ToArray()) };
                case "stations":
                    radioStations = await Library.RadioStations();
                    return radioStations;
                case "radioChoices":
                    selectedRadio = radioStations[int.Parse(r.Id)];
                    radioChoices = await Library.RadioChoices(selectedRadio,null);
                    return radioChoices;
                case "matchOpen" or "matchSearch" or "matchMusicBrainz" or "matchSongs" or "matchChoose" or "matchPreview" or "matchVerify" or "matchApply" or "matchStatus":
                    return await MatchCommand(r,ct);
                case "metadata":
                    editor = await TrackMetadata.Open(api ?? throw new IOException("Connect to Plex first."),scope,r.Ids ?? []);
                    editorId = Guid.NewGuid().ToString();
                    return new { id=editorId, fields=editor.Fields,
                        fileTags=editor.Tracks.All(t=>t.Parts.Length==1 && TagEditor.Supported(t.FilePath)) };
                case "saveMetadata": return await SaveEdit(r,files:false);
                case "sonic":
                    var sonicSize=store.GeneratedTrackCount;
                    var similar = await Library.StartRadio(new("sonic","","Sonic radio"),[r.Id],null,sonicSize);
                    return new { id=similar.Str("playQueueID"),limit=sonicSize, tracks=similar.Items("Metadata").Take(sonicSize).Select(Track.Read).ToList() };
                case "startRadio":
                    var station = radioStations[int.Parse(r.Id)];
                    var choices = r.Ids ?? [];
                    if (station.Kind != "station" && (station != selectedRadio || choices.Except(radioChoices.Select(c=>c.Id)).Any()))
                        throw new IOException("Reopen this station and choose again.");
                    var radioSize=store.GeneratedTrackCount;
                    var radio = await Library.StartRadio(station,choices,null,radioSize);
                    return new { id=radio.Str("playQueueID"),limit=radioSize, tracks=radio.Items("Metadata").Take(radioSize).Select(Track.Read).ToList() };
                case "continueRadio":
                    return (await Library.ContinueQueue(r.Id,r.Value,r.TrackCount ?? store.GeneratedTrackCount)).Items("Metadata").Select(Track.Read).ToList();
                case "newList": return (await Library.CreatePlaylist(Required(r.Value))).Items("Metadata").Single().Str("ratingKey");
                case "removeList": await Library.DeletePlaylist(r.Id); return true;
                case "addList":
                    foreach (var id in r.Ids ?? []) await Library.AddToPlaylist(r.Id,"",await Fresh(id));
                    return true;
                case "removeEntry": await Library.Remove(r.Id,r.Value); return true;
                case "fileAccessSettings":
                    try { ConfigureFileAccess(); }
                    catch (OperationCanceledException) { }
                    return true;
                case "mapping":
                    var root=Required(r.Value).TrimEnd('/'); var mount=Path.GetFullPath(Required(r.Extra));
                    if (!r.Value.StartsWith('/') || !Directory.Exists(mount) || mount == "/") throw new IOException("Choose an existing mounted music directory.");
                    new Mapping(root,mount).Save(store,scope); return true;
                case "cue":
                    var cueScope=scope;
                    var cueLibrary=Library;
                    var cueTrack=await Fresh(r.Id);
                    var cue=r.Value==""&&r.Extra=="" ? new Cue() : new Cue(r.Value==""?null:Cue.Parse(r.Value),r.Extra==""?null:Cue.Parse(r.Extra));
                    cue.Validate(cueTrack.Duration);
                    var saved=await cueLibrary.PlaybackCue(store,cueTrack);
                    if(r.ExpectedCue is not null && r.ExpectedCue!=saved)
                        throw new IOException("The playback range changed. Reopen the editor before saving.");
                    var shared=await store.SaveRangeAsync(cueScope,cueTrack,r.ExpectedCue ?? saved,cue,Guid.NewGuid().ToString());
                    return new { shared };
                case "readCue": return await Library.PlaybackCue(store,await Fresh(r.Id));
                case "editFile":
                    var edited=await Fresh(r.Id);
                    var fileEditor=await TrackMetadata.Open(api!,scope,[edited.Id]);
                    editor=fileEditor;editorId=Guid.NewGuid().ToString();
                    return await SaveEdit(new Request("saveFileMetadata",editorId,JsonSerializer.Serialize(new Dictionary<string,string>{{r.Value,r.Extra}})),files:true);
                case "saveFileMetadata": return await SaveEdit(r,files:true);
                case "title":
                    var song=await Fresh(r.Id); var title=Required(r.Value);
                    store.Remember(scope,Guid.NewGuid().ToString(),"Rename track",new(song,"Title","","",song.Title,title));
                    await api!.SetFields(scope.Library,song,new(){["title"]=title}); return true;
                case "prepare":
                    var cached=queueAudio.Take(api,scope,null,r.Id);
                    var track=cached?.Track ?? await Fresh(r.Id,ct);
                    if (track.Parts.Length != 1) throw new IOException("Select a single-version track.");
                    var part = track.Parts[0];
                    if (string.IsNullOrEmpty(part.Key)) throw new IOException("Plex did not supply a playable media part.");
                    string extension = Path.GetExtension(part.File);
                    if (string.IsNullOrEmpty(extension)) extension = "." + part.Container;
                    if (extension.Length > 8 || extension.Any(c => c!='.' && !char.IsAsciiLetterOrDigit(c))) extension=".audio";
                    var playCue=await Library.PlaybackCue(store,track,ct);
                    ct.ThrowIfCancellationRequested();
                    var name = Guid.NewGuid().ToString("N")+extension;
                    SetStream(new(name,cached==null ? new AudioRelay(api!,part.Key,part.Size,name) : null,cached),r.Play);
                    if (track.Thumb.Length == 0) cover = null;
                    else if (cover?.Key != track.Thumb) cover = new(Guid.NewGuid().ToString("N"),api!,track.Thumb);
                    return new { url="/audio/"+name, cue=playCue, track, artwork=cover == null ? null : "/artwork/"+cover.Id };
                case "launchSongs": return (object?)store.ReadLaunchSongs(scope,r.Id,r.Extra=="-1") ?? false;
                case "config": return new { assistantEnabled=assistantKey.HasItem, navAddress=store.Get("installation","navAddress"), sourceGroups=store.Get("installation","sourceGroups"), hasPlex=scope.Library.Length>0, hasLocalPlaylists=store.LocalPlaylists().Length>0, hasLocalMusic=store.HasLocalMusic, setupNeeded=scope.Library.Length>0 && !store.HasBrowseCache(scope), hasDownloads=new OfflineLibrary(store,scope).HasTracks, remoteRoute=store.Get("server/"+scope.Server,"route")=="remote", scope=scope.Key, eq=store.Get("installation","eq") ?? "Auto", columns=store.Get("installation","columns"),
                    startupUpdates=store.Get("installation","startupUpdates")=="on",
                    generatedTrackCount=store.GeneratedTrackCount,
                    columnOrder=store.Get("installation","columnOrder"),columnWidths=store.Get("installation","columnWidths"),librarySearch=store.Get(scope.Key,"librarySearch"),
                    playbackQueue=store.Get(scope.Key,"playbackQueue"), playbackClock=store.Get(scope.Key,"playbackClock"),
                    clicktunesAccents=ThemeCatalog.ClicktunesAccents, clicktunesAccent=ThemeCatalog.ResolveClicktunesAccent(store.Get("installation","clicktunesAccent")).Name,
                    visualizerStyles=VisualizerStyles.All, nowPlayingVisualizer=VisualizerStyles.Read(store,"bars"),
                    songSort=store.Get("installation","songSort"), themes=ThemeCatalog.All, theme=ThemeCatalog.Resolve(store.Get("installation","theme")).Name,
                    sidebarWidth=store.Get("installation","sidebarWidth"), detailsWidth=store.Get("installation","detailsWidth"),
                    browseWidth=store.Get("installation","browseWidth"), libraryWidth=store.Get("installation","libraryWidth"),
                    limeStyle=store.Get("installation","limeStyle"), glass=store.Get("installation","glass")=="on", font=store.Get("installation","font") ?? "system", textSize=store.Get("installation","textSize") ?? "100", boldText=store.Get("installation","boldText")=="on" };
                case "review": return await Review(r,ct);
                case "history": return new { undo=store.HistoryName(scope,false), redo=store.HistoryName(scope,true) };
                case "apply":
                    if (pending == null || r.Id != planId) throw new IOException("Review this action again.");
                    var action=pending; pending=null; return await action();
                case "undo":
                case "redo": return ReviewHistory(r.Action == "redo");
                default: throw new IOException("Unknown action.");
            }
        }
        finally
        {
            // A cached Plex recording includes the metadata and file identity from before an edit.
            if (r.Action is "saveMetadata" or "saveFileMetadata" or "editFile" or "title" or "apply" or "matchApply")
                queueAudio.Clear();
            gate.Release();
        }
    }
    async Task SaveFileTags(IEnumerable<Track> tracks, Dictionary<string,string> tags,EditActivity activity)
    {
        if (tags.Count == 0) return;
        var moves = ArtistRelocation.Plan(store,scope,tracks,tags.GetValueOrDefault("ARTIST"),tags.GetValueOrDefault("ALBUMARTIST"));
        var batch = Guid.NewGuid().ToString();
        int written = 0;
        var scan = new List<string>();
        bool failed = false;
        try
        {
            foreach (var original in tracks)
            {
                var fresh = await Fresh(original.Id);
                if (fresh.Identity != original.Identity || tags.ContainsKey("ARTIST") && fresh.ArtistDisplay != original.ArtistDisplay ||
                    tags.ContainsKey("ALBUMARTIST") && fresh.AlbumArtistDisplay != original.AlbumArtistDisplay)
                    throw new IOException("Recording changed. Reopen Edit.");
                var move = moves.GetValueOrDefault(fresh.Id);
                await WriteFileTags(fresh,tags,batch,move,activity);
                if(move!=null || tags.ContainsKey("ALBUMARTIST"))scan.AddRange([move?.To ?? fresh.FilePath,fresh.FilePath]);
                written++;
            }
        }
        catch (Exception ex) { failed = true; throw new IOException($"{written} files updated. {ex.Message}",ex); }
        finally
        {
            if (scan.Count>0)
            {
                try { await MovedFiles.Scan(api!,scope,scan,activity.Report); }
                catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
                {
                    string message = "Could not request the Plex scan. Run Scan Library Files in Plex. "+ex.Message;
                    activity?.Report(message);
                    if (!failed) throw new IOException(message,ex);
                }
            }
        }
    }
    async Task WriteFileTags(Track edited,Dictionary<string,string> changes,string batch,ArtistRelocation? move,EditActivity? activity=null,MatchDigests? approval=null)
    {
        if(edited.Parts.Length!=1 || changes.Keys.Any(k=>k is not ("TITLE" or "ARTIST" or "ALBUM" or "ALBUMARTIST" or "GENRE" or "DATE" or "DISCNUMBER" or "TRACKNUMBER")))
            throw new IOException("Choose mapped single-part tracks and supported tags.");
        string filePath=Local(edited.FilePath);
        if(!TagEditor.Supported(filePath)) throw new IOException("Choose an MP3, FLAC, or M4A file.");
        var fileInfo=new FileInfo(filePath);
        if(fileInfo.Length!=edited.Parts[0].Size)throw new IOException("The mapped file has changed.");
        var staged=Path.Combine(fileInfo.DirectoryName!,".mixamp-"+Guid.NewGuid().ToString("N")+fileInfo.Extension);
        activity?.Report($"{activity.Current(edited)} · Comparing the shared file with the Plex original: {edited.FilePath}");
        try
        {
            File.Copy(filePath,staged);
            var identity=await TagEditor.VerifyStagedOriginal(api!,edited.Parts[0],staged,approval?.Original);
            activity?.Report($"{activity.Current(edited)} · Writing and verifying tags on a temporary copy…");
            TagEditor.EditCopy(staged,changes);
            if(Local(edited.FilePath)!=filePath)throw new IOException("The share mapping changed.");
            activity?.Report(move == null ? $"Saving tags · {edited.FilePath}" : $"Saving tags and moving · {edited.FilePath} → {move.To}");
            new Replacement(store,scope,edited.Id).CommitTags(edited,filePath,identity,staged,JsonSerializer.Serialize(changes),batch,move,approvedResult:approval?.Edited);
            activity?.Committed(edited,move);
        }
        finally {if(File.Exists(staged))File.Delete(staged);}
        if (move == null && !changes.ContainsKey("ALBUMARTIST")) await api!.Call("/library/metadata/"+Plex.E(edited.Id)+"/refresh",HttpMethod.Put);
    }
    object ConnectionInfo() => new {warning=keychain.SaveWarning ?? profileKeychain.SaveWarning, canDelete=owner,
        canEdit=browse?.CanEdit==true, libraryInstance, libraryTitle, scope=scope.Key};
    static string Required(string s) => !string.IsNullOrWhiteSpace(s) ? s.Trim() : throw new IOException("Enter a value.");
    public async Task<IResult> Artwork(string id,CancellationToken ct)
    {
        var current = cover;
        if (current?.Id != id) current = albumCover;
        if (current?.Id != id) current = detailCover;
        var fileCover=inspectorFileCover;
        bool fromFile=fileCover?.Id==id && fileCover.Scope==scope;
        discographyCovers.TryGetValue(id,out var release);
        var remote=cast.Remote?.Artwork;
        bool fromAssistant=!string.IsNullOrEmpty(remote) && ImageId(remote)==id;
        var song=cast.CurrentSong;
        var session=browse;
        bool fromPlex=session!=null && song?.Id.Length>0 && id=="cast-"+song.Id;
        if (!fromPlex && !fromAssistant && !fromFile && release==null && current?.Id!=id) return Results.NotFound();
        try
        {
            if(fromPlex)
            {
                var track=await session!.Library.InspectorTrack(song!.Id,ct);
                if(track.Thumb.Length==0 || session!=browse)return Results.NotFound();
                current=new Cover(id,session.Server,track.Thumb);
            }
            var bytes = fromAssistant ? await artClient.GetByteArrayAsync(remote!,ct) :
                fromFile ? store.InspectorCover(fileCover!.Scope,fileCover.TrackId) :
                release!=null ? (release.Server==null ? store.LocalCover(release.Key) :
                await release.Server.Thumbnail(release.Key,ct,true)) : await current!.Server.Thumbnail(current.Key,ct,current.Expanded);
            string? mime = bytes switch
            {
                [0xff,0xd8,0xff,..] => "image/jpeg",
                [137,80,78,71,13,10,26,10,..] => "image/png",
                [71,73,70,56,..] => "image/gif",
                [82,73,70,70,_,_,_,_,87,69,66,80,..] => "image/webp",
                _ => null
            };
            return mime == null ? Results.NotFound() : Results.File(bytes!,mime);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException or OperationCanceledException)
        { return Results.NotFound(); }
    }
    async Task<Track> Fresh(string id,CancellationToken ct=default)
    {
        var t=await (api ?? throw new IOException("Connect to Plex first.")).Fresh(id,ct);
        if (t.LibraryId != scope.Library) throw new IOException("Select a track in the connected library.");
        return t;
    }
    object Plan(string title, List<string> lines,Func<Task<object>> action)
    {
        planId=Guid.NewGuid().ToString("N"); pending=action;
        return new {id=planId,title,lines};
    }
    static string Component(string s)
    {
        s=Required(s).Replace('/','_').Replace('\\','_').Replace(':','_');
        if(s is "." or ".." || s.Any(char.IsControl)) throw new IOException("Invalid folder name.");
        return s;
    }
    string Local(string server)
    {
        return MappedFiles.ResolveMount(server, MappedFiles.Match(server,Mapping.Saved(store,scope)));
    }
    async Task<object> Review(Request r,CancellationToken ct)
    {
        var ids=(r.Ids ?? []).Distinct().ToArray();
        if(ids.Length==0) throw new IOException("Select tracks first.");
        if(r.Id=="delete")
        {
            if(api==null) throw new IOException("Connect to Plex first.");
            var deletion=new Deletion(api,scope,owner);
            List<DeletionReview> reviews=[];
            foreach(var id in ids) reviews.Add(await deletion.Review(id));
            return Plan("Permanently delete the selected tracks and their files?",reviews.SelectMany(d=>d.Track.Parts.Select(p=>p.File)).ToList(),async()=>{
                var deleted=new HashSet<string>();
                string? error=null;
                foreach(var d in reviews)
                {
                    try
                    {
                        if(!await deletion.Commit(d))throw new IOException("Plex still reports the track.");
                        deleted.Add(d.Track.Id);
                    }
                    catch(Exception ex) when(ex is IOException or HttpRequestException or OperationCanceledException)
                    {
                        error=$"Couldn’t confirm deletion of “{d.Track.Title}”. {ex.Message}";
                        break;
                    }
                }
                await browse!.Library.RemoveDeletedTracks(deleted);
                if(deleted.Count>0)store.ClearLaunchSongs(scope);
                return new {deleted,error};
            });
        }
        if(r.Id is not ("rename" or "organize")) throw new ArgumentException();
        var tracks = new List<Track>();
        foreach (var id in ids) tracks.Add(await Fresh(id));
        EnsureFolders(tracks);
        var moves=new List<(Track Track,string To,string Source,string Target,DateTime Modified)>();
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var t in tracks)
        {
            if(t.Parts.Length!=1) throw new IOException("Multiple media parts for "+t.Title);
            var map=MappedFiles.Match(t.FilePath,Mapping.Saved(store,scope));
            var name=map.Parts(t.FilePath)[^1];
            string dest;
            if(r.Id=="rename")
            {
                var file=Required(r.Value);
                if(ids.Length!=1 || Component(file)!=file || Path.GetExtension(file)!=Path.GetExtension(name)) throw new IOException("Keep the original filename extension.");
                dest=map.Renamed(t.FilePath,file);
            }
            else
            {
                var artist=r.Value switch {"album"=>string.IsNullOrWhiteSpace(t.Artist)?t.ArtistDisplay:t.Artist,"track"=>t.ArtistDisplay,_=>r.Extra};
                dest=map.ServerPath(Component(artist),Component(string.IsNullOrWhiteSpace(t.Album)?"Unknown Album":t.Album),name);
            }
            var src=Local(t.FilePath); var dst=Local(dest);
            if(src==dst) continue;
            if(Path.Exists(dst)||!paths.Add(dst)) throw new IOException("Destination already occupied or duplicated: "+dst);
            var info=new FileInfo(src);
            if(info.Length!=t.Parts[0].Size) throw new IOException("File size changed.");
            moves.Add((t,dest,src,dst,info.LastWriteTimeUtc));
        }
        if(moves.Count==0) throw new IOException("Files already have the requested paths.");
        return Plan(r.Id=="rename"?"Rename file":"Organize by artist",moves.Select(m=>m.Source+" → "+m.Target).ToList(),async()=>{
            string batch=Guid.NewGuid().ToString();
            var committed=new List<FileMove>();
            MoveCheck? check=null;
            try
            {
                foreach(var m in moves)
                {
                    var fresh=await Fresh(m.Track.Id);
                    if(fresh.Identity!=m.Track.Identity||fresh.Artist!=m.Track.Artist||fresh.ArtistDisplay!=m.Track.ArtistDisplay||
                        fresh.Album!=m.Track.Album||Local(m.Track.FilePath)!=m.Source||Local(m.To)!=m.Target||
                        File.GetLastWriteTimeUtc(m.Source)!=m.Modified||Path.Exists(m.Target)) throw new IOException("The move changed since review.");
                    Directory.CreateDirectory(Path.GetDirectoryName(m.Target)!);
                    string hash=Replacement.Digest(m.Source);
                    var entry=store.Remember(scope,batch,r.Id=="rename"?"Rename file":"Organize by artist",new(m.Track,"Move",m.Track.FilePath,m.To,hash,hash,m.Source,m.Target));
                    try { Replacement.MoveVerified(m.Source,m.Target,hash); }
                    catch (UnverifiedMoveException) { throw; }
                    catch { store.Forget(scope,entry); throw; }
                    committed.Add(new(m.Track,m.To));
                }
            }
            finally
            {
                if(committed.Count>0)
                {
                    await MovedFiles.Scan(api!,scope,committed.SelectMany(m=>new[]{m.Destination,m.Original.FilePath}));
                    check=await MovedFiles.Verify(api!,scope,committed);
                    await browse!.Library.UpdateArtistIndex(check.Updated);
                }
            }
            if(check?.Confirmed==false)throw new IOException($"Moved {committed.Count} file(s). "+check.Message);
            return true;
        });
    }
    object ReviewHistory(bool redo)
    {
        var scope=this.scope;
        var steps=store.LastChanges(scope, redo);
        var action = redo ? "Redo" : "Undo";
        if(steps.Count==0) throw new IOException($"No changes to {action.ToLowerInvariant()}.");
        return Plan(action+" "+steps[0].Name,steps.Select(s=>s.Change.Type=="Move"?s.Change.To+" → "+s.Change.From:s.Change.Track.Title).ToList(),async()=>{
            EnsureFolders(steps.Where(s => s.Change.Type is "Move" or "Tags").Select(s => s.Change.Track));
            var scan=new List<string>();
            var moves=new List<FileMove>();
            try
            {
                foreach(var s in steps)
                {
                    var c=s.Change;
                    if(c.Type=="Move")
                    {
                        string original=Local(c.From),moved=Local(c.To);
                        if(original!=c.SourcePath||moved!=c.TargetPath) throw new IOException("Mount mapping changed.");
                        if(!Replacement.Missing(moved))
                        {
                            if(Path.Exists(original)||Replacement.Digest(moved)!=c.After) throw new IOException("The moved file changed or its original path is occupied.");
                            Directory.CreateDirectory(Path.GetDirectoryName(original)!);
                            Replacement.MoveVerified(moved,original,c.Before);
                        }
                        else if(Replacement.Digest(original)!=c.Before) throw new IOException("Cannot verify original file.");
                    }
                    else if(c.Type=="Cue")
                    {
                        var previous=JsonSerializer.Deserialize<Cue>(c.Before)!;
                        var next=JsonSerializer.Deserialize<Cue>(c.After)!;
                        var actual=await Library.PlaybackCue(store,c.Track);
                        if(actual!=previous && actual!=next)throw new IOException("Playback range changed after this edit.");
                        await store.SaveCueAsync(scope,c.Track,previous,actual);
                    }
                    else if(c.Type=="Tags")
                    {
                        var original=Local(c.From);
                        if(original!=c.SourcePath || Path.GetDirectoryName(c.To)!=Path.GetDirectoryName(original) || new FileInfo(c.To).LinkTarget!=null)
                            throw new IOException("Backup mapping changed.");
                        var hash=Replacement.Digest(original);
                        if(hash!=c.Before)
                        {
                            if(hash!=c.After||Replacement.Digest(c.To)!=c.Before)throw new IOException("File or backup changed after editing.");
                            var opposite=c.Reverse().To;
                            if(Path.GetDirectoryName(opposite)!=Path.GetDirectoryName(original)||Path.Exists(opposite)||new FileInfo(opposite).LinkTarget!=null)
                                throw new IOException("The history backup path is occupied.");
                            File.Replace(c.To,original,opposite);
                            Replacement.VerifyReplacement(original,c.Before,opposite,c.After);
                        }
                    }
                    else if(c.Type=="Metadata") await TrackMetadata.Restore(api!,scope,c);
                    else if(c.Type=="Title")
                    {
                        var t=await Fresh(c.Track.Id);
                        if(t.Identity!=c.Track.Identity||t.Title!=c.Before&&t.Title!=c.After) throw new IOException("Track changed after this edit.");
                        if(t.Title!=c.Before)await api!.SetFields(scope.Library,t,new(){["title"]=c.Before});
                    }
                    else throw new IOException("Unknown undo operation.");
                    if(c.Type=="Tags")scan.Add(c.From);
                    if(c.Type=="Move"){scan.AddRange([c.From,c.To]);moves.Add(FileMove.Reversing(c));}
                    store.CompleteChange(scope,s,redo);
                }
            }
            finally { await MovedFiles.NotifyHistory(api!,scope,store,steps,scan,moves); }
            if(moves.Count>0 && !steps.Any(s=>s.DeferredMatch))
            {
                var check=await MovedFiles.Verify(api!,scope,moves);
                await browse!.Library.UpdateArtistIndex(check.Updated);
                if(!check.Confirmed && !steps.Any(s=>s.IsMatch))throw new IOException("Files restored. "+check.Message);
            }
            return true;
        });
    }
    public async Task Audio(string name,HttpContext context)
    {
        var stream=remote;
        if (stream == null || stream.Nav != null || name != stream.Name) { context.Response.StatusCode=404; return; }
        if (stream.Cached is {} audio) await SendCached(audio,context);
        else await stream.Relay!.Send(context);
    }
    public void Dispose()
    {
        browseCheck.Cancel();
        SetStream(null);
        queueAudio.Dispose();
        cast.Dispose();
        api?.Dispose();
        candidate?.Dispose();
    }
}
