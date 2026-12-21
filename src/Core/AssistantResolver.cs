using System.Globalization;
using System.Text.Json.Nodes;

namespace Mixamp.Core;

/// <summary>Resolves Plex tracks to Music Assistant native track URIs.</summary>
public static class AssistantResolver
{
    private const int SearchLimit = 100;
    private const int MaxConcurrency = 4;

    public static async Task<string[]> Resolve(
        IAssistantClient client,
        Scope scope,
        IReadOnlyList<CastSong> songs,
        CancellationToken ct)
    {
        if (songs.Any(song => string.IsNullOrWhiteSpace(song.Title)))
            throw new IOException("Cannot resolve a Plex track without a title.");
        foreach (var song in songs)
        {
            if (!ValidPlexItemId(PlexItemId(song.Id)))
                throw new IOException($"Plex track ID '{song.Id}' is not a numeric rating key.");
            if (song.SourceTrack?.LibraryId is { Length: > 0 } libraryId
                && libraryId != scope.Library)
                throw new IOException(
                    $"Plex track '{song.Title}' belongs to library '{libraryId}', not selected library '{scope.Library}'.");
        }

        var instances = await PlexInstances(client, ct);
        if (instances.Length == 0)
            throw new IOException("Music Assistant has no verified Plex music provider instances.");
        var verifiedInstances = instances.ToHashSet(StringComparer.Ordinal);

        var output = new string[songs.Count];
        var unique = songs.Select((song, index) => (Song: song, Index: index))
            .GroupBy(item => item.Song.Id, StringComparer.Ordinal)
            .Select(group =>
            {
                var first = group.First().Song;
                if (group.Any(item => !Equal(item.Song.Title, first.Title)
                    || !Equal(item.Song.Artist, first.Artist)
                    || !Equal(item.Song.Album, first.Album)))
                    throw new IOException($"Plex rating key '{first.Id}' has conflicting queue metadata.");
                return (Song: first, Indices: group.Select(item => item.Index).ToArray());
            })
            .ToArray();
        var resolved = new string[unique.Length];

        await Parallel.ForEachAsync(
            Enumerable.Range(0, unique.Length),
            new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrency, CancellationToken = ct },
            async (i, token) =>
            {
                var track = unique[i].Song;
                var candidates = new List<Candidate>();
                foreach (var instance in instances)
                {
                    JsonNode? item;
                    try
                    {
                        item = await client.Call("music/get_library_item", new
                        {
                            media_type = "track",
                            item_id = PlexItemId(track.Id),
                            provider_instance_id_or_domain = instance
                        }, token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception error)
                    {
                        throw new IOException(
                            $"Direct Plex lookup failed for '{track.Title}' ({track.Id}) in '{instance}'.", error);
                    }
                    if (item is JsonObject mediaItem)
                        candidates.AddRange(Mappings(mediaItem, track, scope, verifiedInstances, instance));
                }

                resolved[i] = Select(track, scope, candidates);
            });

        var unresolvedByTitle = Enumerable.Range(0, unique.Length)
            .Where(i => resolved[i].Length == 0)
            .GroupBy(i => unique[i].Song.Title.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToArray();

        await Parallel.ForEachAsync(
            unresolvedByTitle,
            new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrency, CancellationToken = ct },
            async (group, token) =>
            {
                JsonNode? result;
                try
                {
                    result = await client.Call("music/search", new
                    {
                        search_query = group.Key,
                        media_types = new[] { "track" },
                        limit = SearchLimit,
                        providers = new[] { "library" }
                    }, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    throw new IOException($"Plex library search failed for '{group.Key}'.", error);
                }

                var items = TrackItems(result).ToArray();
                foreach (var i in group)
                {
                    var track = unique[i].Song;
                    var candidates = items.SelectMany(item =>
                        Mappings(item, track, scope, verifiedInstances, null)).ToList();
                    resolved[i] = Select(track, scope, candidates);
                }
            });

        for (var i = 0; i < unique.Length; i++)
        {
            if (resolved[i].Length == 0)
                throw new IOException(
                    $"Could not verify Plex track '{unique[i].Song.Title}' ({unique[i].Song.Id}) for server '{scope.Server}'.");
            foreach (var index in unique[i].Indices)
                output[index] = resolved[i];
        }
        return output;
    }

    private static async Task<string[]> PlexInstances(IAssistantClient client, CancellationToken ct)
    {
        JsonNode? result;
        try
        {
            result = await client.Call("providers", new { provider_type = "music" }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            throw new IOException("Could not list Music Assistant music providers.", error);
        }

        var providers = result as JsonArray
            ?? (result as JsonObject)?["providers"] as JsonArray
            ?? (result as JsonObject)?["result"] as JsonArray;
        return providers?.OfType<JsonObject>()
            .Where(provider => Text(provider, "domain") == "plex" && Available(provider))
            .Select(provider => Text(provider, "instance_id", "instance"))
            .Where(ValidInstanceId)
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? [];
    }

    private sealed record Candidate(string Uri, bool ExactServerIdentity);

    private static string Select(CastSong song, Scope scope, List<Candidate> candidates)
    {
        var exact = candidates.Where(candidate => candidate.ExactServerIdentity).ToArray();
        if (exact.Length > 1)
            throw new IOException($"Ambiguous Plex server/item mappings for '{song.Title}' ({song.Id}).");
        if (exact.Length == 1)
            return exact[0].Uri;

        var corroborated = candidates.Where(candidate => !candidate.ExactServerIdentity)
            .Select(candidate => candidate.Uri)
            .ToArray();
        return corroborated.Length switch
        {
            1 => corroborated[0],
            > 1 => throw new IOException($"Ambiguous metadata-matched Plex mappings for '{song.Title}' ({song.Id})."),
            _ => ""
        };
    }

    private static IEnumerable<Candidate> Mappings(
        JsonObject item, CastSong song, Scope scope, IReadOnlySet<string> verifiedInstances,
        string? requestedInstance)
    {
        if (ConflictingLibrary(item, song) || item["provider_mappings"] is not JsonArray mappings)
            yield break;

        var expectedId = PlexItemId(song.Id);
        foreach (var mapping in mappings.OfType<JsonObject>())
        {
            var domain = Text(mapping, "provider_domain");
            var instance = Text(mapping, "provider_instance");
            var itemId = Text(mapping, "item_id");
            var sourceUrl = Text(mapping, "url");
            if (domain != "plex" || !ValidInstanceId(instance)
                || !verifiedInstances.Contains(instance)
                || (requestedInstance is not null && instance != requestedInstance)
                || !ValidPlexItemId(itemId)
                || !Available(mapping))
                continue;

            var mappingServer = MappingServer(mapping);
            if (sourceUrl.Length > 0 && mappingServer.Length == 0)
                continue;
            if (mappingServer.Length > 0 && mappingServer != scope.Server)
                continue;

            var exactServerIdentity = mappingServer.Length > 0 && mappingServer == scope.Server
                && itemId == expectedId;
            if (!exactServerIdentity)
            {
                // Without a server identity, only strong metadata may support a
                // fallback; external IDs are intentionally ignored (Plex GUIDs differ).
                if (mappingServer.Length > 0 || itemId != expectedId || !StrongMetadata(item, song))
                    continue;
            }

            yield return new Candidate($"{instance}://track/{itemId}", exactServerIdentity);
        }
    }

    private static bool ConflictingLibrary(JsonObject item, CastSong song)
    {
        var sourceLibrary = song.SourceTrack?.LibraryId;
        var itemLibrary = Text(item, "library_id", "library");
        return !string.IsNullOrEmpty(sourceLibrary)
            && itemLibrary.Length > 0
            && !string.Equals(sourceLibrary, itemLibrary, StringComparison.Ordinal);
    }

    private static bool StrongMetadata(JsonObject item, CastSong song)
    {
        var artist = Text(item, "artist", "artists");
        var album = Text(item, "album", "album_name");
        if (artist.Length == 0 || album.Length == 0
            || !Equal(Text(item, "name", "title"), song.Title)
            || !Equal(artist, song.Artist)
            || !Equal(album, song.Album))
            return false;

        var number = Number(item, "track_number", "number");
        if (song.Number > 0 && number > 0 && number != song.Number)
            return false;

        var duration = Number(item, "duration");
        return duration > 0 && song.Duration > 0
            && Math.Abs(duration - song.Duration) <= 2
            && MusicBrainzRecordingMatches(item, song.Guid);
    }

    private static bool MusicBrainzRecordingMatches(JsonObject item, string guid)
    {
        var prefix = guid.StartsWith("mbid://", StringComparison.OrdinalIgnoreCase)
            ? "mbid://"
            : guid.StartsWith("musicbrainz://", StringComparison.OrdinalIgnoreCase)
                ? "musicbrainz://"
                : "";
        if (prefix.Length == 0 || item["external_ids"] is not JsonArray externalIds)
            return true;

        var expected = guid[prefix.Length..].Trim();
        var recordings = externalIds.OfType<JsonArray>()
            .Where(pair => pair.Count > 1 && IsMusicBrainzRecordingType(pair[0]?.ToString() ?? ""))
            .Select(pair => pair[1]?.ToString()?.Trim() ?? "")
            .ToArray();
        return recordings.Length == 0
            || recordings.Any(recording =>
                string.Equals(expected, recording, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsMusicBrainzRecordingType(string type) =>
        type.Equals("musicbrainz_recording_id", StringComparison.OrdinalIgnoreCase)
        || type.Equals("musicbrainz_recordingid", StringComparison.OrdinalIgnoreCase)
        || type.Equals("musicbrainz_recording", StringComparison.OrdinalIgnoreCase);

    private static string PlexItemId(string id) => $"/library/metadata/{id}";

    private static bool ValidPlexItemId(string itemId)
    {
        const string prefix = "/library/metadata/";
        return itemId.StartsWith(prefix, StringComparison.Ordinal)
            && long.TryParse(itemId[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var key)
            && key > 0;
    }

    private static string MappingServer(JsonObject mapping)
    {
        var url = Text(mapping, "url");
        const string marker = "#!/server/";
        var start = url.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return "";
        start += marker.Length;
        var end = url.IndexOf('/', start);
        return end > start ? Uri.UnescapeDataString(url[start..end]) : "";
    }

    private static IEnumerable<JsonObject> TrackItems(JsonNode? result)
    {
        if (result is not JsonObject obj)
            yield break;
        var tracks = obj["tracks"] as JsonArray;
        if (tracks is null && obj["result"] is JsonObject nested)
            tracks = nested["tracks"] as JsonArray;
        if (tracks is null && obj["result"] is JsonArray array)
            tracks = array;
        if (tracks is null)
            yield break;
        foreach (var item in tracks.OfType<JsonObject>())
            yield return item;
    }

    private static bool Available(JsonObject mapping) =>
        mapping["available"] is null || mapping["available"]!.ToString() is "true" or "True" or "1";

    private static bool ValidInstanceId(string instanceId)
    {
        if (instanceId.Length == 0)
            return false;
        return instanceId.All(character =>
            character is >= 'a' and <= 'z'
            or >= 'A' and <= 'Z'
            or >= '0' and <= '9'
            or '_' or '-');
    }

    private static string Text(JsonNode? node, params string[] keys)
    {
        foreach (var key in keys)
        {
            var value = Display(node?[key]);
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }
        return "";
    }

    private static string Display(JsonNode? node) => node switch
    {
        JsonObject obj => Text(obj, "name", "title"),
        JsonArray array => string.Join(", ", array.Select(Display).Where(value => value.Length > 0)),
        _ => node?.ToString() ?? ""
    };

    private static double Number(JsonNode? node, params string[] keys) =>
        double.TryParse(Text(node, keys), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;

    private static bool Equal(string left, string right) =>
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
}
