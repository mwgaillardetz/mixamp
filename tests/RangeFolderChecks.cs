using Mixamp.Core;

static class RangeFolderChecks
{
    public static async Task Run(string parent, Track sample, Action<bool, string> check)
    {
        if (OperatingSystem.IsMacOS() && parent.StartsWith("/var/")) parent = "/private" + parent;
        var root = Directory.CreateDirectory(Path.Combine(parent, "range-setup")).FullName;
        var music = Directory.CreateDirectory(Path.Combine(root, "Music")).FullName;
        var song = Path.Combine(music, "track.flac");
        File.WriteAllBytes(song, [1, 2, 3]);
        Track Song(string path) => sample with { Parts = [sample.Parts[0] with { File = path, Size = 3 }] };
        Store Client(string name) => new(Path.Combine(root, name), useCatalog:false);
        var scope = new Scope("me", "nas", "music");
        var a = Client("a");
        var b = Client("b");
        var cue = new Cue(1200, 15000);
        var local = Song(song);
        a.ConfigureRangeFolders(scope, [root, music], true);
        b.ConfigureRangeFolders(scope, [music], true);
        check(await a.SaveRangeAsync(scope, local, new(), cue, "local-root") &&
            b.ReadCue(scope, local) == cue && Directory.Exists(Path.Combine(music, ".mixamp"))
            && !Directory.Exists(Path.Combine(root, ".mixamp")),
            "two clients derive the deepest local Plex music root without a mapping");

        var nas = Song("/volume1/Music/track.flac");
        var found = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int searches = 0;
        Task<Mapping?> Locate(string serverRoot, Track track)
        {
            Interlocked.Increment(ref searches);
            found.TrySetResult(serverRoot);
            return Task.FromResult(ShareDiscovery.MountedCandidates(serverRoot, [root])
                .SingleOrDefault(map => ShareDiscovery.Matches(map, [track])));
        }
        a.ConfigureRangeFolders(scope, ["/volume1", "/volume1/Music"], true, Locate);
        a.SaveLaunchSongs(scope, "Title", false, new([nas], 1, false));
        check(await found.Task.WaitAsync(TimeSpan.FromSeconds(3)) == "/volume1/Music",
            "first setup page starts discovery for the matching Plex location");
        b.Set(scope.Key, "import-folder:/volume1/Music", music);
        b.ConfigureRangeFolders(scope, ["/volume1/Music"], true);
        check(await a.SaveRangeAsync(scope, nas, new(), cue, "mounted") && b.ReadCue(scope, nas) == cue
            && searches == 1 && Mapping.Saved(a,scope).Length == 0 && Mapping.Saved(b,scope).Length == 0,
            "mounted share and verified import folder share ranges without granting file-edit access");
        var other = Client("other");
        other.ConfigureRangeFolders(scope, ["/volume1/Music"], false, Locate);
        check(other.ReadCue(scope, nas) == new Cue() && searches == 1,
            "a shared server cannot trigger automatic filesystem discovery");
        other.ConfigureRangeFolders(scope, ["/volume1/Music"], true, Locate);
        check(other.ReadCue(scope with { Account = "another" }, nas) == new Cue()
            && other.ReadCue(scope, Song("/volume1/Music-old/track.flac")) == new Cue() && searches == 1,
            "automatic folder lookup is limited to the selected account and Plex folder");
        var mismatch = Directory.CreateDirectory(Path.Combine(root, "wrong")).FullName;
        File.WriteAllBytes(Path.Combine(mismatch, "track.flac"), [1]);
        other.ConfigureRangeFolders(scope, ["/volume1/Music"], true,
            (path, _) => Task.FromResult<Mapping?>(new(path,mismatch)));
        check(!await other.SaveRangeAsync(scope, nas, new(), cue, "wrong-size")
            && !Directory.Exists(Path.Combine(mismatch, ".mixamp")),
            "a mismatched file size keeps the edit local and creates no metadata on the candidate");
        var manual = Directory.CreateDirectory(Path.Combine(root, "override")).FullName;
        new Mapping("/volume1/Music", manual).Save(a, scope);
        check(await a.SaveRangeAsync(scope, nas, cue, new Cue(), "manual")
            && Directory.Exists(Path.Combine(manual, ".mixamp")) && b.ReadCue(scope,nas) == cue,
            "explicit File access overrides automatic discovery immediately");
    }
}
