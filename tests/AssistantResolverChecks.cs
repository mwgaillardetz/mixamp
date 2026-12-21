using System.Text.Json.Nodes;
using Mixamp.Core;

public static class AssistantResolverChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var song = new CastSong("12", "Song", "Artist", "Album", "flac", Duration: 181, Number: 3);
        var exactClient = new MockClient(
            _ => null,
            _ => Item("Song", "Artist", "Album", [Mapping("plex-main", "/library/metadata/12", "server")]),
            instances: ["plex-main"]);
        var result = await AssistantResolver.Resolve(
            exactClient, new Scope("a", "server", "1"), [song, song], default);
        check(result.SequenceEqual([
            "plex-main://track//library/metadata/12",
            "plex-main://track//library/metadata/12"
        ]), "Exact Plex mapping preserves order and repeated tracks");
        check(exactClient.DirectCalls == 1, "Repeated IDs make one direct request per Plex instance");

        var collision = new MockClient(
            _ => null,
            instance => Item("Song", "Artist", "Album",
                [Mapping(instance, "/library/metadata/12", "server")]),
            instances: ["plex-a", "plex-b"]);
        check(await Rejects(() => AssistantResolver.Resolve(
            collision, new Scope("a", "server", "1"), [song], default)),
            "Colliding Plex instances are rejected as ambiguous");

        var multipleMappings = new MockClient(
            _ => null,
            _ => Item("Song", "Artist", "Album",
                [Mapping("plex-a", "/library/metadata/12", "server"),
                 Mapping("plex-a", "/library/metadata/12", "server")]),
            instances: ["plex-a"]);
        check(await Rejects(() => AssistantResolver.Resolve(
            multipleMappings, new Scope("a", "server", "1"), [song], default)),
            "Multiple matching mappings within one item are ambiguous");

        var wrongServer = new MockClient(
            _ => Search(Item("Song", "Artist", "Album",
                [Mapping("plex-main", "/library/metadata/12", "other-server")])),
            _ => Item("Song", "Artist", "Album",
                [Mapping("plex-main", "/library/metadata/12", "other-server")]),
            instances: ["plex-main"]);
        check(await Rejects(() => AssistantResolver.Resolve(
            wrongServer, new Scope("a", "server", "1"), [song], default)),
            "Known wrong Plex server is rejected");

        var unavailable = new MockClient(
            _ => Search(Item("Song", "Artist", "Album",
                [Mapping("plex-main", "/library/metadata/12", "server", available: false)])),
            _ => Item("Song", "Artist", "Album",
                [Mapping("plex-main", "/library/metadata/12", "server", available: false)]),
            instances: ["plex-main"]);
        check(await Rejects(() => AssistantResolver.Resolve(
            unavailable, new Scope("a", "server", "1"), [song], default)),
            "Unavailable mappings are rejected");

        var fallbackItem = new JsonObject
        {
            ["name"] = "Song",
            ["artists"] = new JsonArray(new JsonObject { ["name"] = "Artist" }),
            ["album"] = new JsonObject { ["name"] = "Album" },
            ["duration"] = 181,
            ["external_ids"] = new JsonArray(
                new JsonArray(JsonValue.Create("musicbrainz_trackid"), JsonValue.Create("unrelated-id"))),
            ["provider_mappings"] = new JsonArray(Mapping("plex-main", "/library/metadata/12"))
        };
        var fallback = new MockClient(
            _ => Search(fallbackItem.DeepClone().AsObject()),
            _ => null,
            instances: ["plex-main"]);
        var guidSong = song with { Guid = "plex://track/another-guid" };
        var fallbackResolved = await AssistantResolver.Resolve(
            fallback, new Scope("a", "server", "1"), [guidSong], default);
        check(fallbackResolved[0] == "plex-main://track//library/metadata/12"
            && fallback.SearchCalls == 1,
            "Scoped metadata fallback handles MA object/array JSON without comparing unrelated external IDs");

        var wrongMetadata = new MockClient(
            _ => Search(Item("Song", "Other artist", "Album",
                [Mapping("plex-main", "/library/metadata/12")])),
            _ => Item("Song", "Other artist", "Album",
                [Mapping("plex-main", "/library/metadata/12")]),
            instances: ["plex-main"]);
        check(await Rejects(() => AssistantResolver.Resolve(
            wrongMetadata, new Scope("a", "server", "1"), [song], default)),
            "Metadata fallback requires corroborating title, artist, album, and duration");

        var nonNumeric = new MockClient(
            _ => null,
            _ => Item("Song", "Artist", "Album",
                [Mapping("plex-main", "/library/metadata/not-a-rating-key", "server")]),
            instances: ["plex-main"]);
        check(await Rejects(() => AssistantResolver.Resolve(
            nonNumeric, new Scope("a", "server", "1"), [song], default)),
            "Only numeric Plex rating keys are accepted");

        var wrongLibraryTrack = Track.Read(new JsonObject
        {
            ["ratingKey"] = "12",
            ["title"] = "Song",
            ["grandparentTitle"] = "Artist",
            ["parentTitle"] = "Album",
            ["duration"] = 181000,
            ["index"] = 3,
            ["librarySectionID"] = "2"
        });
        var wrongLibrarySong = CastSong.From(wrongLibraryTrack);
        var libraryClient = new MockClient(_ => null, _ => null, instances: ["plex-main"]);
        check(await Rejects(() => AssistantResolver.Resolve(
            libraryClient, new Scope("a", "server", "1"), [wrongLibrarySong], default))
            && libraryClient.DirectCalls == 0,
            "Source track library conflicts are rejected before provider lookup");

        var noArtist = Search(Item("Song", "", "Album", [Mapping("plex-main", "/library/metadata/12")]));
        var missingArtistClient = new MockClient(_ => noArtist, _ => null, instances: ["plex-main"]);
        check(await Rejects(() => AssistantResolver.Resolve(
            missingArtistClient, new Scope("a", "server", "1"), [song], default)),
            "Metadata fallback rejects missing artist or album");

        var mismatchedNumber = Search(Item("Song", "Artist", "Album",
            [Mapping("plex-main", "/library/metadata/12")], trackNumber: 4));
        var numberClient = new MockClient(_ => mismatchedNumber, _ => null, instances: ["plex-main"]);
        check(await Rejects(() => AssistantResolver.Resolve(
            numberClient, new Scope("a", "server", "1"), [song], default)),
            "Metadata fallback rejects a conflicting track number");

        var mbidItem = Item("Song", "Artist", "Album",
            [Mapping("plex-main", "/library/metadata/12")]);
        mbidItem["external_ids"] = new JsonArray(
            new JsonArray(JsonValue.Create("musicbrainz_recording_id"), JsonValue.Create("different")));
        var mbidClient = new MockClient(_ => Search(mbidItem), _ => null, instances: ["plex-main"]);
        check(await Rejects(() => AssistantResolver.Resolve(
            mbidClient, new Scope("a", "server", "1"), [song with { Guid = "mbid://expected" }], default)),
            "Available matching MusicBrainz recording IDs must agree");

        var plexGuidClient = new MockClient(_ => Search(mbidItem), _ => null, instances: ["plex-main"]);
        var plexGuid = await AssistantResolver.Resolve(
            plexGuidClient, new Scope("a", "server", "1"), [song with { Guid = "plex://track/12" }], default);
        check(plexGuid[0] == "plex-main://track//library/metadata/12",
            "Plex GUIDs are not compared to unrelated external IDs");

        var unavailableProvider = new MockClient(_ => null, _ => null,
            instances: ["plex-main"], providerAvailable: false);
        check(await Rejects(() => AssistantResolver.Resolve(
            unavailableProvider, new Scope("a", "server", "1"), [song], default)),
            "Provider instances marked unavailable are ignored");

        var unsafeProviderId = new MockClient(_ => null, _ => null, instances: ["plex:inject"]);
        check(await Rejects(() => AssistantResolver.Resolve(
            unsafeProviderId, new Scope("a", "server", "1"), [song], default)),
            "Provider instance IDs cannot inject native URI syntax");
    }

    private static JsonObject Item(
        string title, string artist, string album, JsonArray mappings, int trackNumber = 3) => new()
    {
        ["name"] = title,
        ["artist"] = artist,
        ["album"] = album,
        ["duration"] = 181,
        ["track_number"] = trackNumber,
        ["provider_mappings"] = mappings
    };

    private static JsonObject Mapping(
        string instance, string itemId, string? server = null, bool available = true)
    {
        var mapping = new JsonObject
        {
            ["provider_domain"] = "plex",
            ["provider_instance"] = instance,
            ["item_id"] = itemId,
            ["available"] = available
        };
        if (server is not null)
            mapping["url"] = $"https://plex.test/#!/server/{server}/details?key={itemId}";
        return mapping;
    }

    private static JsonObject Search(JsonObject item) => new()
    {
        ["tracks"] = new JsonArray(item.DeepClone())
    };

    private static async Task<bool> Rejects(Func<Task<string[]>> action)
    {
        try { await action(); }
        catch (IOException) { return true; }
        return false;
    }

    private sealed class MockClient(
        Func<string, JsonNode?> searchResponse,
        Func<string, JsonNode?> directResponse,
        string[]? instances = null,
        bool providerAvailable = true) : IAssistantClient
    {
        public int DirectCalls { get; private set; }
        public int SearchCalls { get; private set; }
        public bool Connected => true;
        public string Status => "connected";
        public event Action<string, string, string?>? Changed { add { } remove { } }

        public Task<JsonNode?> Call(string command, object args, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (command == "providers")
                return Task.FromResult<JsonNode?>(new JsonArray((instances ?? ["plex-main"]).Select(instance =>
                    (JsonNode?)new JsonObject
                    {
                        ["domain"] = "plex",
                        ["instance_id"] = instance,
                        ["available"] = providerAvailable
                    }).ToArray()));
            if (command == "music/get_library_item")
            {
                DirectCalls++;
                var provider = (string?)args.GetType().GetProperty("provider_instance_id_or_domain")?.GetValue(args) ?? "";
                return Task.FromResult(directResponse(provider));
            }
            if (command == "music/search")
            {
                SearchCalls++;
                return Task.FromResult(searchResponse(""));
            }
            throw new InvalidOperationException($"Unexpected command {command}");
        }

        public void Dispose() { }
    }
}
