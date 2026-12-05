using System.Text.Json;
using System.Text.Json.Nodes;
using Mixamp.Core;
using Microsoft.AspNetCore.Http;

namespace Mixamp;

sealed record Request(string Action, string Id = "", string Value = "", string Extra = "", string[]? Ids = null, int Offset = 0, bool Descending = false, string SearchField = "", CastSong[]? Songs = null, double Seconds = 0);

sealed class MacLibrary : IDisposable
{
    readonly CastSession cast=new();
    string libraryInstance="", libraryTitle="";
    int importing;
    public Func<string[], string[]>? PickMusicFiles { get; set; }
    public Func<string, string?>? PickMusicFolder { get; set; }
    public Action<int,int?>? ArtistIndexProgress { get; set; }
    public Action<string>? ImportProgress { get; set; }
    TrackMetadata? editor;
    string editorId = "";
    readonly Store store;
    readonly Account account;
    readonly Keychain keychain, profileKeychain;
    readonly SemaphoreSlim gate = new(1);
    sealed record BrowseSession(Plex Server, Scope Scope, string Instance, string[] ImportRoots)
    {
        public Library Library { get; } = new(Server, Scope);
    }
    volatile BrowseSession? browse;
    readonly System.Collections.Concurrent.ConcurrentDictionary<string,PlaylistBrowser> playlistViews=new();
    Scope scope;
    Plex? api, candidate;
    JsonNode[] servers = [], sections = [];
    string user = "", machine = "";
    bool owner, candidateOwner;
    sealed record StreamPart(string Name, AudioRelay Relay);
    volatile StreamPart? remote;
    sealed record Cover(string Id, Plex Server, string Key, bool Expanded = false);
    volatile Cover? cover, albumCover, detailCover;
    string planId = "";
    Func<Task>? pending;
    List<RadioOption> radioStations = [];
    List<RadioChoice> radioChoices = [];
    RadioOption? selectedRadio;
    Library Library => new(api ?? throw new IOException("Connect to Plex first."), scope);
    public MacLibrary(string directory,bool allowKeychainPrompt)
    {
        store = new Store(directory,useCatalog:false);
        keychain = new(store);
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

    async Task SelectServer(string id,CancellationToken ct)
    {
        var server = servers.Single(s => s.Str("clientIdentifier") == id);
        candidate?.Dispose();
        candidate = await account.Connect(server,ct);
        machine = id;
        candidateOwner = server["canDelete"]?.GetValue<bool>() == true;
        sections = (await candidate.Call("/library/sections",ct:ct)).Items("Directory").Where(l => l.Str("type") == "artist").ToArray();
    }
    void SelectLibrary(string id)
    {
        var section = sections.Single(s => s.Str("key") == id);
        libraryTitle = section.Str("title");
        var importRoots = MusicImport.Roots(section);
        api?.Dispose(); api = candidate; candidate = null;
        owner = candidateOwner; scope = new(user,machine,id); libraryInstance=Guid.NewGuid().ToString("N");
        playlistViews.Clear();
        var session = new BrowseSession(api!,scope,libraryInstance,importRoots);
        session.Library.ArtistIndexProgress += (done,total) => { if(browse==session)ArtistIndexProgress?.Invoke(done,total); };
        browse=session;
        editor = null; pending = null; remote?.Relay.Dispose(); remote = null; cover = null; albumCover = null; detailCover = null;
        radioStations.Clear(); radioChoices.Clear(); selectedRadio = null;
        store.Set("installation","lastScope",JsonSerializer.Serialize(scope));
    }
    async Task Demo(CancellationToken ct)
    {
        candidate?.Dispose();
        candidate = new Plex(new Uri("http://127.0.0.1:32491"),account.Identifier,"fixture-only");
        if ((await candidate.Call("/identity",ct:ct)).Str("machineIdentifier") != "mixamp-demo") throw new IOException("Demo server unavailable.");
        sections = (await candidate.Call("/library/sections",ct:ct)).Items("Directory").ToArray();
        machine = "mixamp-demo"; user = "demo"; candidateOwner = true; SelectLibrary("1");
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
            var mapping = JsonSerializer.Deserialize<Mapping>(store.Get(session.Scope.Key, "mount") ?? "null");
            var folder = MusicImport.SavedFolder(store, session.Scope, r.Id, mapping == null ? [] : [mapping]);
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

    public async Task<object> Command(Request r,CancellationToken ct)
    {
        // Preferences can be saved while a Plex request is in flight.
        if (r.Action=="setting")
        {
            if (r.Id is not ("eq" or "columns" or "theme" or "limeStyle" or "browseWidth" or "libraryWidth" or "font" or "boldText" or "textSize" or "glass" or "songSort" or "nowPlayingVisualizer")) throw new ArgumentException();
            if (r.Id=="nowPlayingVisualizer" && !VisualizerStyles.All.Contains(r.Value)) throw new ArgumentException("Unknown visualizer.");
            if (r.Id=="textSize" && r.Value is not ("85" or "100" or "115" or "130")) throw new ArgumentException("Unknown text size.");
            if(r.Id is "browseWidth" or "libraryWidth" && (!int.TryParse(r.Value,out int width) || width is <190 or >4096))
                throw new ArgumentException("Invalid wing width.");
            if (r.Id=="limeStyle" && r.Value is not ("traditional" or "modern")) throw new ArgumentException("Unknown player layout.");
            if (r.Id=="font" && r.Value is not ("ubuntu" or "barlow" or "atkinson" or "theme")) throw new ArgumentException("Unknown font.");
            if (r.Id=="theme" && ThemeCatalog.All.All(t=>t.Name!=r.Value)) throw new ArgumentException("Unknown theme.");
            store.Set("installation",r.Id,r.Value); return true;
        }
        if (r.Action == "importLocations")
        {
            var session = browse ?? throw new IOException("Connect to a Plex music library first.");
            return new { instance = session.Instance, roots = session.ImportRoots };
        }
        if (r.Action is "importMusic" or "importFolder") return await ImportMusic(r, ct);
        if (r.Action=="castDevices")
        {
            var instance=libraryInstance;
            return new {instance,devices=await cast.Discover()};
        }
        if (r.Action=="castControl")await cast.Control(r.Id);
        if (r.Action is "castControl" or "castState")
            return new {device=cast.DeviceName,playing=cast.Playing,song=cast.CurrentSong,index=cast.CurrentIndex,seconds=cast.Position};
        if (r.Action=="soundOutput")
        {
            using var settings=System.Diagnostics.Process.Start("/usr/bin/open","x-apple.systempreferences:com.apple.Sound-Settings.extension");
            return true;
        }
        if (r.Action == "refreshSongs"){browse?.Library.InvalidateArtistIndex();return true;}
        if (r.Action == "eq") return ToneProfile.Choose(r.Value,r.Extra);
        if (r.Action is "songs" or "playlists" or "playlist" or "openPlaylist" or "closePlaylist" or "albumCover" or "albumSongs" or "albumQueue")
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
            if(r.Action=="playlist"){
                if(!playlistViews.TryGetValue(r.Id,out var view))throw new IOException("Reopen the playlist to continue.");
                return await view.Read(r.Offset,r.Value,r.Extra,r.Descending,ct);
            }
            if (r.Action == "playlists")
                return (await library.Playlists(ct)).Select(p => new { id=p.Str("ratingKey"), name=p.Str("title") });
            var page = await library.Songs(r.Offset,r.Id,r.Extra=="-1",r.Value,ct,r.SearchField);
            if (r.Offset == 0 && string.IsNullOrWhiteSpace(r.Value) && browse == session && !ct.IsCancellationRequested)
                store.SaveLaunchSongs(session.Scope,r.Id,r.Extra=="-1",page);
            return page;
        }
        await gate.WaitAsync(ct);
        try
        {
            if(r.Action is "library" or "demo" or "reconnect")await cast.Control("stop");
            switch(r.Action)
            {
                case "castStart":
                    var castLibrary=browse ?? throw new IOException("Connect to Plex first.");
                    if(libraryInstance!=r.Extra)throw new IOException("The library changed. Choose the speaker again.");
                    await cast.Start(r.Id,castLibrary.Server,castLibrary.Scope,r.Songs ?? [],r.Seconds);
                    return cast.DeviceName!;
                case "resume":
                case "reconnect":
                    if (scope.Library == "") return false;
                    if (scope.Account == "demo" && scope.Server == "mixamp-demo") await Demo(ct);
                    else
                    {
                        (string AccountId, JsonNode[] Servers) discovery;
                        try { discovery = await account.Discover(ct,r.Action=="reconnect"); }
                        catch (PlexSignInRequired) when (r.Action=="resume") { return new { needsSignIn=true }; }
                        if (r.Action == "resume" && discovery.AccountId != scope.Account) return new { needsSignIn=true };
                        user = discovery.AccountId; servers = discovery.Servers;
                        await SelectServer(scope.Server,ct); SelectLibrary(scope.Library);
                    }
                    return new { warning=keychain.SaveWarning ?? profileKeychain.SaveWarning, canDelete=owner, libraryTitle };
                case "connect":
                    owner = false; pending = null; candidateOwner = false; servers = []; sections = [];
                    (user,servers) = await account.Discover(ct,freshLogin:r.Value=="fresh");
                    return servers.Select(s => new { id=s.Str("clientIdentifier"), name=s.Str("name") });
                case "server":
                    await SelectServer(r.Id,ct); return sections.Select(s => new { id=s.Str("key"), name=s.Str("title") });
                case "library": SelectLibrary(r.Id); return new { warning=keychain.SaveWarning ?? profileKeychain.SaveWarning, canDelete=owner, libraryTitle };
                case "demo": await Demo(ct); return new { canDelete=owner, libraryTitle };
                case "shuffleCollection":
                    return await Library.ShuffleCollection(store,r.Value,r.Id,ct);
                case "shuffleQueue":
                    return Library.ShuffleOrder(store,"queue:"+r.Value,r.Ids ?? []);
                case "shuffleRadio":
                    var randomRadio=await Library.ShuffleRadio(store,r.Id=="" ? radioStations : [radioStations[int.Parse(r.Id)]]);
                    var entries=randomRadio.Queue.Items("Metadata").Select(Track.Read).ToList();
                    return new { name=randomRadio.Station.Name,id=randomRadio.Queue.Str("playQueueID"),
                        cursor=entries.LastOrDefault()?.QueueItem,tracks=entries,
                        order=Library.ShuffleOrder(store,"radio:"+randomRadio.Station.Name,entries.Select(t=>t.Id).ToArray()) };
                case "stations":
                    radioStations = await Library.RadioStations();
                    return radioStations;
                case "radioChoices":
                    selectedRadio = radioStations[int.Parse(r.Id)];
                    radioChoices = await Library.RadioChoices(selectedRadio,null);
                    return radioChoices;
                case "metadata":
                    editor = await TrackMetadata.Open(api ?? throw new IOException("Connect to Plex first."),scope,r.Ids ?? []);
                    editorId = Guid.NewGuid().ToString();
                    return new { id=editorId, fields=editor.Fields,
                        fileTags=store.Get(scope.Key,"mount")!=null && editor.Tracks.All(t=>t.Parts.Length==1 && TagEditor.Supported(t.FilePath)) };
                case "saveMetadata":
                    if (editor == null || editorId != r.Id) throw new IOException("Reopen the metadata editor.");
                    var patch = JsonSerializer.Deserialize<Dictionary<string,string>>(r.Value) ?? throw new IOException("Missing metadata.");
                    await editor.Save(store,patch);
                    return true;
                case "sonic":
                    var similar = await Library.StartRadio(new("sonic","","Sonic radio"),[r.Id],null);
                    return new { id=similar.Str("playQueueID"), tracks=similar.Items("Metadata").Select(Track.Read).ToList() };
                case "startRadio":
                    var station = radioStations[int.Parse(r.Id)];
                    var choices = r.Ids ?? [];
                    if (station.Kind != "station" && (station != selectedRadio || choices.Except(radioChoices.Select(c=>c.Id)).Any()))
                        throw new IOException("Reopen this station and choose again.");
                    var radio = await Library.StartRadio(station,choices,null);
                    return new { id=radio.Str("playQueueID"), tracks=radio.Items("Metadata").Select(Track.Read).ToList() };
                case "continueRadio":
                    return (await Library.ContinueQueue(r.Id,r.Value)).Items("Metadata").Select(Track.Read).ToList();
                case "newList": return (await Library.CreatePlaylist(Required(r.Value))).Items("Metadata").Single().Str("ratingKey");
                case "removeList": await Library.DeletePlaylist(r.Id); return true;
                case "addList":
                    foreach (var id in r.Ids ?? []) await Library.AddToPlaylist(r.Id,"",await Fresh(id));
                    return true;
                case "removeEntry": await Library.Remove(r.Id,r.Value); return true;
                case "mapping":
                    var root=Required(r.Value).TrimEnd('/'); var mount=Path.GetFullPath(Required(r.Extra));
                    if (!r.Value.StartsWith('/') || !Directory.Exists(mount) || mount == "/") throw new IOException("Choose an existing mounted music directory.");
                    store.Set(scope.Key,"mount",JsonSerializer.Serialize(new Mapping(root,mount))); return true;
                case "cue":
                    var cueTrack=await Fresh(r.Id);
                    var cue=r.Value==""&&r.Extra=="" ? new Cue() : new Cue(r.Value==""?null:Cue.Parse(r.Value),r.Extra==""?null:Cue.Parse(r.Extra));
                    cue.Validate(cueTrack.Duration);
                    var saved=await Library.PlaybackCue(store,cueTrack);
                    if(saved!=cue)
                    {
                        store.Remember(scope,Guid.NewGuid().ToString(),"Edit playback range",new(cueTrack,"Cue","","",JsonSerializer.Serialize(saved),JsonSerializer.Serialize(cue)));
                        store.SaveCue(scope,cueTrack,cue);
                    }
                    return true;
                case "trackDetails":
                    var selected = await Fresh(r.Id,ct);
                    var range = await Library.PlaybackCue(store,selected,ct);
                    ct.ThrowIfCancellationRequested();
                    detailCover = selected.Thumb.Length == 0 ? null : new Cover(Guid.NewGuid().ToString("N"),api!,selected.Thumb);
                    return new { range, artwork = detailCover == null ? null : "/artwork/"+detailCover.Id };
                case "readCue": return await Library.PlaybackCue(store,await Fresh(r.Id));
                case "editFile":
                    var edited=await Fresh(r.Id);
                    await SaveFileTags([edited],new(){{r.Value,r.Extra}});
                    return true;
                case "saveFileMetadata":
                    if(editor==null || editorId!=r.Id)throw new IOException("Reopen the editor.");
                    var tags=JsonSerializer.Deserialize<Dictionary<string,string>>(r.Value) ?? throw new IOException("Missing file tags.");
                    await SaveFileTags(editor.Tracks,tags);
                    return true;
                case "title":
                    var song=await Fresh(r.Id); var title=Required(r.Value);
                    store.Remember(scope,Guid.NewGuid().ToString(),"Rename track",new(song,"Title","","",song.Title,title));
                    await api!.SetFields(scope.Library,song,new(){["title"]=title}); return true;
                case "prepare":
                    var track=await Fresh(r.Id,ct);
                    if (track.Parts.Length != 1) throw new IOException("Select a single-version track.");
                    var part = track.Parts[0];
                    if (string.IsNullOrEmpty(part.Key)) throw new IOException("Plex did not supply a playable media part.");
                    string extension = Path.GetExtension(part.File);
                    if (string.IsNullOrEmpty(extension)) extension = "." + part.Container;
                    if (extension.Length > 8 || extension.Any(c => c!='.' && !char.IsAsciiLetterOrDigit(c))) extension=".audio";
                    var playCue=await Library.PlaybackCue(store,track,ct);
                    ct.ThrowIfCancellationRequested();
                    var name = Guid.NewGuid().ToString("N")+extension;
                    remote?.Relay.Dispose();
                    remote = new(name,new AudioRelay(api!,part.Key,part.Size,name));
                    if (track.Thumb.Length == 0) cover = null;
                    else if (cover?.Key != track.Thumb) cover = new(Guid.NewGuid().ToString("N"),api!,track.Thumb);
                    return new { url="/audio/"+remote.Name, cue=playCue, track, artwork=cover == null ? null : "/artwork/"+cover.Id };
                case "launchSongs": return (object?)store.ReadLaunchSongs(scope,r.Id,r.Extra=="-1") ?? false;
                case "config": return new { eq=store.Get("installation","eq") ?? "Auto", columns=store.Get("installation","columns"),
                    visualizerStyles=VisualizerStyles.All, nowPlayingVisualizer=VisualizerStyles.Read(store,"bars"),
                    songSort=store.Get("installation","songSort"), themes=ThemeCatalog.All, theme=ThemeCatalog.Resolve(store.Get("installation","theme")).Name,
                    browseWidth=store.Get("installation","browseWidth"), libraryWidth=store.Get("installation","libraryWidth"),
                    limeStyle=store.Get("installation","limeStyle"), glass=store.Get("installation","glass")=="on", font=store.Get("installation","font") ?? "ubuntu", textSize=store.Get("installation","textSize") ?? "100", boldText=store.Get("installation","boldText")=="on" };
                case "review": return await Review(r);
                case "history": return new { undo=store.HistoryName(scope,false), redo=store.HistoryName(scope,true) };
                case "apply":
                    if (pending == null || r.Id != planId) throw new IOException("Review this action again.");
                    var action=pending; pending=null; await action(); return true;
                case "undo":
                case "redo": return ReviewHistory(r.Action == "redo");
                default: throw new IOException("Unknown action.");
            }
        }
        finally { gate.Release(); }
    }
    async Task SaveFileTags(IEnumerable<Track> tracks, Dictionary<string,string> tags)
    {
        if (tags.Count == 0) return;
        var moves = ArtistRelocation.Plan(store,scope,tracks,tags.GetValueOrDefault("ARTIST"));
        var batch = Guid.NewGuid().ToString();
        int written = 0;
        bool moved = false;
        try
        {
            foreach (var original in tracks)
            {
                var fresh = await Fresh(original.Id);
                if (fresh.Identity != original.Identity || tags.ContainsKey("ARTIST") && fresh.ArtistDisplay != original.ArtistDisplay)
                    throw new IOException("Recording changed. Reopen Edit.");
                var move = moves.GetValueOrDefault(fresh.Id);
                await WriteFileTags(fresh,tags,batch,move);
                moved |= move != null;
                written++;
            }
        }
        catch (Exception ex) { throw new IOException($"{written} files updated. {ex.Message}",ex); }
        finally { if (moved) await Rescan(); }
    }
    async Task WriteFileTags(Track edited,Dictionary<string,string> changes,string batch,ArtistRelocation? move)
    {
        if(edited.Parts.Length!=1 || changes.Keys.Any(k=>k is not ("TITLE" or "ARTIST" or "ALBUM" or "ALBUMARTIST" or "GENRE" or "DATE" or "DISCNUMBER" or "TRACKNUMBER")))
            throw new IOException("Choose mapped single-part tracks and supported tags.");
        string filePath=Local(edited.FilePath);
        if(!TagEditor.Supported(filePath)) throw new IOException("Choose an MP3, FLAC, or M4A file.");
        var fileInfo=new FileInfo(filePath);
        if(fileInfo.Length!=edited.Parts[0].Size)throw new IOException("The mapped file has changed.");
        var staged=Path.Combine(fileInfo.DirectoryName!,".mixamp-"+Guid.NewGuid().ToString("N")+fileInfo.Extension);
        var identity=Replacement.Digest(filePath);
        try
        {
            await using(var original=File.Create(staged)) await api!.CopyOriginal(edited.Parts[0].Key,original,default);
            if(Replacement.Digest(staged)!=identity)throw new IOException("Mapped file differs from the server original.");
            TagEditor.EditCopy(staged,changes);
            if(Local(edited.FilePath)!=filePath)throw new IOException("The share mapping changed.");
            new Replacement(store,scope,edited.Id).CommitTags(edited,filePath,identity,staged,JsonSerializer.Serialize(changes),batch,move);
        }
        finally {if(File.Exists(staged))File.Delete(staged);}
        if (move == null) await api!.Call("/library/metadata/"+Plex.E(edited.Id)+"/refresh",HttpMethod.Put);
    }
    static string Required(string s) => !string.IsNullOrWhiteSpace(s) ? s.Trim() : throw new IOException("Enter a value.");
    public async Task<IResult> Artwork(string id,CancellationToken ct)
    {
        var current = cover;
        if (current?.Id != id) current = albumCover;
        if (current?.Id != id) current = detailCover;
        if (current == null || current.Id != id) return Results.NotFound();
        try
        {
            var bytes = await current.Server.Thumbnail(current.Key,ct,current.Expanded);
            string? mime = bytes switch
            {
                [0xff,0xd8,0xff,..] => "image/jpeg",
                [137,80,78,71,13,10,26,10,..] => "image/png",
                [71,73,70,56,..] => "image/gif",
                [82,73,70,70,_,_,_,_,87,69,66,80,..] => "image/webp",
                _ => null
            };
            return mime == null ? Results.NotFound() : Results.File(bytes,mime);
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
    object Plan(string title, List<string> lines,Func<Task> action)
    {
        planId=Guid.NewGuid().ToString("N"); pending=action;
        return new {id=planId,title,lines};
    }
    Mapping Mount => JsonSerializer.Deserialize<Mapping>(store.Get(scope.Key,"mount") ?? "null")
        ?? throw new IOException("Set the server root and mounted music folder in Library → Share mapping.");
    static string Component(string s)
    {
        s=Required(s).Replace('/','_').Replace(':','_');
        if(s is "." or ".." || s.Any(char.IsControl)) throw new IOException("Invalid folder name.");
        return s;
    }
    string Local(string server)
    {
        return MappedFiles.ResolveMount(server, Mount);
    }
    async Task<object> Review(Request r)
    {
        var ids=(r.Ids ?? []).Distinct().ToArray();
        if(ids.Length==0) throw new IOException("Select tracks first.");
        if(r.Id=="delete")
        {
            var deletion=new Deletion(api!,scope,owner);
            List<DeletionReview> reviews=[];
            foreach(var id in ids) reviews.Add(await deletion.Review(id));
            return Plan("Permanently delete selected tracks?",reviews.SelectMany(d=>d.Track.Parts.Select(p=>p.File)).ToList(),async()=>{
                foreach(var d in reviews) if(!await deletion.Commit(d)) throw new IOException("Plex still reports the track.");
            });
        }
        if(r.Id is not ("rename" or "organize")) throw new ArgumentException();
        var moves=new List<(Track Track,string To,string Source,string Target,DateTime Modified)>();
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var id in ids)
        {
            var t=await Fresh(id);
            if(t.Parts.Length!=1) throw new IOException("Multiple media parts for "+t.Title);
            var name=Path.GetFileName(t.FilePath);
            string dest;
            if(r.Id=="rename")
            {
                var file=Required(r.Value);
                if(ids.Length!=1 || Component(file)!=file || Path.GetExtension(file)!=Path.GetExtension(name)) throw new IOException("Keep the original filename extension.");
                dest=t.FilePath[..(t.FilePath.LastIndexOf('/')+1)]+file;
            }
            else
            {
                var artist=r.Value switch {"album"=>string.IsNullOrWhiteSpace(t.Artist)?t.ArtistDisplay:t.Artist,"track"=>t.ArtistDisplay,_=>r.Extra};
                dest=$"{Mount.ServerRoot.TrimEnd('/')}/{Component(artist)}/{Component(string.IsNullOrWhiteSpace(t.Album)?"Unknown Album":t.Album)}/{name}";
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
                    try { File.Move(m.Source,m.Target,false); }
                    catch { if(File.Exists(m.Source))store.Forget(scope,entry); throw; }
                }
            }
            finally { await Rescan(); }
        });
    }
    Task Rescan() => api!.Call("/library/sections/"+Plex.E(scope.Library)+"/refresh");
    object ReviewHistory(bool redo)
    {
        var steps=store.LastChanges(scope, redo);
        var action = redo ? "Redo" : "Undo";
        if(steps.Count==0) throw new IOException($"No changes to {action.ToLowerInvariant()}.");
        return Plan(action+" "+steps[0].Name,steps.Select(s=>s.Change.Type=="Move"?s.Change.To+" → "+s.Change.From:s.Change.Track.Title).ToList(),async()=>{
            foreach(var s in steps)
            {
                var c=s.Change;
                if(c.Type=="Move")
                {
                    string original=Local(c.From),moved=Local(c.To);
                    if(original!=c.SourcePath||moved!=c.TargetPath) throw new IOException("Mount mapping changed.");
                    if(File.Exists(moved))
                    {
                        if(Path.Exists(original)||Replacement.Digest(moved)!=c.After) throw new IOException("The moved file changed or its original path is occupied.");
                        Directory.CreateDirectory(Path.GetDirectoryName(original)!); File.Move(moved,original,false);
                    }
                    else if(Replacement.Digest(original)!=c.Before) throw new IOException("Cannot verify original file.");
                }
                else if(c.Type=="Cue")
                {
                    var previous=JsonSerializer.Deserialize<Cue>(c.Before)!;
                    var next=JsonSerializer.Deserialize<Cue>(c.After)!;
                    var actual=await Library.PlaybackCue(store,c.Track);
                    if(actual!=previous && actual!=next)throw new IOException("Playback range changed after this edit.");
                    store.SaveCue(scope,c.Track,previous);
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
                store.CompleteChange(scope,s,redo);
            }
            if(steps.Any(s=>s.Change.Type is "Move" or "Tags")) await Rescan();
        });
    }
    public async Task Audio(string name,HttpContext context)
    {
        var stream=remote;
        if (stream == null || name != stream.Name) { context.Response.StatusCode=404; return; }
        await stream.Relay.Send(context);
    }
    public void Dispose(){Task.Run(()=>cast.Control("stop")).GetAwaiter().GetResult();remote?.Relay.Dispose();api?.Dispose();candidate?.Dispose();}
}
