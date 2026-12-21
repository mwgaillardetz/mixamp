using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mixamp.Core;

int checks = 0;
void Check(bool condition, string message)
{
    if (!condition)
        throw new Exception(message);
    checks++;
    Console.WriteLine("PASS " + message);
}
void Reject(Action act, string message)
{
    try
    {
        act();
    }
    catch
    {
        Check(true, message);
        return;
    }
    throw new Exception(message);
}
var dir = Directory.CreateTempSubdirectory("mixamp-check-");
try
{
    if (args.Length == 0 || args.Contains("--mock") || args.Contains("--assistant"))
    {
        await AssistantPlaybackChecks.Run(Check);
        await AssistantClientChecks.Run(Check);
        await AssistantResolverChecks.Run(Check);
        if (args.Contains("--assistant")) return;
    }
    var scope = new Scope("account", "fixture", "1");
    var store = new Store(dir.FullName);
    var homeOwner = new JsonObject { ["id"]=23, ["home"]=true, ["homeAdmin"]=true, ["protected"]=false, ["restricted"]=false };
    var ownedServer = new JsonObject { ["owned"]=true };
    Check(Deletion.CanDeleteTracks(homeOwner,ownedServer),"recognize the signed-in server owner without a Home PIN");
    Check(!Deletion.CanDeleteTracks(homeOwner,new JsonObject { ["owned"]=false }),"deny deletion on a shared server for the same profile");
    Check(!Deletion.CanDeleteTracks(new JsonObject { ["id"]=24, ["restricted"]=true },ownedServer),"deny deletion for a managed Home profile");
    var member = new JsonObject { ["id"]=25, ["username"]="Matt", ["home"]=true, ["homeAdmin"]=false, ["restricted"]=false };
    Check(!Deletion.CanDeleteTracks(member,ownedServer),"deny a full Home member even if the server is owned");
    member.Remove("homeAdmin");
    Check(!Deletion.CanDeleteTracks(member,ownedServer),"require a verified admin role for Home members");
    member["homeAdmin"]="1";
    member["username"]="Renamed profile";
    Check(Deletion.CanDeleteTracks(member,ownedServer),"renaming the Home admin preserves deletion access");
    Check(Deletion.CanDeleteTracks(new JsonObject { ["id"]=26, ["home"]=false },ownedServer),"allow a standalone server owner");
    Check(ThemeCatalog.Resolve(null).Name==ThemeCatalog.Clicktunes && ThemeCatalog.Resolve("Silver Halide").Name=="Silver Halide","default to Clicktunes and preserve saved themes");
    var savedAccents = new[] { "Graphite", "Dark peach", "Lime green", "iTunes blue", "Joker purple" };
    Check(savedAccents.Select(name => ThemeCatalog.ResolveClicktunesAccent(name).Name)
        .SequenceEqual(["Graphite", "Peach", "Green", "Blue", "Purple"]), "preserve saved Clicktunes colors under the shorter menu labels");
    Check(VisualizerStyles.Read(store,"bars") == VisualizerStyles.Pixels, "default to the clock-side spectrum");
    store.Set("installation","bars","off");
    Check(VisualizerStyles.Read(store,"bars") == VisualizerStyles.Off, "keep the previous hidden meter");
    store.Set("installation","visualizerBackground",VisualizerStyles.Mirror);
    Check(VisualizerStyles.Read(store,"bars") == VisualizerStyles.Mirror, "move the selected background into the meter");
    store.Set("installation","nowPlayingVisualizer",VisualizerStyles.Off);
    Check(VisualizerStyles.Read(store,"bars") == VisualizerStyles.Off, "explicit new choice takes priority");
    Track Make(int i) =>
        new(
            i.ToString(),
            $"Session {i:000000}",
            i % 7 == 0 ? "池田" : "Mira",
            "Various Artists",
            "Album " + i % 1000,
            "a" + i % 1000,
            "g",
            1,
            i % 12,
            2024,
            260000,
            "Jazz",
            "flac",
            768,
            "fixture:" + i,
            [new(i.ToString(), "/part/" + i, "/demo/" + i + ".flac", 12345, "flac")]
        );
    var artistScope = scope with { Library = "artist-order" };
    string[] artistNames = ["Therapy?", "Frank Zappa", "tHe Beatles", "A Tribe Called Quest"];
    store.Page(artistScope, artistNames.Select((name,i) => Make(i) with { Artist=name, Performer=name }).ToList(), "");
    string[] expectedArtists = ["A Tribe Called Quest", "tHe Beatles", "Frank Zappa", "Therapy?"];
    foreach (var column in new[] { "Artist", "ArtistDisplay" })
    {
        Check(store.Search(artistScope, sort:column).Select(t=>t.Artist).SequenceEqual(expectedArtists) &&
            store.Search(artistScope, sort:column, descending:true).Select(t=>t.Artist).SequenceEqual(expectedArtists.Reverse()),
            $"sort {column} by the displayed name, ignoring a leading The");
    }
    var kiss=Make(5) with {Artist=" ",Performer="KISS"};
    store.Page(artistScope,[kiss],"");
    Check(kiss.AlbumArtistDisplay=="KISS" && kiss.AlbumArtistSortKey=="KISS" &&
        (kiss with {Artist="Various Artists"}).AlbumArtistDisplay=="Various Artists" &&
        store.Search(artistScope,sort:"Artist").Select(t=>t.AlbumArtistDisplay).SequenceEqual(
            ["A Tribe Called Quest","tHe Beatles","Frank Zappa","KISS","Therapy?"]),
        "show and sort by the track credit when the album artist is blank");
    var track = Make(1);
    var discovered = ShareDiscovery.Candidates("/volume1/Music", [@"\\nas\Music", @"\\nas\Media"]).ToArray();
    Check(discovered.Any(m => m.Share == @"\\nas\Music") && discovered.Any(m => m.Share == @"\\nas\Media\Music"),
        "discover direct NAS exports and music nested below another share");
    Check(ShareDiscovery.Candidates(@"Z:\Music", [@"\\nas\Media"]).Any(m => m.Share == @"\\nas\Media\Music"),
        "discover a Plex drive-root library through a connected Windows share");
    Check(!ShareDiscovery.Candidates("/music/../private", [@"\\nas\Media"]).Any(), "discovery rejects traversing server roots");
    var discoveryFolder = Directory.CreateDirectory(Path.Combine(dir.FullName,"discovery"));
    File.WriteAllBytes(Path.Combine(discoveryFolder.FullName,"1.flac"),new byte[12345]);
    var discoveryMap = new Mapping("/demo",discoveryFolder.FullName);
    Check(ShareDiscovery.Matches(discoveryMap,[track]), "discover only a folder containing the selected file at its Plex-reported size");
    Check(!ShareDiscovery.Matches(discoveryMap,[track,Make(2)]), "discovery requires every selected file to match");
    Check(!ShareDiscovery.Matches(discoveryMap,[]), "discovery cannot identify a folder without evidence");
    File.WriteAllBytes(Path.Combine(discoveryFolder.FullName,"1.flac"),new byte[12]);
    Check(!ShareDiscovery.Matches(discoveryMap,[track]), "discovery rejects same-name files with different sizes");
    var startupStore = new Store(Path.Combine(dir.FullName,"startup"),useCatalog:false);
    var firstRange = new SongPage(Enumerable.Range(0,128).Select(Make).ToList(),31000,true);
    startupStore.SaveLaunchSongs(scope,"Title",false,firstRange);
    Check(startupStore.ReadLaunchSongs(scope,"title",false) is { Total:31000, Tracks.Count:128 } &&
        startupStore.ReadLaunchSongs(scope with { Account="other" },"Title",false)==null &&
        startupStore.ReadLaunchSongs(scope,"Title",true)==null,
        "launch snapshot retains the full scroll extent and is scoped to account, library and sort");
    startupStore.SaveLaunchSongs(scope,"Year",true,new([Make(2)],1,false));
    Check(startupStore.ReadLaunchSongs(scope,"Title",false)==null &&
        startupStore.ReadLaunchSongs(scope,"Year",true)?.Tracks.Single().Id=="2" &&
        !File.Exists(Path.Combine(dir.FullName,"startup","catalog.db")),
        "only one launch snapshot is retained across sorts");
    startupStore.Set("installation","launchSongs","{bad");
    Check(startupStore.ReadLaunchSongs(scope,"Year",true)==null,"a damaged startup snapshot falls back to live browsing");
    var virtualRows = new Mixamp.SongRows();
    var selectedRows = new Mixamp.SongRows();
    selectedRows.Apply(0,new([track],1,false),0,_=>false);
    selectedRows.Apply(0,new([track with { Title="Revalidated title" }],1,false),0,t=>ReferenceEquals(t,track));
    Check(ReferenceEquals(selectedRows[0],track), "reconnecting preserves the selected cached row identity");
    virtualRows.Apply(0, new(Enumerable.Range(0, 128).Select(Make).ToList(), 31000, true), 0, _ => false);
    var finalPlaceholder = virtualRows[30999];
    Check(virtualRows.Count == 31000 && virtualRows.IndexOf(finalPlaceholder) == 30999,
        "Windows Songs exposes the entire scrollbar after the first request");
    var pinned = virtualRows[5];
    virtualRows.Apply(30976, new(Enumerable.Range(30976, 24).Select(Make).ToList(), 31000, false),
        30976, row => ReferenceEquals(row, pinned));
    Check(virtualRows[30999].Id == "30999" && virtualRows.IndexOf(finalPlaceholder) == -1 &&
        virtualRows[0] is Mixamp.SongRows.Placeholder && virtualRows[5] == pinned && !virtualRows.HasPage(0),
        "Windows jumps directly to the last track and releases distant unselected tracks");
    Check(ToneProfile.Choose("Auto","Jazz, Blues") == ToneProfile.Warm &&
        ToneProfile.Choose("Auto","Jazz; House") == ToneProfile.Flat && ToneProfile.Choose("Auto","") == ToneProfile.Flat &&
        ToneProfile.Choose("Auto","Unclassified") == ToneProfile.Flat && ToneProfile.Choose("Punch","") == ToneProfile.Punch,
        "auto EQ selects compatible tags, ambiguous and missing tags stay flat, manual override works");
    Check(Mixamp.ArtistOrganizer.Destination(track, new Mapping("/demo", ""), "AC/DC") == "/demo/AC_DC/Album 1/1.flac",
        "artist layout keeps album and filename, sanitizes separator");
    foreach (var (from,to) in new[] {
        ("/demo/Old artist/Album [remaster]/Disc 2/song.flac", "/demo/New_Artist/Album [remaster]/Disc 2/song.flac"),
        ("/demo/Old artist/single.flac", "/demo/New_Artist/single.flac"),
        ("/demo/single.flac", "/demo/New_Artist/single.flac"),
        ("/demo/Album 1/song.flac", "/demo/New_Artist/Album 1/song.flac") })
    {
        var song = track with { Parts = [track.Parts[0] with { File = from }] };
        Check(ArtistRelocation.Destination(song,new Mapping("/demo",""),"New/Artist") == to,
            "artist edit preserves the existing layout for " + from);
    }
    Check(Mapping.RootFor("/music/live/A/song.flac",["/music","/music/live"]) == "/music/live",
        "file access uses the most specific Plex music folder");
    var windowsFolder = new Mapping(@"D:\Music", "/mnt/music");
    var windowsSong = track with { Parts = [track.Parts[0] with { File = @"d:\Music\Band\Album\Disc 2\song.flac" }] };
    Check(ArtistRelocation.Destination(windowsSong,windowsFolder,"New band") == @"D:\Music\New band\Album\Disc 2\song.flac",
        "Plex on Windows keeps the album and disc folder on an artist move");
    Check(Mapping.SmbUri("smb://nas/Media/Music%20Library").Segments.Length == 3,
        "SMB settings accept a music folder within a share");
    const string libraryRoot = @"\\NAS\Media Library\Music #1\100% Hits";
    var network = SmbFolder.FromRoot(libraryRoot + "\\")!;
    Check(network.Volume.AbsoluteUri == "smb://nas/Media%20Library" &&
        network.Address.AbsoluteUri == "smb://nas/Media%20Library/Music%20%231/100%25%20Hits",
        "UNC inference mounts only the export and escapes nested folder names once");
    Check(network.WindowsPath().Equals(libraryRoot,StringComparison.OrdinalIgnoreCase) &&
        SmbFolder.FromRoot("//nas/Music/Albums")!.WindowsPath() == @"\\nas\Music\Albums",
        "Windows resolves UNC and slash-separated network roots without another share address");
    Check(network.IsVolume(new Uri("smb://listener@NAS/Media%20Library/")) &&
        network.IsVolume(new Uri("smb://nas:445/Media%20Library")) &&
        !network.IsVolume(new Uri("smb://other/Media%20Library")) &&
        !network.IsVolume(new Uri("smb://nas/Media")) &&
        !network.IsVolume(new Uri("smb://nas:8445/Media%20Library")),
        "Finder mount reuse requires the same SMB host, port and share, not just a volume name");
    Check(network.CanAutoConnect(true) && !network.CanAutoConnect(false) &&
        SmbFolder.FromRoot(@"\\192.168.1.50\Music")!.CanAutoConnect(true) &&
        !SmbFolder.FromRoot(@"\\203.0.113.1\Music")!.CanAutoConnect(true) &&
        !SmbFolder.FromRoot("smb://nas:8445/Music")!.CanAutoConnect(true),
        "automatic network sign-in is limited to owned libraries and local SMB targets");
    Check(SmbFolder.FromRoot("/volume1/Music")==null && SmbFolder.FromRoot(@"D:\Music")==null,
        "server-local volumes and drives are not SMB addresses");
    foreach (var bad in new[]{@"\\?\UNC\nas\Music",@"\\.\Music",@"\\nas\Media\..\Other", @"\\nas\Music/Other",
        "smb://user:pass@nas/Music","smb://nas/Music/%2e%2e/Other","smb://nas/Music/a%2fb","smb://nas/Music/a%5cb"})
        Reject(()=>SmbFolder.FromRoot(bad),"reject unsafe network roots before mounting");
    var mount = dir.CreateSubdirectory("mounted-share");
    var nested = mount.CreateSubdirectory(Path.Combine("Music #1","100% Hits"));
    File.WriteAllBytes(Path.Combine(nested.FullName,"1.flac"),new byte[12345]);
    var inferred = network.AtMount(libraryRoot,mount.FullName);
    var networkSong = track with {Parts=[track.Parts[0] with {File=libraryRoot+@"\1.flac"}]};
    Check(inferred.MapsRoot(libraryRoot.ToLowerInvariant()+"\\") && inferred.Share==nested.FullName &&
        ShareDiscovery.Matches(inferred,[networkSong]) && inferred.ServerPath("Artist","1.flac")==libraryRoot+@"\Artist\1.flac",
        "verify selected files inside the nested mount and keep the Plex folder for destinations");
    var urlMap = new Mapping("smb://nas/Music",nested.FullName);
    var urlSong = urlMap.ServerPath("Band A","Track #1.flac");
    Check(urlSong=="smb://nas/Music/Band%20A/Track%20%231.flac" &&
        urlMap.Parts(urlSong).SequenceEqual(["Band A","Track #1.flac"]) &&
        urlMap.Renamed(urlSong,"New song.flac")=="smb://nas/Music/Band%20A/New%20song.flac",
        "SMB URLs round-trip local filenames in renames and moves");
    Reject(()=>urlMap.Parts("smb://nas/Music/%2e%2e/song.flac"),"reject traversal in SMB file URLs");
    try
    {
        Mapping.SmbUri("smb://user:password@nas/Music");
        throw new Exception("Expected SMB settings to reject a password in the saved address.");
    }
    catch (IOException) { }
    if (args.Contains("--artist-move"))
    {
        var unc = @"\\localhost\" + dir.FullName[0] + "$" + dir.FullName[2..];
        var maps = new[] { new Mapping("/demo", unc) };
        var source = Path.Combine(dir.FullName, "1.flac");
        var bytes = new byte[track.Parts[0].Size];
        Random.Shared.NextBytes(bytes);
        File.WriteAllBytes(source, bytes);
        var plan = Mixamp.ArtistOrganizer.Plan(track, maps, track.Artist);
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Destination)!);
        File.WriteAllText(plan.Destination, "existing");
        Reject(() => Mixamp.ArtistOrganizer.Move(plan, maps), "artist move never overwrites an existing file");
        Check(File.Exists(source) && File.ReadAllText(plan.Destination) == "existing", "collision retains both files");
        File.Delete(plan.Destination);
        var secondPlan = Mixamp.ArtistOrganizer.Plan(track, maps, "New artist");
        Mixamp.ArtistOrganizer.Move(secondPlan, maps);
        Check(!File.Exists(source) && File.ReadAllBytes(secondPlan.Destination).SequenceEqual(bytes),
            "verified SMB move into newly created artist and album directories");
        var hash = Replacement.Digest(secondPlan.Destination);
        var entry = new Change(track, "Move", track.FilePath, secondPlan.ServerDestination, hash, hash,
            secondPlan.Source, secondPlan.Destination);
        store.Remember(scope,"test batch","Organize files by artist",entry);
        File.WriteAllText(source,"occupied");
        Reject(() => Mixamp.ArtistOrganizer.RestoreFile(entry,maps),"undo protects occupied original path");
        File.Delete(source);
        var reopened = new Store(dir.FullName);
        void ReplayMove(bool redo)
        {
            var step = reopened.LastChanges(scope, redo).Single();
            Mixamp.ArtistOrganizer.RestoreFile(step.Change,maps);
            reopened.CompleteChange(scope,step,redo);
        }
        ReplayMove(false);
        Check(File.ReadAllBytes(source).SequenceEqual(bytes) && !File.Exists(secondPlan.Destination) &&
            store.LastChanges(scope).Count==0, "persistent undo restores move");
        ReplayMove(true);
        Check(!File.Exists(source) && File.ReadAllBytes(secondPlan.Destination).SequenceEqual(bytes), "redo reapplies physical move");
        ReplayMove(false);
        var backup = Path.Combine(Path.GetDirectoryName(secondPlan.Source)!, "fixture.bak");
        File.Copy(secondPlan.Source, backup);
        File.WriteAllText(secondPlan.Source, "modified tags fixture");
        var tagChange = new Change(track, "Tags", track.FilePath, backup, hash,
            Replacement.Digest(secondPlan.Source), secondPlan.Source);
        Mixamp.ArtistOrganizer.RestoreFile(tagChange, maps);
        Check(File.ReadAllBytes(source).SequenceEqual(bytes), "tag undo restores verified backup on SMB");
        Mixamp.ArtistOrganizer.RestoreFile(tagChange.Reverse(), maps);
        Check(File.ReadAllText(source) == "modified tags fixture", "redo restores edited tags");
        Mixamp.ArtistOrganizer.RestoreFile(tagChange.Reverse().Reverse(), maps);
        Check(File.ReadAllBytes(source).SequenceEqual(bytes), "repeated tag undo retains both versions");
    }

    Check(Cue.Format(248999) == "4:08" && Cue.Format(3600100) == "60:00", "display whole minutes and seconds");
    var cue = new Cue(Cue.Parse("0:42"), Cue.Parse("4:08"));
    cue.Validate(track.Duration);
    Check(
        cue.End - cue.Start == 206000 && Cue.Parse("1:02:03.45") == 3723450,
        "original and clipped durations"
    );
    foreach (var bad in new[] { "-1:05", "0:60", "1:60:00", "0:00.1234", "1 .." })
        Reject(() => Cue.Parse(bad), "reject " + bad);
    Reject(() => new Cue(1, 1).Validate(100), "reject zero length");
    Reject(() => new Cue(null, 101).Validate(100), "reject stop beyond duration");
    store.Page(scope, [track, Make(2)], "a");
    Check(store.Complete(scope, "a", 2), "complete sync");
    store.Page(scope, [track with { Title = "Changed" }], "b");
    Check(
        !store.Complete(scope, "b", 2) && store.Search(scope).Count == 2,
        "interrupted sync retains unseen tracks"
    );
    Check(
        store.Search(scope, "Chang").Single().Title == "Changed"
            && store.Search(scope, "Session").Count == 1,
        "FTS update removes old words"
    );
    var other = scope with { Server = "other" };
    store.SetFavorite(scope,track.Id,true);
    Check(new Store(dir.FullName).IsFavorite(scope,track.Id) && !store.IsFavorite(other,track.Id),
        "inspector favorites persist without crossing Plex accounts or servers");
    store.SetFavorite(scope,track.Id,false);
    Check(!store.IsFavorite(scope,track.Id), "remove a favorite without changing the recording");
    var history = scope with { Library = "history" };
    var firstChange = new Change(track,"Title","","","first","second");
    store.Remember(history,"batch","Rename",firstChange);
    store.Remember(history,"batch","Rename",firstChange with { Before="second", After="third" });
    foreach (var step in store.LastChanges(history)) store.CompleteChange(history,step,false);
    Check(new Store(dir.FullName).LastChanges(history,true).Select(x=>x.Change.Before).SequenceEqual(["second","third"]),
        "redo survives restart and replays the batch in forward order");
    store.Remember(history,"new","Rename",firstChange);
    Check(store.LastChanges(history,true).Count==0,"a new edit clears that library's redo branch");
    var mixes = scope with { Library = "mix" };
    store.Page(mixes,[track,Make(2),Make(3) with {ArtistId="h",Artist="Another artist"}],"mix");
    var seedIds = store.MixSeeds(mixes,"artist").Select(x=>x.Id).ToList();
    var mix = store.MixTrackIds(mixes,"artist",seedIds);
    Check(seedIds.Count==2 && mix.Count==3 && mix.Take(2).Contains("3") && mix.Distinct().Count()==3,
        "artist mix includes each chosen artist before repeating a seed");
    Check(store.GeneratedTrackCount == 50, "generated queues default to 50 tracks");
    var largeMix = scope with { Library = "generated-size" };
    store.Page(largeMix, Enumerable.Range(1,110).Select(Make).ToList(), "size");
    foreach (int count in new[] {25,50,75,100})
    {
        store.GeneratedTrackCount = count;
        var reopened = new Store(dir.FullName, useCatalog:false);
        Check(reopened.GeneratedTrackCount == count && reopened.Sample(largeMix).Count == count &&
            reopened.MixTrackIds(largeMix,"artist",["g"]).Count == count, $"persist and generate {count}-track samples and mixes");
    }
    Reject(() => store.GeneratedTrackCount = 26, "reject unsupported generated track counts");
    store.Set("installation","generatedTrackCount","26");
    Check(store.GeneratedTrackCount == 50, "ignore unsupported stored track counts");
    store.GeneratedTrackCount = 50;
    store.Page(other, [track], "a");
    Check(store.Search(other, "Changed").Count == 0, "server isolation");
    store.Complete(scope, "b", 1);
    Check(
        store.Search(scope).Count == 1 && store.Search(other).Count == 1,
        "confirmed removal is scoped"
    );
    await SharedRangeChecks.Run(dir.FullName, track, Check);
    await RangeFolderChecks.Run(dir.FullName, track, Check);
    store.SaveCue(scope, track, cue);
    Check(
        new Store(dir.FullName).ReadCue(scope, track) == cue
            && store.ReadCue(other, track) == new Cue(),
        "user cues survive reopen"
    );
    Check(
        store.ReadCue(scope, track with { Parts = [track.Parts[0] with { Size = 1 }] })
            == new Cue(),
        "replacement never inherits cue silently"
    );
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    File.Delete(Path.Combine(dir.FullName, "catalog.db"));
    store = new Store(dir.FullName);
    Check(store.ReadCue(scope, track) == cue, "cache rebuild preserves range");
    var rebuilt = track with { Id = "replacement-key" };
    store.Page(scope, [rebuilt], "rebuilt");
    Check(
        store.ReadCue(scope, rebuilt) == cue,
        "unique verified recording reattaches after id rebuild"
    );
    store.Page(scope, [rebuilt with { Id = "duplicate" }], "rebuilt");
    Check(
        store.ReadCue(scope, rebuilt) == new Cue(),
        "ambiguous recording never inherits old id cue"
    );
    using var api = new Plex(new Uri("http://127.0.0.1:32491"), "fixture-client", "fixture-only");
    Reject(() => api.Resolve("//example.com/escape"), "reject cross-origin media URL");
    Reject(() => MappedFiles.Resolve("/music/../escape", []), "reject traversal");
    Reject(
        () => MappedFiles.Resolve("/music-other/t.flac", [new("/music", @"\\nas\Music")]),
        "reject root prefix collision"
    );
    if (args.Contains("--scenario"))
    {
        string scenario = args[Array.IndexOf(args, "--scenario") + 1];
        int port = int.Parse(args[Array.IndexOf(args, "--scenario") + 2]);
        using var mock = new Plex(new Uri("http://127.0.0.1:" + port), "test", "fixture-only");
        var demo = new Scope("demo", "mixamp-demo", "1");
        if (scenario == "revoked")
        {
            try
            {
                await mock.Call("/identity");
                throw new Exception("Expected credential rejection.");
            }
            catch (HttpRequestException ex)
                when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                Check(true, "revoked credentials rejected");
            }
        }
        else
        {
            Check(
                (await mock.Call("/identity")).Str("machineIdentifier") == demo.Server,
                "isolated fixture identity"
            );
            var lib = new Library(mock, demo);
            if (scenario=="moved-files")
            {
                var old=await mock.Fresh("1");
                string dest="/demo/New/Album/song.wav";
                int scans=0;
                lib.ArtistIndexProgress+=(_,_)=>scans++;
                await lib.Songs(0,"artist",false,"");
                int before=scans;
                await MovedFiles.Scan(mock,demo,[dest,old.FilePath,dest]);
                var dirs=(await mock.Call("/fixture/scan")).Items("paths").Select(n=>n.ToString());
                Check(dirs.SequenceEqual(new[]{"/demo/New/Album","/demo/Old/Album"}),"scan only the two Plex folders once each");
                var progress=new List<string>();
                var result=await MovedFiles.Verify(mock,demo,[new(old,dest)],"New",report:progress.Add);
                Check(progress.Any(p=>p.Contains("has not yet indexed Artist")),"automatically wait for artist metadata after retiring the unavailable entry");
                Check(result.Confirmed && result.Updated[old.Id].Id=="2","confirm new rating key and retire missing source");
                await lib.UpdateArtistIndex(result.Updated);
                var visible=await lib.Songs(0,"artist",false,"");
                Check(scans==before && !visible.Tracks.Any(t=>t.Id=="1") && visible.Tracks.Count(t=>t.Id=="2")==1 &&
                    visible.Tracks.Any(t=>t.Id=="3"),"update the existing artist index and preserve another recording with the same title");
                var repeat=await MovedFiles.Verify(mock,demo,[new(old,dest)],wait:false);
                Check(repeat.Confirmed,"repeat the check after Plex has removed the obsolete rating key");
                var live=await mock.Fresh("4");
                var refused=await MovedFiles.Verify(mock,demo,[new(live,dest)],wait:false);
                Check(!refused.Confirmed && (await mock.Fresh("4")).FilePath==live.FilePath,"keep an available original when paths or titles overlap");
                var joined=await mock.Fresh("5");
                var split=await MovedFiles.Verify(mock,demo,[new(joined with {Parts=[joined.Parts[0]]},joined.Parts[1].File)],wait:false);
                Check(split.Confirmed && (await mock.Fresh("5")).Parts.Length==1,"remove only the missing media version when Plex keeps the rating key");
            }
            else if (scenario == "faults")
            {
                var sentinel = Make(9999);
                store.Page(demo, [sentinel], "old");
                try
                {
                    await lib.Sync(store, () => Task.CompletedTask, default);
                    throw new Exception("Expected partial sync failure.");
                }
                catch (HttpRequestException)
                {
                    Check(
                        store.Search(demo, "Session 009999").Single().Id == sentinel.Id,
                        "interrupted network scan retains an unseen cached row"
                    );
                }
                Check(
                    (await mock.Call("/fixture/rate")).Str("ready").ToLowerInvariant() == "true"
                        && (await mock.Call("/fixture/counters")).Num("retries") == 3,
                    "bounded 429 retry succeeds"
                );
                try
                {
                    await mock.Call("/fixture/redirect");
                    throw new Exception("Followed an origin-changing redirect.");
                }
                catch (HttpRequestException ex)
                    when (ex.StatusCode == System.Net.HttpStatusCode.Found) { }
                Check(
                    (await mock.Call("/fixture/counters")).Num("redirects") == 0,
                    "authenticated request never reaches redirect target"
                );
                try
                {
                    await mock.Range("/parts/1", 1000, 16, null, default);
                    throw new Exception("Accepted non-seekable response.");
                }
                catch (IOException)
                {
                    Check(true, "non-range source refused before clip playback");
                }
                try
                {
                    await lib.Stations(null);
                    throw new Exception("Expected radio denial.");
                }
                catch (HttpRequestException ex)
                    when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden)
                {
                    Check(true, "station denial retained as permission error");
                }
            }
            if (scenario == "denied")
            {
                try
                {
                    await new Deletion(mock, demo, true).Review("1");
                    throw new Exception("Expected denied deletion.");
                }
                catch (IOException)
                {
                    Check(true, "disabled server deletion");
                }
                try
                {
                    await mock.SetFields(
                        "1",
                        await mock.Fresh("1"),
                        new() { ["title"] = "disposable" }
                    );
                    throw new Exception("Expected denied edit.");
                }
                catch (HttpRequestException ex)
                    when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden)
                {
                    Check(true, "server refuses edits");
                }
            }
            if (scenario == "absent")
                Check((await lib.Stations(null)).Count == 0, "unavailable library station");
            if (scenario == "multi")
            {
                using var cache = new QueueAudioCache();
                await cache.WarmAsync(mock, demo, null, ["1", "2", "3", "4"]);
                Check(cache.Take(mock,demo,null,"1") == null && cache.Take(mock,demo,null,"4") == null,
                    "skip ambiguous recordings and limit playback lookahead to three queue slots");
                Check(cache.Take(mock,demo with { Library = "2" },null,"2") == null &&
                    cache.Take(api,demo,null,"2") == null, "never share cached audio across libraries or logins");
                var hit = cache.Take(mock,demo,null,"2");
                Check(hit?.Track?.Id == "2" && hit.Bytes.Length == hit.Track.Parts.Single().Size &&
                    hit.Bytes.AsSpan(0,4).SequenceEqual("RIFF"u8) && cache.Take(mock,demo,null,"2") == null,
                    "transfer the complete next track and metadata to playback only once");
                await cache.WarmAsync(mock,demo,null,["4"]);
                Check(cache.Take(mock,demo,null,"3") == null && cache.Take(mock,demo,null,"4") != null,
                    "queue replacement drops stale audio and fills the new window");
                var pending = cache.WarmAsync(mock,demo,null,["2","3"]);
                cache.Clear();
                await pending;
                Check(cache.Take(mock,demo,null,"2") == null && cache.Take(mock,demo,null,"3") == null,
                    "cancel queued reads on stop without publishing late audio");
                var delete = new Deletion(mock, demo, true);
                var review = await delete.Review("1");
                Check(
                    review.Track.Parts.Length == 2
                        && review.Track.Parts.Select(p => p.File).Distinct().Count() == 2,
                    "both versions listed before confirmation"
                );
            }
            if (scenario == "album")
            {
                var before = (await mock.Call("/library/metadata/a/children"))
                    .Items("Metadata")
                    .Select(Track.Read)
                    .ToArray();
                var otherAlbum = await mock.Fresh("4");
                await lib.AlbumArtist(before, "Various Artists", true, list =>
                    list.Count == before.Length
                );
                var after = (await mock.Call("/library/metadata/a/children"))
                    .Items("Metadata")
                    .Select(Track.Read)
                    .ToArray();
                Check(
                    before.All(c =>
                        after.Any(a =>
                            a.Id == c.Id
                            && a.ArtistDisplay == c.ArtistDisplay
                            && a.Artist == "Various Artists"
                        )
                    ),
                    "album grouping and track performers"
                );
                Check(
                    (await mock.Fresh("4")).Artist == otherAlbum.Artist,
                    "different album retains grouping"
                );
            }
        }
    }
    if (args.Contains("--mock"))
    {
        Check(
            (await api.Call("/identity")).Str("machineIdentifier") == "mixamp-demo",
            "verified disposable fixture identity"
        );
        var library = new Library(api, scope);
        await MatchCatalogChecks.Run(library, Check);
        var inspected = await library.InspectorTrack("2",default);
        Check(inspected.Thumb == "/library/metadata/a/thumb/1" && inspected.Album == "Room Tapes",
            "inspector resolves full album art when the track has no thumbnail");
        Check(await store.LyricsAsync(scope,"2",api,null,default) == "Test verse\nSecond line" &&
            await store.LyricsAsync(scope,"1",api,null,default) == "" &&
            await store.LyricsAsync(scope with {Library="wrong"},"2",api,null,default) == "",
            "read real Plex lyrics only for the selected library and handle missing lyrics");
        var importFolder = dir.CreateSubdirectory("import").FullName;
        var sourceFile = Path.Combine(dir.FullName, "New track.wav");
        await using (var sample = File.Create(sourceFile)) await api.CopyOriginal("/parts/2", sample, default);
        using (var file = TagLib.File.Create(sourceFile))
        {
            file.Tag.AlbumArtists = ["The Band"];
            file.Tag.Album = "Live/Session";
            file.Tag.Lyrics = "Local test verse";
            file.Save();
        }
        var localStore = new Store(Path.Combine(dir.FullName,"device"), useCatalog:false);
        var guestFile = Path.Combine(dir.FullName,"Other track.wav");
        File.Copy(sourceFile,guestFile);
        using (var file = TagLib.File.Create(guestFile))
        {
            file.Tag.AlbumArtists=["Another band"];
            file.Tag.Performers=["Guest"];
            file.Save();
        }
        localStore.AddLocalFiles([sourceFile,guestFile,sourceFile]);
        var deviceTracks=localStore.LocalTracks();
        var guest=deviceTracks.Single(t=>t.FilePath==guestFile);
        var firstLocal=deviceTracks.Single(t=>t.FilePath==sourceFile);
        Check(deviceTracks.Length==2 && deviceTracks.All(Store.IsLocal) && firstLocal.Duration>0 &&
            MusicCredit.For(guest,"album")!.Ordered(deviceTracks).Single().Id==guest.Id &&
            MusicCredit.For(guest,"performer") is {Kind:"Performer",Name:"Guest"},
            "index local audio once and distinguish performers and identically titled albums");
        var localArtist=MusicCredit.For(firstLocal,"artist")!;
        Check(localStore.LocalArtistReleases(localArtist,default).Popular.Length==0,"an unplayed local artist has no invented popularity");
        localStore.RecordLocalPlay(firstLocal.Id);
        Check(localStore.LocalPlays(firstLocal.Id)==1 && localStore.LocalPlays(guest.Id)==0 &&
            await localStore.LyricsAsync(scope,firstLocal.Id,null,null,default)=="Local test verse",
            "read local play counts and embedded lyrics without a server");
        var overview=localStore.LocalArtistReleases(localArtist,default);
        Check(overview.Popular.SequenceEqual([firstLocal.Id]) && overview.Releases.Single().Id==firstLocal.AlbumId,
            "local artist overview uses device plays and release identity");
        var localList=localStore.CreateLocalPlaylist("Road trip");
        localStore.UpdateLocalPlaylist(localList,[guest.Id,firstLocal.Id,guest.Id]);
        localStore=new Store(Path.Combine(dir.FullName,"device"),useCatalog:false);
        Check(localStore.LocalPlaylists().Single().Name=="Road trip" &&
            localStore.LocalTracks(localList).Select(t=>t.Id).SequenceEqual([guest.Id,firstLocal.Id]),
            "reopen a device playlist in insertion order without Plex");
        Reject(()=>localStore.UpdateLocalPlaylist(localList,["plex-id"]),"keep Plex entries out of local playlists");
        localStore.UpdateLocalPlaylist(localList,[firstLocal.Id],remove:true);
        localStore.RemoveLocalMusic([guest.Id]);
        Check(localStore.LocalTracks(localList).Length==0 && localStore.LocalTrack(firstLocal.Id).FilePath==sourceFile &&
            File.Exists(guestFile),"remove local references while preserving audio files");
        localStore.UpdateLocalPlaylist(localList,[firstLocal.Id]);
        localStore.DeleteLocalPlaylist(localList);
        Check(localStore.LocalPlaylists().Length==0 && localStore.LocalTracks(localList).Length==0 &&
            localStore.LocalTracks().Length==1,"deleting a local playlist keeps its tracks in the Local library");
        var plexTrack=await api.Fresh("1");
        var plexArtist=await library.ArtistReleases(MusicCredit.For(plexTrack,"artist")!,default);
        Check(plexArtist.Popular.First()=="1" && plexArtist.Popular.Length==5 &&
            plexArtist.Releases.Select(r=>r.Kind).SequenceEqual(["Album","EP"]) && plexArtist.Releases[0].Cover!="",
            "popular tracks use Plex listener counts and discography uses album metadata");
        foreach(var field in new[]{"artist","album","performer"})
        {
            var credit=MusicCredit.For(plexTrack,field)!;
            var members=await library.CreditTracks(credit);
            Check(members.Any(t=>t.Id==plexTrack.Id) && members.All(credit.Matches),
                "open the matching Plex "+field+" page");
        }
        var imported = await MusicImport.Run(api, scope, "/demo", importFolder,
            [sourceFile, sourceFile, Path.Combine(dir.FullName, "missing.mp3")], (_, _) => {}, default);
        var destination = Path.Combine(importFolder, "The Band", "Live_Session", "New track.wav");
        Check(imported.Copied == 1 && imported.Existing == 1 && imported.Errors.Count == 1 &&
            imported.Scan == "Plex scan requested." && (await api.Call("/fixture/scan")).Str("path") == "/demo/The Band/Live_Session" &&
            File.ReadAllBytes(sourceFile).SequenceEqual(File.ReadAllBytes(destination)),
            "import tagged audio unchanged, skip occupied names, report file errors, and request the Plex scan");
        File.WriteAllText(destination, "existing library file");
        var conflict = await MusicImport.Run(api, scope, "/incorrect-root", importFolder, [sourceFile], (_, _) => {}, default);
        Check(conflict.Existing == 1 && conflict.Scan.Contains("could not be confirmed") &&
            File.ReadAllText(destination) == "existing library file", "report scan failure without replacing conflicting music");
        File.Delete(destination);
        using (var canceled = new CancellationTokenSource())
        {
            var stopped = await MusicImport.Run(api, scope, "/demo", importFolder, [sourceFile],
                (_, _) => canceled.Cancel(), canceled.Token);
            Check(stopped.Copied == 0 && !Directory.EnumerateFiles(importFolder, "*", SearchOption.AllDirectories).Any(),
                "cancel an import without leaving a partial track");
        }
        var cover = await library.ReadAlbumCover("a", CancellationToken.None);
        Check(cover.Title == "Room Tapes" && cover.Thumb == "/library/metadata/a/thumb/1", "use the album's own artwork");
        Check((await library.ReadAlbumCover("b", CancellationToken.None)).Thumb == "", "handle albums without artwork");
        var firstSongs=await library.Songs(0,"title",false,"");
        Check(firstSongs.Tracks.Count==Math.Min(SongPage.Size,firstSongs.Total!.Value),"browsing fetches a bounded first range");
        var albumSongs = await library.ReadAlbumSongs("a", CancellationToken.None);
        int fixtureCount = firstSongs.Total!.Value;
        Check(albumSongs.Length == fixtureCount - fixtureCount / 4 &&
            albumSongs.SequenceEqual(albumSongs.OrderBy(t => t.Disc).ThenBy(t => t.Number)) &&
            albumSongs.All(t => int.Parse(t.Id) % 4 != 0 && t.Length.Length > 0),
            "read the complete playing album in disc and track order");
        var titleLetters=await library.SongLetters("Title",false,"","",default);
        var lastTitle=titleLetters.MaxBy(kv=>kv.Value);
        var jumpPage=await library.Songs(lastTitle.Value,"Title",false,"");
        Check(jumpPage.Tracks[0].Title.StartsWith(lastTitle.Key,StringComparison.OrdinalIgnoreCase) &&
            (fixtureCount<=SongPage.Size || lastTitle.Value>=SongPage.Size),"jump straight to a title letter across page boundaries");
        var filteredLetters=await library.SongLetters("Title",true,"Night Ferry","title",default);
        Check(filteredLetters.Count==1 && filteredLetters["N"]==0,"letter offsets follow the filtered descending result");
        int completedArtistScans=0;
        library.ArtistIndexProgress+=(done,total)=>{if(done==total)completedArtistScans++;};
        foreach(var column in new[]{"artist","artistDisplay"})
        foreach(var descending in new[]{false,true})
        {
            List<Track> all=[];
            while(all.Count<fixtureCount)
            {
                var artistPage=await library.Songs(all.Count,column,descending,"");
                all.AddRange(artistPage.Tracks);
                if(!artistPage.More)break;
            }
            string ArtistKey(Track track)=>column=="artist"?track.AlbumArtistSortKey:track.TrackArtistSortKey;
            var names=all.Select(t=>column=="artist"?t.AlbumArtistDisplay:t.ArtistDisplay)
                .Select(name=>name.StartsWith("The ",StringComparison.OrdinalIgnoreCase)?name[4..]:name);
            var comparer=StringComparer.CurrentCultureIgnoreCase;
            Check(all.Count==fixtureCount && all.Select(t=>t.Id).Distinct().Count()==fixtureCount &&
                names.SequenceEqual(descending?names.OrderDescending(comparer):names.Order(comparer)),
                $"page by displayed {column}, descending={descending}");
            var offsets=await library.SongLetters(column,descending,"","",default);
            Check(offsets.Count>0 && offsets.All(kv=>all.FindIndex(t=>ArtistKey(t).StartsWith(kv.Key,StringComparison.OrdinalIgnoreCase))==kv.Value),
                $"first matching letter in {column}, descending={descending}");
            var artists=descending?all.OrderByDescending(ArtistKey,comparer):all.OrderBy(ArtistKey,comparer);
            var expected=artists.ThenBy(t=>t.Album,comparer).ThenBy(t=>t.Disc).ThenBy(t=>t.Number)
                .ThenBy(t=>t.Title,comparer).ThenBy(t=>t.Id,StringComparer.Ordinal);
            Check(all.SequenceEqual(expected),$"group {column} by album and play order across pages, descending={descending}");
        }
        await library.Songs(0,"artist",false,"");
        Check(completedArtistScans==1,"artist columns, direction changes, and revisiting page one share one scan");
        library.InvalidateArtistIndex();
        await library.Songs(0,"artist",false,"");
        Check(completedArtistScans==2,"sync rebuilds the artist index");
        var firstLaunch = new Library(api,scope);
        Check(!await firstLaunch.PrepareBrowse(store) && store.HasBrowseCache(scope), "first setup persists a complete browse index");
        var returning = new Library(api,scope);
        int returningScans = 0;
        returning.ArtistIndexProgress += (_,_) => returningScans++;
        Check(await returning.PrepareBrowse(store), "returning launch restores the saved artist index");
        var cachedPage = await returning.Songs(0,"artist",false,"");
        Check(returningScans == 0 && cachedPage.Total == fixtureCount, "returning artist browsing requires no full-library scan");
        Check(!await returning.CheckBrowseChanges(), "unchanged metadata comparison retains the saved index");
        var beforeChange = await api.Fresh("2");
        try
        {
            await api.Call("/library/sections/1/all?type=10&id=2&title.value=Startup%20diff%20test",HttpMethod.Put);
            Check(await returning.CheckBrowseChanges(), "background comparison detects metadata changes");
            Check(!await returning.CheckBrowseChanges(), "applied differences are not reported again");
        }
        finally { await api.Call("/library/sections/1/all?type=10&id=2&title.value="+Plex.E(beforeChange.Title),HttpMethod.Put); }
        var otherScope = scope with { Account = "another-profile" };
        Check(!store.HasBrowseCache(otherScope), "startup indexes are isolated by account, server, and library");
        store.SaveBrowseCache(scope,"invalid snapshot");
        Check(!await new Library(api,scope).PrepareBrowse(store), "a corrupt startup index is rebuilt instead of crashing");
        var lastOffset=Math.Max(0,firstSongs.Total.Value-3);
        var lastSongs=await library.Songs(lastOffset,"title",false,"");
        Check(lastSongs.Tracks.Count==3 && !lastSongs.More,"scroll directly to the final three songs");
        var searched=await library.Songs(0,"title",true,"Night Ferry");
        Check(searched.Tracks.Count>0 && searched.Tracks.All(t=>t.Title.Contains("Night Ferry")),"search applies across the server library");
        var reversed=await library.Songs(0,"title",true," FERRY   night ");
        Check(reversed.Total==searched.Total && reversed.Tracks.Select(t=>t.Id).SequenceEqual(searched.Tracks.Select(t=>t.Id)),
            "library search matches all words in either order and preserves the selected sort");
        var across=await library.Songs(0,"title",false,"tapes night");
        Check(across.Tracks.Count>0 && across.Tracks.All(t=>t.Title.Contains("Night") && t.Album.Contains("Tapes")),
            "search words can match separate title and album fields");
        store.GeneratedTrackCount=25;
        var shuffledLibrary=await library.ShuffleCollection(store,"library","");
        Check(shuffledLibrary.Count==Math.Min(25,fixtureCount),"respect selected size for generated library shuffles");
        var shuffledPlaylist=await library.ShuffleCollection(store,"playlist","fixture-ranges");
        Check(shuffledPlaylist.Count==136 && shuffledPlaylist.Select(t=>t.PlaylistItem).Distinct().Count()==136,
            "shuffle all playable playlist entries across pages, including repeated recordings");
        var shuffledArtist=await library.ShuffleCollection(store,"artist","g");
        Check(shuffledArtist.Count>0 && shuffledArtist.All(t=>t.ArtistId=="g"),"shuffle the selected album artist");
        store.GeneratedTrackCount=50;
        string[] pair=["1","2"];
        var firstOrder=library.ShuffleOrder(store,"pair",pair);
        var nextOrder=library.ShuffleOrder(new Store(dir.FullName,useCatalog:false),"pair",pair);
        Check(nextOrder.SequenceEqual(firstOrder.Reverse()),"a two-track shuffle remembers its opener across sessions");
        var shuffledRadio=await library.ShuffleRadio(store,await library.RadioStations());
        Check(shuffledRadio.Queue.Items("Metadata").Count()==store.GeneratedTrackCount,"shuffle radio fills the requested queue before shuffling");
        var browser=new PlaylistBrowser(library,"fixture-ranges");
        var window=await browser.Read(128);
        Check(window.Total==137 && window.Tracks.Count==9 && window.Tracks[0].PlaylistItem=="129","jump directly to a distant playlist entry");
        var unfiltered=await browser.Read(0);
        Check(unfiltered.Tracks.Count==128 && unfiltered.Tracks[60].Id=="" && unfiltered.Tracks[61].PlaylistItem=="62","unavailable entries retain their playlist positions");
        var matching=await browser.Read(0,"ferry night");
        Check(matching.Tracks.Count>0 && matching.Tracks.All(t=>t.Title.Contains("Night Ferry")) && !matching.More,"search scans the playlist for reordered words");
        var sortedPlaylist=await browser.Read(0,sort:"artistDisplay",descending:true);
        var playlistOrder=sortedPlaylist.Tracks.OrderByDescending(t=>t.TrackArtistSortKey,StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(t=>t.Album,StringComparer.CurrentCultureIgnoreCase).ThenBy(t=>t.Disc).ThenBy(t=>t.Number);
        Check(sortedPlaylist.Tracks.SequenceEqual(playlistOrder),"group playlist tracks by album under each performer");
        var playlistLetters=await browser.Letters("ferry night","Title",true,default);
        Check(playlistLetters.Count==1 && playlistLetters["N"]==0,"playlist letter index follows the active sort and filter");
        int first = 0;
        await library.Sync(
            store,
            () =>
            {
                first = store.Search(scope).Count;
                return Task.CompletedTask;
            },
            default
        );
        Check(first > 0, "first page callback during sync");
        Check(!await library.Sync(store, () => Task.CompletedTask, default), "unchanged scan skips catalog writes");
        var t = await api.Fresh("1");
        var part = t.Parts.Single();
        var stream = new RangeStream(api, part.Key, part.Size);
        byte[] bytes = new byte[4];
        await stream.ReadExactlyAsync(bytes);
        Check(bytes.SequenceEqual("RIFF"u8.ToArray()), "authenticated first range");
        stream.Seek(44 + 42 * 16000, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(bytes);
        Check(BitConverter.ToInt16(bytes, 2) > 1500, "seek directly to marker tone");
        await api.SetFields(scope.Library, t, new() { ["title"] = "Edited fixture" });
        Check(
            (await api.Fresh("1")).Title == "Edited fixture",
            "write title and reread through Plex adapter"
        );
        var artistEditor = await TrackMetadata.Open(api, scope, ["7"]);
        var inherited = artistEditor.Tracks.Single();
        Check(inherited.Performer == "" && inherited.Artist.Length > 0 &&
            artistEditor.Fields.Single(f => f.Key == "originalTitle").Value == inherited.Artist,
            "Edit shows the inherited track artist");
        var credits = await TrackMetadata.Open(api, scope, ["2","3"]);
        Check(credits.Fields.Single(f => f.Key == TrackMetadata.ArtistField) is { Label: "Artist", Value: "The Session Band" } &&
            credits.Fields.Single(f => f.Key == "originalTitle").Value == null,
            "Edit distinguishes the shared library artist from mixed performer credits");
        var tags = TrackMetadata.ArtistTags(new() { [TrackMetadata.ArtistField] = " New artist ", ["title"] = "New title" });
        Check(tags is { Count: 1 } && tags["ALBUMARTIST"] == "New artist",
            "changing Artist alone leaves the file's performer tag alone");
        await artistEditor.Save(store,new(){ ["originalTitle"] = "Guest singer" });
        var changedCredit = await api.Fresh(inherited.Id);
        var creditStep = store.LastChanges(scope).Single();
        Check(changedCredit.Performer == "Guest singer" && changedCredit.FilePath == inherited.FilePath &&
            creditStep.Change.Type == "Metadata", "Plex-only track artist needs no share and has one metadata undo step");
        await TrackMetadata.Restore(api,scope,creditStep.Change);
        Check((await api.Fresh(inherited.Id)).Performer == "", "undo restores the inherited Plex credit without file access");
        if (!OperatingSystem.IsWindows())
        {
            var share = dir.CreateSubdirectory("mapped").FullName;
            if (OperatingSystem.IsMacOS() && share.StartsWith("/var/")) share = "/private" + share;
            var map = new Mapping("/demo",share);
            store.Set(scope.Key,"mount",JsonSerializer.Serialize(map));
            var source = Path.Combine(share,Path.GetFileName(inherited.FilePath));
            await using (var streamCopy = File.Create(source)) await api.CopyOriginal(inherited.Parts[0].Key,streamCopy,default);
            var target = Path.Combine(share,"Guest singer",Path.GetFileName(source));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target,"occupied");
            await artistEditor.Save(store,new(){ ["originalTitle"] = "Guest singer" });
            Check(File.Exists(source) && File.ReadAllText(target) == "occupied", "a saved share never makes a Plex credit edit move a file");
            await TrackMetadata.Restore(api,scope,store.LastChanges(scope).Single().Change);
            try
            {
                ArtistRelocation.Plan(store,scope,[inherited],"Guest singer");
                throw new Exception("Expected a physical destination conflict.");
            }
            catch (IOException ex) when (ex.Message.Contains("occupied")) { }
            File.Delete(target);
            var hash = Replacement.Digest(source);
            var relocation = ArtistRelocation.Plan(store,scope,[inherited],"Guest singer")[inherited.Id];
            relocation.Commit(store,scope,Guid.NewGuid().ToString());
            Check(!File.Exists(source) && Replacement.Digest(target) == hash, "explicit file move still works with a legacy saved mount");
        }
        var metadata=await TrackMetadata.Open(api,scope,["2","3"]);
        Check(metadata.Count==2 && metadata.Fields.Single(f=>f.Key=="title").Value==null,"batch editor shows mixed titles");
        await metadata.Save(store,new(){["genre"]="Jazz\nPost-rock\nVocal, jazz",["parentIndex"]="5"});
        foreach(var step in store.LastChanges(scope,false))
        {
            var fresh=await api.Fresh(step.Change.Track.Id);
            Check(fresh.Title==step.Change.Track.Title && fresh.Disc==5 && fresh.Genre.Contains("Jazz") && fresh.Genre.Contains("Vocal, jazz"),"batch writes selected metadata fields only");
            await TrackMetadata.Restore(api,scope,step.Change);
            store.CompleteChange(scope,step,false);
            Check((await api.Fresh(fresh.Id)).Genre==step.Change.Track.Genre,"metadata undo restores the previous tag set");
        }
        var sonic=await library.StartRadio(new("sonic","","Similar radio"),["1"],store);
        var neighbors=sonic.Items("Metadata").Select(Track.Read).ToArray();
        Check(neighbors.Select(t=>t.Id).SequenceEqual(Enumerable.Range(1,Math.Min(50,fixtureCount)).Select(i=>i.ToString())),
            "sonic radio fills the default queue in proximity order without repeated tracks");
        var shortRadio=await library.StartRadio(new("sonic","","Similar radio"),["1"],null,25);
        Check(shortRadio.Items("Metadata").Count()==Math.Min(25,fixtureCount),"honor explicit radio size without a catalog");
        var station = (await library.Stations(null)).Single();
        var offers = await library.RadioStations();
        var genre = offers.Single(o=>o.Name=="Genre Radio");
        var jazz = (await library.RadioChoices(genre,store)).Single();
        Check((await library.StartRadio(genre,[jazz.Id],store)).Items("Metadata").Count()==Math.Min(12,fixtureCount),
            "a finite genre station stops when Plex runs out of matches");
        var builder = offers.Single(o=>o.Name=="Album Mix Builder");
        var albums = await library.RadioChoices(builder,store);
        var mixed = (await library.StartRadio(builder,albums.Select(a=>a.Id).ToList(),store)).Items("Metadata").Select(Track.Read).ToArray();
        Check(mixed.Length>1 && mixed.Take(albums.Count).Select(t=>t.AlbumId).Distinct().Count()==albums.Count,
            "Plex mix queue preserves interleaved seed recordings");
        var queue = await library.StationQueue(station.Str("key"));
        var firstBatch = queue.Items("Metadata").Select(Track.Read).ToArray();
        foreach (var size in new[] {25,50,75,100})
        {
            store.GeneratedTrackCount=size;
            var generated=await library.StartRadio(offers.First(s=>s.Kind=="station"),[],store);
            Check(generated.Items("Metadata").Select(t=>t.Str("playQueueItemID"))
                .SequenceEqual(Enumerable.Range(1,size).Select(n=>n.ToString())),
                $"radio starts with {size} queue entries across overlapping Plex windows");
        }
        store.GeneratedTrackCount=50;
        var more = await library.ContinueQueue(queue.Str("playQueueID"), firstBatch[^1].QueueItem);
        Check(
            firstBatch.Select(x => x.Id).Distinct().Count() < firstBatch.Length
                && more.Items("Metadata").Last().Str("playQueueItemID") != firstBatch[^1].QueueItem,
            "station continuation and repeated recording identity"
        );
        var ranged=await library.PlaylistTracks("fixture-ranges",0);
        Check(ranged.More && ranged.End==50 && ranged.Total==137 && ranged.Tracks[33].Parts.Length==1,
            "playlist respects server range headers and ignores malformed optional media");
        var middle=await library.PlaylistTracks("fixture-ranges",ranged.End);
        var last=await library.PlaylistTracks("fixture-ranges",middle.End);
        Check(middle.More && middle.Skipped==1 && !last.More && last.End==137 &&
            ranged.Tracks.Concat(middle.Tracks).Concat(last.Tracks).Select(t=>t.PlaylistItem)
                .SequenceEqual(Enumerable.Range(1,137).Where(i=>i!=61).Select(i=>i.ToString())),
            "playlist offsets include unavailable entries and preserve duplicate recordings in server order");
        var empty = (await library.CreatePlaylist("Empty")).Items("Metadata").Single().Str("ratingKey");
        Check(!(await library.PlaylistTracks(empty,0)).Tracks.Any(), "create an empty playlist");
        await library.DeletePlaylist(empty);
        Check(!(await library.Playlists()).Any(p => p.Str("ratingKey") == empty), "remove whole playlist");
        var pl = (await library.AddToPlaylist(null, "Fixture playlist", t))
            .Items("Metadata")
            .Single()
            .Str("ratingKey");
        await library.AddToPlaylist(pl, "", t);
        var offline=new OfflineLibrary(store,scope);
        await offline.Download(api,[],pl,"Fixture playlist",_=>{},default);
        var local=offline.Get(t.Id)!;
        Check(File.Exists(local.File) && offline.Tracks(pl).Select(x=>x.Id).SequenceEqual(new[]{t.Id,t.Id}),
            "download one original and keep repeated playlist entries in order");
        Check(offline.AvailableIds().SetEquals([t.Id]) && new OfflineLibrary(store,scope with {Account="other"}).AvailableIds().Count==0,
            "download marker belongs to the current library and profile");
        await offline.Download(api,[t.Id],"","",_=>{},default);
        offline.RemovePlaylist(pl);
        Check(offline.Playlists().Length==0 && offline.Get(t.Id)?.File==local.File &&
            !new OfflineLibrary(store,scope with {Account="other"}).HasTracks,
            "remove downloaded playlist while retaining a separately saved track in the current profile");
        offline.Remove([t.Id]);
        Check(!File.Exists(local.File) && !offline.HasTracks && offline.AvailableIds().Count==0,"remove downloaded file from device");
        using(var canceled=new CancellationTokenSource())
        {
            try { await offline.Download(api,[t.Id],"","",_=>canceled.Cancel(),canceled.Token); }
            catch(OperationCanceledException) { }
            Check(!offline.HasTracks && !File.Exists(local.File),"canceled download does not publish an incomplete track");
        }

        var items = (await library.PlaylistTracks(pl,0)).Tracks;
        await library.Move(pl, items[1].PlaylistItem, "0");
        Check(
            (await library.PlaylistTracks(pl,0)).Tracks.First().PlaylistItem
                == items[1].PlaylistItem,
            "move duplicate by playlist entry"
        );
        await library.Remove(pl, items[0].PlaylistItem);
        Check(
            (await library.PlaylistTracks(pl,0)).Tracks.Count == 1
                && (await api.Fresh("1")).Parts.Length == 1,
            "playlist removal retains source"
        );
        Check(await library.Sync(store, () => Task.CompletedTask, default)
            && store.Search(scope, "Edited fixture").Any(row => row.Id == t.Id), "incremental track edit");
        var deletion = new Deletion(api, new Scope("demo", "mixamp-demo", "1"), true);
        long submitted = (await api.Call("/fixture/deletes")).Num("count");
        var review = await deletion.Review("4");
        Check(
            review.Track.Parts.Single().File == "/demo/track-4.wav",
            "review exact disposable source"
        );
        var sharedUser = new Deletion(api, new Scope("shared", "mixamp-demo", "1"), false);
        try
        {
            await sharedUser.Commit(review);
            throw new Exception("A shared user accepted the owner's deletion review.");
        }
        catch (IOException ex) when (ex.Message.Contains("server owner")) { }
        Check((await api.Call("/fixture/deletes")).Num("count") == submitted,
            "shared user cannot submit a server deletion");
        const string deletedTitle="After the Rain";
        var artistOrder=await library.Songs(0,"artist",false,"");
        var filteredOrder=await library.Songs(0,"artistDisplay",true,deletedTitle);
        Check(filteredOrder.Tracks.Any(t=>t.Id=="4"),"deleted track starts in the cached search");
        int deletionIndexReads=0;
        library.ArtistIndexProgress+=(_,_)=>deletionIndexReads++;
        Check(await deletion.Commit(review), "delete once and reconcile through metadata reread");
        await library.RemoveDeletedTracks(new HashSet<string>{"4"});
        var filteredAfter=await library.Songs(0,"artistDisplay",true,deletedTitle);
        var allAfter=await library.Songs(0,"artist",false,"");
        Check(deletionIndexReads==0 && allAfter.Total==artistOrder.Total-1 && filteredAfter.Total==filteredOrder.Total-1 &&
            filteredAfter.Tracks.Select(t=>t.Id).SequenceEqual(filteredOrder.Tracks.Where(t=>t.Id!="4").Select(t=>t.Id)) &&
            !allAfter.Tracks.Any(t=>t.Id=="4"),"retire only the deleted ID in both artist indexes without reading either index again");
        var delayedListing=new Library(api,scope);
        var firstThree=new List<Track>();
        for(int i=0;i<3;i++)
            firstThree.AddRange((await delayedListing.Songs(i*SongPage.Size,"title",false,"")).Tracks);
        var retired=firstThree.Where((_,i)=>i==0 || i==SongPage.Size || i==SongPage.Size+1).Select(t=>t.Id).ToHashSet();
        await delayedListing.RemoveDeletedTracks(retired);
        var visibleFirst=await delayedListing.Songs(0,"title",false,"");
        var visibleNext=await delayedListing.Songs(SongPage.Size,"title",false,"");
        Check(visibleFirst.Tracks.Concat(visibleNext.Tracks).Select(t=>t.Id).SequenceEqual(
            firstThree.Where(t=>!retired.Contains(t.Id)).Take(2*SongPage.Size).Select(t=>t.Id)),
            "stale Plex pages cannot restore a deleted track or skip its neighbor");
        store.SaveLaunchSongs(scope,"title",false,visibleFirst);
        store.ClearLaunchSongs(scope with {Library="other"});
        Check(store.ReadLaunchSongs(scope,"title",false)!=null,"deletion leaves another library’s launch snapshot alone");
        store.ClearLaunchSongs(scope);
        Check(store.ReadLaunchSongs(scope,"title",false)==null,"a stale launch page cannot restore a deleted row");
        Check(
            (await api.Call("/fixture/deletes")).Num("count") == submitted + 1,
            "exactly one deletion request after lost acknowledgement"
        );
        Check(await library.Sync(store, () => Task.CompletedTask, default)
            && !store.Revisions(scope).ContainsKey("4"), "incremental removal after complete scan");
        try
        {
            await api.Range("/parts/4", 0, 1, null, default);
            throw new Exception("Deleted part was readable.");
        }
        catch (IOException)
        {
            Check(true, "removed mock media part unavailable");
        }
    }
    string original = Path.Combine(dir.FullName, "original.flac"),
        temporary = Path.Combine(dir.FullName, "staged.flac");
    File.WriteAllText(original, "original disposable payload");
    File.WriteAllText(temporary, "verified edited copy");
    string digest = Replacement.Digest(original);
    var journal = new Replacement(store, scope, "fixture");
    Reject(() => journal.Commit(original,digest,temporary,"change",approvedResult:digest),
        "staged bytes must match the approved test edit before replacing a file");
    Check(Replacement.Digest(original)==digest && !File.Exists(temporary+".bak") && store.Get(scope.Key,"write/fixture")==null,
        "an unexpected edit leaves the source and journal untouched");
    Reject(
        () =>
            journal.Commit(original, digest, temporary, "change", (a, b, c) =>
                throw new IOException("fixture disconnect")
            ),
        "disconnect before replace"
    );
    Check(
        journal.Reconcile(original, "change") == null && Replacement.Digest(original) == digest,
        "unapplied change retains original"
    );
    Reject(() => journal.Commit(original, digest, temporary, "change", (a, b, c) =>
            {
                File.Replace(a, b, c);
                throw new IOException("fixture acknowledgement lost");
            }), "disconnect after replace");
    Check(
        new Replacement(new Store(dir.FullName), scope, "fixture").Reconcile(original, "change")
            != null
            && Replacement.Digest(temporary + ".bak") == digest,
        "reopened journal verifies completed half and original backup"
    );
    File.WriteAllText(temporary+".bak","damaged backup");
    Reject(()=>journal.Reconcile(original,"change"),"lost replacement reply cannot hide a damaged backup");
    File.WriteAllText(original, "external edit");
    Reject(
        () => journal.Reconcile(original, "change"),
        "external edit after disconnect needs review"
    );
    {
        var from=Path.Combine(dir.FullName,"move-source.flac");
        var to=Path.Combine(dir.FullName,"move-destination.flac");
        File.WriteAllText(from,"edited");
        string expected=Replacement.Digest(from);
        Reject(()=>Replacement.MoveVerified(from,to,expected,(_,_)=>throw new IOException("offline")),
            "disconnect before move is not success");
        Check(Replacement.Digest(from)==expected && Replacement.Missing(to),"unapplied move retains original bytes");
        void Uncertain(Action<string,string> move,string label)
        {
            try { Replacement.MoveVerified(from,to,expected,move); }
            catch (UnverifiedMoveException ex) when (ex.Message.Contains(from) && ex.Message.Contains(to))
            {
                Check(true,label);
                return;
            }
            throw new Exception(label);
        }
        Uncertain(File.Copy,"a matching copy with the old path still present needs review");
        Check(File.Exists(from) && File.Exists(to),"ambiguous duplicates are left untouched");
        File.Delete(to);
        Uncertain((a,b)=>{ File.Move(a,b); File.WriteAllText(b,"broken"); },
            "same-size corruption at the final path is caught after a successful rename");
        File.Delete(to);
        File.WriteAllText(from,"edited");
        int attempts=0;
        Replacement.MoveVerified(from,to,expected,(a,b)=>{
            attempts++; File.Move(a,b); throw new IOException("lost acknowledgement");
        });
        Check(attempts==1 && Replacement.Missing(from) && Replacement.Digest(to)==expected,
            "lost move acknowledgement verified without repeating the rename");
    }
    if (args.Contains("--smb-fixture"))
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        string share = args[Array.IndexOf(args, "--smb-fixture") + 1];
        if (
            !System.Text.RegularExpressions.Regex.IsMatch(
                share,
                @"^\\\\localhost\\MixampFixture-[a-f0-9]{32}$"
            )
        )
            throw new ArgumentException("Expected the isolated loopback fixture share.");
        using var fixture = new Plex(
            new Uri("http://127.0.0.1:32493"),
            "disposable-smb",
            "fixture-only"
        );
        var target = new Scope("test", "mixamp-demo", "1");
        Check(
            (await fixture.Call("/identity")).Str("machineIdentifier") == target.Server,
            "isolated SMB fixture server"
        );
        var item = await fixture.Fresh("1");
        store.Set(
            target.Key,
            "mappings",
            JsonSerializer.Serialize(new[] { new Mapping("/demo", share) })
        );
        var source = MappedFiles.Resolve(item.Parts.Single().File, [new Mapping("/demo", share)]);
        string beforeHash = Replacement.Digest(source);
        var writer = new Mixamp.FileWriter(store, target, fixture);
        string result = await writer.Write(item, new() { ["ALBUMARTIST"] = "Various Artists" });
        using (var media = TagLib.File.Create(source))
            Check(
                media.Tag.AlbumArtists.SequenceEqual(["Various Artists"])
                    && media.Tag.Performers.SequenceEqual(["Mira", "池田"]),
                "reopen UNC file and verify performers and album artist"
            );
        Check(
            Directory
                .EnumerateFiles(Path.GetDirectoryName(source)!, ".mixamp-*.bak")
                .Any(f => Replacement.Digest(f) == beforeHash),
            "SMB replacement retains verified backup"
        );
        Reject(
            () => MappedFiles.Resolve("/demo/../outside.flac", [new Mapping("/demo", share)]),
            "UNC mapping rejects traversal"
        );
    }
    int tag = Array.IndexOf(args, "--tag");
    if (tag >= 0)
    {
        TagEditor.EditCopy(args[tag + 1], new() { ["ALBUMARTIST"] = "Various Artists" });
        Check(true, "verified tag update " + Path.GetExtension(args[tag + 1]));
    }
    int bench = Array.IndexOf(args, "--benchmark");
    if (bench >= 0)
    {
        var benchScope = scope with { Server = "bench" };
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < 100000; i += 256)
            store.Page(
                benchScope,
                Enumerable.Range(i, Math.Min(256, 100000 - i)).Select(Make).ToArray(),
                "bench"
            );
        Check(store.Complete(benchScope, "bench", 100000), "100k distinct catalog rows");
        double initial = watch.Elapsed.TotalMilliseconds;
        var raw = new List<object>();
        var durations = new List<double>();
        for (int i = 0; i < 120; i++)
        {
            string term = (i % 5) switch
            {
                0 => $"Session {i * 811:000000}",
                1 => $"Album {i % 1000}",
                2 => "池田",
                3 => "Various Artists",
                _ => "missing" + i,
            };
            watch.Restart();
            var rows = store.Search(benchScope, term);
            double ms = watch.Elapsed.TotalMilliseconds;
            durations.Add(ms);
            raw.Add(
                new
                {
                    term,
                    ms,
                    rows = rows.Count,
                }
            );
        }
        var report = new
        {
            workload = "Release C# store, generated data, first 160 rows, no network or WPF",
            os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            runtime = Environment.Version.ToString(),
            processors = Environment.ProcessorCount,
            initialMs = initial,
            searchP95Ms = durations.Order().ElementAt(113),
            raw,
        };
        File.WriteAllText(
            args[bench + 1],
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true })
        );
    }
    Console.WriteLine($"{checks} checks passed");
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    dir.Delete(true);
}
