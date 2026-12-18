using Mixamp.Core;

static class SharedRangeChecks
{
    public static async Task Run(string harnessRoot, Track sample, Action<bool, string> check)
    {
        if (OperatingSystem.IsMacOS() && harnessRoot.StartsWith("/var/")) harnessRoot = "/private" + harnessRoot;
        var root = Directory.CreateDirectory(Path.Combine(harnessRoot, "shared-range-checks")).FullName;
        var music = Directory.CreateDirectory(Path.Combine(root, "music")).FullName;
        var artist = Directory.CreateDirectory(Path.Combine(music, "Artist")).FullName;
        var audio = Path.Combine(artist, "song.flac");
        var bytes = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        File.WriteAllBytes(audio, bytes);
        var song = sample with
        {
            Duration = 260000,
            Parts = [sample.Parts[0] with { File = "/music/Artist/song.flac", Size = bytes.Length }]
        };
        var scope = new Scope("shared-range-account", "shared-range-server", "shared-range-library");
        var first = new Store(Path.Combine(root, "client-one"), useCatalog: false);
        var second = new Store(Path.Combine(root, "client-two"), useCatalog: false);
        var mapping = new Mapping("/music", music);
        mapping.Save(first, scope);
        mapping.Save(second, scope);
        var metadata = Path.Combine(music, ".mixamp");
        var ranges = Path.Combine(metadata, "playback-ranges");
        check(first.ReadCue(scope, song) == new Cue() && second.ReadCue(scope, song) == new Cue()
            && !Directory.Exists(metadata), "empty shared range lookup creates no metadata");

        var initial = new Cue(1000, 200000);
        var edited = new Cue(2000, 210000);
        check(await first.SaveRangeAsync(scope, song, new Cue(), initial, "initial"),
            "async range save reports shared storage");
        check((await second.FindCueAsync(scope, song, downloaded: new Cue())).Cue == initial,
            "second profile reads the newly shared range");
        check(await second.SaveRangeAsync(scope, song, initial, edited, "reverse"),
            "reverse async range edit reports shared storage");
        var historyCount = first.LastChanges(scope).Count;
        await RejectSave(() => first.SaveRangeAsync(scope, song, initial, new Cue(3000, 220000), "stale"));
        check(first.LastChanges(scope).Count == historyCount && second.ReadCue(scope, song) == edited,
            "stale save changes neither history nor the shared range");
        await second.SaveCueAsync(scope, song, initial, edited);
        check(first.ReadCue(scope, song) == initial, "undo-like async save propagates to the other profile");
        await second.SaveCueAsync(scope, song, edited, initial);
        check(first.ReadCue(scope, song) == edited, "shared range edits flow back to the first profile");

        var offline = Path.Combine(root, "music-offline");
        Directory.Move(music, offline);
        try
        {
            await RejectSave(() => first.SaveRangeAsync(scope, song, edited, initial, "offline"));
            check(first.ReadCue(scope, song) == edited && second.ReadCue(scope, song) == edited,
                "both profiles retain cached ranges while the music root is offline");
            check(!Directory.Exists(music) && first.LastChanges(scope).Count == historyCount,
                "missing mapped root save creates no folder, cache update or history");
        }
        finally
        {
            Directory.Move(offline, music);
        }

        foreach (var isolated in new[]
        {
            scope with { Account = "another-account" },
            scope with { Server = "another-server" },
            scope with { Library = "another-library" }
        })
        {
            mapping.Save(second, isolated);
            check(second.ReadCue(isolated, song) == new Cue(),
                "shared ranges isolate " + (isolated.Account != scope.Account ? "accounts" :
                    isolated.Server != scope.Server ? "servers" : "libraries"));
        }
        check(second.ReadCue(scope, song with
            { Parts = [song.Parts[0] with { Size = bytes.Length + 1 }] }) == new Cue(),
            "changed recording identity ignores the shared range");

        foreach (var invalid in new[] { new Cue(-1, 1000), new Cue(1000, 1000), new Cue(null, song.Duration + 1) })
        {
            bool rejected = false;
            try { first.SaveCue(scope, song, invalid); }
            catch (ArgumentException) { rejected = true; }
            check(rejected && first.ReadCue(scope, song) == edited && second.ReadCue(scope, song) == edited,
                "invalid range is rejected without changing the previous shared range");
        }

        // Refresh the stale reader explicitly before publishing a reset.
        check(second.ReadCue(scope, song) == edited, "second profile caches the range before reset");
        await first.SaveCueAsync(scope, song, new Cue(), edited);
        check((await second.FindCueAsync(scope, song, downloaded: edited)).Cue == new Cue(),
            "shared reset overrides the second profile's stale cache and downloaded range");

        var local = new Store(Path.Combine(root, "unmapped-client"), useCatalog: false);
        check(!await local.SaveRangeAsync(scope, song, new Cue(), initial, "local"),
            "unmapped async range save reports local storage");
        check(local.ReadCue(scope, song) == initial && first.ReadCue(scope, song) == new Cue()
            && second.ReadCue(scope, song) == new Cue(), "a profile without a mapping keeps its range local");

        var files = Directory.GetFiles(music, "*", SearchOption.AllDirectories);
        var sidecars = Directory.GetFiles(ranges, "*", SearchOption.AllDirectories);
        check(sidecars.Length == 1 && Path.GetExtension(sidecars[0]) == ".json"
            && Path.GetDirectoryName(sidecars[0]) == ranges
            && files.Length == 2 && files.Contains(audio) && files.Contains(sidecars[0]),
            "only one playback-range JSON exists for the edited track, with no duplicates or temporary debris");
        check(File.ReadAllBytes(audio).SequenceEqual(bytes),
            "sharing, reset and local edits leave the physical audio unchanged");

        const string corrupt = "{invalid shared range";
        File.WriteAllText(sidecars[0], corrupt);
        check((await second.FindCueAsync(scope, song, downloaded: edited)).Cue == new Cue(),
            "corrupt shared JSON uses the local fallback");
        await RejectSave(() => first.SaveRangeAsync(scope, song, new Cue(), initial, "corrupt"));
        check(File.ReadAllText(sidecars[0]) == corrupt && first.LastChanges(scope).Count == historyCount
            && first.ReadCue(scope, song) == new Cue(),
            "failed corrupt JSON save preserves the file, cache and history");

        async Task RejectSave(Func<Task> save)
        {
            try { await save(); }
            catch (IOException) { return; }
            throw new Exception("Expected shared range save to throw IOException.");
        }
    }
}
