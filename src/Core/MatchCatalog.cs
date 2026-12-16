using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mixamp.Core;

// Explicit catalog searches for Fix Match. Plex queries stay inside the connected
// library section; MusicBrainz queries are public text lookups with no credentials.
public sealed class MatchCatalog(Library library, HttpClient? musicBrainz = null)
{
    const string PlexSource = "Plex";
    const string MusicBrainzSource = "MusicBrainz";
    const int MaxResults = 25;
    const int MaxPlexPages = 8;
    const int MaxPlexTracks = 1024;
    const int MaxResponseBytes = 4 * 1024 * 1024;
    static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    const int MusicBrainzIntervalMs = 1100;
    const int MaxRetries = 3;

    static readonly HttpClient DefaultClient = new(
        new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }
    )
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };
    static readonly SemaphoreSlim MusicBrainzGate = new(1, 1);
    static long musicBrainzNextStart;
    static int busyStatus;
    static readonly string UserAgent = BuildUserAgent();
    static readonly Regex Guest = new(
        @"\s+(?:feat(?:uring)?|ft)\.?\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );
    static readonly Regex TitleGuest = new(
        @"\s*[\[(](?:feat(?:uring)?|ft)\.?\s+[^\])]+[\])]\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );
    static readonly Regex Edition = new(
        @"\b(?:edition|anniversary|deluxe|remaster(?:ed)?|expanded|bonus|special|collector'?s?|complete|reissue|explicit|clean|limited|legacy|definitive|import|mono|stereo|tour|soundtrack|remix(?:es)?|demo|live|unplugged|acoustic|instrumental|karaoke|promo)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );
    static readonly Regex PlexKey = new(
        @"\A[A-Za-z0-9_-]{1,128}\z",
        RegexOptions.CultureInvariant
    );

    readonly HttpClient mb = musicBrainz ?? DefaultClient;

    sealed class PlexCandidate(string key, string album, string artist, int year)
    {
        public string Key { get; } = key;
        public string Album { get; } = album;
        public string Artist { get; } = artist;
        public int Year { get; set; } = year;
    }

    public async Task<MatchRelease[]> Search(
        string artist,
        string title,
        string album,
        bool external,
        CancellationToken ct
    )
    {
        if (library == null)
            throw new InvalidOperationException("No Plex library is connected.");
        ct.ThrowIfCancellationRequested();
        artist = (artist ?? "").Trim();
        title = (title ?? "").Trim();
        album = (album ?? "").Trim();
        if (external)
            return album.Length > 0
                ? await SearchMusicBrainzRelease(artist, album, ct).ConfigureAwait(false)
                : await SearchMusicBrainzRecording(artist, title, ct).ConfigureAwait(false);
        return album.Length > 0
            ? await SearchPlexRelease(artist, album, ct).ConfigureAwait(false)
            : await SearchPlexRecording(artist, title, ct).ConfigureAwait(false);
    }

    public async Task<MatchSong[]> Songs(MatchRelease release, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (library == null)
            throw new InvalidOperationException("No Plex library is connected.");
        ct.ThrowIfCancellationRequested();
        string source = (release.Source ?? "").Trim();
        if (source.Equals(PlexSource, StringComparison.OrdinalIgnoreCase))
            return await PlexSongs(release, ct).ConfigureAwait(false);
        if (source.Equals(MusicBrainzSource, StringComparison.OrdinalIgnoreCase))
            return await MusicBrainzSongs(release, ct).ConfigureAwait(false);
        throw new ArgumentException("Unknown match source.", nameof(release));
    }

    async Task<MatchRelease[]> SearchPlexRelease(string artist, string album, CancellationToken ct)
    {
        string main = MainArtist(artist);
        string query = JoinText(album, main);
        var tracks = await PlexSearchTracks(query, ct).ConfigureAwait(false);
        var map = new Dictionary<string, PlexCandidate>(StringComparer.Ordinal);
        foreach (var track in tracks)
        {
            if (!PlexKey.IsMatch(track.AlbumId))
                continue;
            string albumTitle = track.Album.Trim();
            if (albumTitle.Length == 0 || !AlbumMatches(albumTitle, album))
                continue;
            string releaseArtist = MainArtist(track.AlbumArtistDisplay);
            if (releaseArtist.Length == 0)
                continue;
            if (main.Length > 0 && !ArtistMatches(releaseArtist, main))
                continue;
            if (!map.TryGetValue(track.AlbumId, out var candidate))
                map.Add(
                    track.AlbumId,
                    new(track.AlbumId, albumTitle, releaseArtist, ValidYear(track.Year))
                );
            else if (candidate.Year == 0 && track.Year is > 0 and <= 9999)
                candidate.Year = track.Year;
        }
        return OrderPlex(map.Values, album, main).Take(MaxResults).ToArray();
    }

    async Task<MatchRelease[]> SearchPlexRecording(
        string artist,
        string title,
        CancellationToken ct
    )
    {
        string main = MainArtist(artist);
        if (title.Length == 0 && main.Length == 0)
            return [];
        // Plex's generic Songs search omits track.originalTitle (guest performer).
        // A title-only search still finds compilation tracks credited to the singer.
        string query = title.Length > 0 ? title : main;
        var tracks = await PlexSearchTracks(query, ct).ConfigureAwait(false);
        var map = new Dictionary<string, PlexCandidate>(StringComparer.Ordinal);
        foreach (var track in tracks)
        {
            if (!PlexKey.IsMatch(track.AlbumId))
                continue;
            string albumTitle = track.Album.Trim();
            if (albumTitle.Length == 0)
                continue;
            if (title.Length > 0 && !TitleMatches(track.Title, title))
                continue;
            if (main.Length > 0 && !ArtistMatches(track.ArtistDisplay, main))
                continue;
            string releaseArtist = MainArtist(track.AlbumArtistDisplay);
            if (releaseArtist.Length == 0)
                continue;
            if (!map.TryGetValue(track.AlbumId, out var candidate))
                map.Add(
                    track.AlbumId,
                    new(track.AlbumId, albumTitle, releaseArtist, ValidYear(track.Year))
                );
            else if (candidate.Year == 0 && track.Year is > 0 and <= 9999)
                candidate.Year = track.Year;
        }
        return OrderPlex(map.Values, null, main).Take(MaxResults).ToArray();
    }

    async Task<Track[]> PlexSearchTracks(string query, CancellationToken ct)
    {
        if (query.Length == 0)
            return [];
        var tracks = new List<Track>();
        string section = library.MatchScope.Library;
        int offset = 0;
        for (int page = 0; page < MaxPlexPages && tracks.Count < MaxPlexTracks; page++)
        {
            ct.ThrowIfCancellationRequested();
            var result = await library
                .Songs(offset, "title", false, query, ct)
                .ConfigureAwait(false);
            var rows = result.Tracks;
            if (rows.Count == 0)
                break;
            foreach (var track in rows)
            {
                if (track.LibraryId.Length > 0 && track.LibraryId != section)
                    continue;
                tracks.Add(track);
                if (tracks.Count >= MaxPlexTracks)
                    break;
            }
            offset += rows.Count;
            if (!result.More)
                break;
        }
        return tracks.ToArray();
    }

    static IEnumerable<MatchRelease> OrderPlex(
        IEnumerable<PlexCandidate> candidates,
        string? albumQuery,
        string? artistQuery
    )
    {
        string albumKey = albumQuery == null ? "" : Key(albumQuery);
        string artistKey = artistQuery == null ? "" : ArtistKey(artistQuery);
        return candidates
            .OrderByDescending(c =>
                albumKey.Length > 0 && Key(c.Album) == albumKey
            )
            .ThenByDescending(c =>
                artistKey.Length > 0 && ArtistKey(c.Artist) == artistKey
            )
            .ThenByDescending(c => c.Year)
            .ThenBy(c => c.Album, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(c => c.Key, StringComparer.Ordinal)
            .Select(c =>
                new MatchRelease(c.Key, c.Album, c.Artist, c.Year, PlexSource, "")
            );
    }

    async Task<MatchRelease[]> SearchMusicBrainzRelease(
        string artist,
        string album,
        CancellationToken ct
    )
    {
        if (album.Length == 0)
            return [];
        string main = MainArtist(artist);
        // MusicBrainz may put "(20th Anniversary)" in the disambiguation
        // instead of the indexed title. Search both forms, then filter locally.
        string query = $"release:{LuceneValue(album)}";
        int suffix = album.LastIndexOf('(');
        if (suffix > 0 && album.EndsWith(')') && Edition.IsMatch(album[suffix..]))
            query = $"({query} OR release:{LuceneValue(album[..suffix])})";
        if (main.Length > 0)
            query += $" AND artist:{LuceneValue(main)}";
        var uri = new Uri(
            "https://musicbrainz.org/ws/2/release/?query="
                + Uri.EscapeDataString(query)
                + "&fmt=json&limit="
                + MaxResults.ToString(CultureInfo.InvariantCulture)
        );
        var root = await GetJson(uri, ct).ConfigureAwait(false);
        var rows = RequireArray(root, "releases", "release list");
        var releases = new List<MatchRelease>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in rows)
        {
            if (node is not JsonObject item)
                continue;
            var release = ParseRelease(item);
            if (release == null)
                continue;
            if (!AlbumMatches(release.Title, album))
                continue;
            if (main.Length > 0 && !ArtistMatches(release.Artist, main))
                continue;
            if (!seen.Add(release.Key))
                continue;
            releases.Add(release);
            if (releases.Count >= MaxResults)
                break;
        }
        return releases.OrderByDescending(r => Key(r.Title).Contains(Key(album), StringComparison.Ordinal)).ToArray();
    }

    async Task<MatchRelease[]> SearchMusicBrainzRecording(
        string artist,
        string title,
        CancellationToken ct
    )
    {
        string main = MainArtist(artist);
        var clauses = new List<string>();
        if (title.Length > 0)
            clauses.Add($"recording:{LuceneValue(title)}");
        if (main.Length > 0)
            clauses.Add($"artist:{LuceneValue(main)}");
        if (clauses.Count == 0)
            return [];
        string query = string.Join(" AND ", clauses);
        var uri = new Uri(
            "https://musicbrainz.org/ws/2/recording/?query="
                + Uri.EscapeDataString(query)
                + "&fmt=json&limit="
                + MaxResults.ToString(CultureInfo.InvariantCulture)
        );
        var root = await GetJson(uri, ct).ConfigureAwait(false);
        var recordings = RequireArray(root, "recordings", "recording list");
        var releases = new List<MatchRelease>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in recordings)
        {
            if (node is not JsonObject recording)
                continue;
            string recordingTitle = StringValue(recording, "title").Trim();
            string recordingCredit = CreditText(recording["artist-credit"]);
            if (title.Length > 0 && !TitleMatches(recordingTitle, title))
                continue;
            if (main.Length > 0 && !ArtistMatches(recordingCredit, main))
                continue;
            if (recording["releases"] is not JsonArray candidates)
                continue;
            foreach (var releaseNode in candidates)
            {
                if (releaseNode is not JsonObject item)
                    continue;
                // The recording's performer is not necessarily the release's
                // album artist (notably for compilations). Omit incomplete
                // release credits rather than guessing.
                var release = ParseRelease(item);
                if (release == null || !seen.Add(release.Key))
                    continue;
                releases.Add(release);
                if (releases.Count >= MaxResults)
                    return releases.ToArray();
            }
        }
        return releases.ToArray();
    }

    async Task<MatchSong[]> PlexSongs(MatchRelease release, CancellationToken ct)
    {
        string key = (release.Key ?? "").Trim();
        if (!PlexKey.IsMatch(key))
            throw new ArgumentException("The Plex release key is invalid.", nameof(release));
        var tracks = await library.ReadAlbumQueue(key, ct).ConfigureAwait(false);
        string section = library.MatchScope.Library;
        var songs = new List<MatchSong>(tracks.Length);
        foreach (var track in tracks)
        {
            if (track.LibraryId.Length > 0 && track.LibraryId != section)
                continue;
            string title = track.Title.Trim();
            string artist = track.ArtistDisplay.Trim();
            if (title.Length == 0 || artist.Length == 0 || track.Number <= 0)
                continue;
            int disc = track.Disc > 0 ? track.Disc : 1;
            long duration = track.Duration > 0 ? track.Duration : 0;
            songs.Add(new(title, artist, disc, track.Number, duration));
        }
        return songs.ToArray();
    }

    async Task<MatchSong[]> MusicBrainzSongs(MatchRelease release, CancellationToken ct)
    {
        string key = (release.Key ?? "").Trim();
        if (!Guid.TryParseExact(key, "D", out _))
            throw new ArgumentException("The MusicBrainz release id is invalid.", nameof(release));
        var uri = new Uri(
            "https://musicbrainz.org/ws/2/release/"
                + Uri.EscapeDataString(key)
                + "?inc=recordings+artist-credits&fmt=json"
        );
        var root = await GetJson(uri, ct).ConfigureAwait(false);
        if (root is not JsonObject payload)
            throw new IOException("MusicBrainz returned an unreadable release.");
        string returned = StringValue(payload, "id").Trim();
        if (!returned.Equals(key, StringComparison.OrdinalIgnoreCase))
            throw new IOException("MusicBrainz returned a different release.");
        if (payload["media"] is not JsonArray media)
            throw new IOException("MusicBrainz returned a release without media.");
        string releaseCredit = CreditText(payload["artist-credit"]);
        var rows = new List<(int Order, MatchSong Song)>();
        var slots = new HashSet<(int Disc, int Number)>();
        int order = 0;
        foreach (var mediumNode in media)
        {
            if (mediumNode is not JsonObject medium)
                throw new IOException("MusicBrainz returned an unreadable medium.");
            if (
                !TryInt(medium["position"], out int disc)
                || disc <= 0
                || disc > 999
            )
                throw new IOException("MusicBrainz returned an invalid disc number.");
            if (medium["tracks"] is not JsonArray tracks)
            {
                if (medium["tracks"] == null)
                    continue;
                throw new IOException("MusicBrainz returned an unreadable track list.");
            }
            foreach (var trackNode in tracks)
            {
                order++;
                if (trackNode is not JsonObject track)
                    throw new IOException("MusicBrainz returned an unreadable track.");
                string title = StringValue(track, "title").Trim();
                string recordingCredit = "";
                long recordingLength = 0;
                if (track["recording"] is JsonObject recording)
                {
                    if (title.Length == 0)
                        title = StringValue(recording, "title").Trim();
                    recordingCredit = CreditText(recording["artist-credit"]);
                    if (track["length"] == null)
                        recordingLength = LongValue(recording["length"]);
                }
                if (title.Length == 0)
                    continue;
                string artist = CreditText(track["artist-credit"]);
                if (artist.Length == 0)
                    artist = recordingCredit;
                if (artist.Length == 0)
                    artist = releaseCredit;
                artist = artist.Trim();
                if (artist.Length == 0)
                    throw new IOException("MusicBrainz returned a track without an artist.");
                if (
                    !TryInt(track["number"], out int number)
                    || number <= 0
                    || number > 9999
                )
                    continue;
                if (!slots.Add((disc, number)))
                    continue;
                long duration = track["length"] != null
                    ? LongValue(track["length"])
                    : recordingLength;
                if (duration < 0)
                    throw new IOException("MusicBrainz returned an invalid track length.");
                rows.Add((order, new MatchSong(title, artist, disc, number, duration)));
            }
        }
        return rows
            .OrderBy(row => row.Song.Disc)
            .ThenBy(row => row.Song.Number)
            .ThenBy(row => row.Order)
            .Select(row => row.Song)
            .ToArray();
    }

    static MatchRelease? ParseRelease(JsonObject item)
    {
        string key = StringValue(item, "id").Trim();
        string title = StringValue(item, "title").Trim();
        if (!Guid.TryParseExact(key, "D", out _) || title.Length == 0)
            return null;
        string credit = CreditText(item["artist-credit"]);
        if (credit.Length == 0 && item["release-group"] is JsonObject group)
            credit = CreditText(group["artist-credit"]);
        string artist = MainArtist(credit);
        if (artist.Length == 0)
            return null;
        string detail = StringValue(item, "disambiguation").Trim();
        var display = new List<string> { detail, StringValue(item, "country") };
        if (item["media"] is JsonArray media)
            display.AddRange(media.Select(m => StringValue(m, "format")).Distinct());
        if (item["track-count"] is {} count && TryInt(count, out int n) && n > 0)
            display.Add(n == 1 ? "1 track" : $"{n} tracks");
        display.Add(StringValue(item, "barcode"));
        return new(
            key,
            EditionTitle(title, detail),
            artist,
            ReleaseYear(item),
            MusicBrainzSource,
            string.Join(" · ", display.Where(s => !string.IsNullOrWhiteSpace(s)))
        );
    }

    static string EditionTitle(string title, string disambiguation)
    {
        if (disambiguation.Length == 0 || !Edition.IsMatch(disambiguation))
            return title;
        if (Key(title).Contains(Key(disambiguation), StringComparison.Ordinal))
            return title;
        return $"{title} ({disambiguation})";
    }

    static int ReleaseYear(JsonObject item)
    {
        string date = StringValue(item, "date");
        if (date.Length == 0 && item["release-group"] is JsonObject group)
            date = StringValue(group, "first-release-date");
        date = date.Trim();
        if (date.Length < 4)
            return 0;
        for (int i = 0; i < 4; i++)
            if (!char.IsAsciiDigit(date[i]))
                return 0;
        return int.TryParse(
                date.AsSpan(0, 4),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out int year
            )
            && year is > 0 and <= 9999
            ? year
            : 0;
    }

    static string CreditText(JsonNode? node)
    {
        if (node is not JsonArray array)
            return "";
        var buffer = new StringBuilder();
        foreach (var entry in array)
        {
            if (entry is not JsonObject credit)
                continue;
            string name = StringValue(credit, "name");
            if (name.Length == 0 && credit["artist"] is JsonObject artist)
                name = StringValue(artist, "name");
            name = name.Trim();
            if (name.Length == 0)
                continue;
            buffer.Append(name);
            buffer.Append(StringValue(credit, "joinphrase"));
        }
        return buffer.ToString().Trim();
    }

    static string MainArtist(string value)
    {
        string trimmed = (value ?? "").Trim();
        return trimmed.Length == 0 ? "" : Guest.Split(trimmed, 2)[0].Trim();
    }

    static string Key(string value)
    {
        var normalized = (value ?? "").Normalize(NormalizationForm.FormD);
        var buffer = new StringBuilder(normalized.Length);
        foreach (var c in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsLetterOrDigit(c))
                buffer.Append(char.ToUpperInvariant(c));
        }
        return buffer.ToString();
    }

    static string ArtistKey(string value)
    {
        string artist = MainArtist(value);
        if (artist.StartsWith("The ", StringComparison.OrdinalIgnoreCase))
            artist = artist[4..];
        return Key(artist);
    }

    static bool AlbumMatches(string candidate, string query)
    {
        string q = Key(query);
        if (q.Length == 0)
            return true;
        string c = Key(candidate);
        return c.Length > 0
            && (c.Contains(q, StringComparison.Ordinal) || q.Contains(c, StringComparison.Ordinal));
    }

    static bool TitleMatches(string candidate, string query)
    {
        string q = Key(TitleGuest.Replace(query ?? "", ""));
        if (q.Length == 0)
            return true;
        string c = Key(TitleGuest.Replace(candidate ?? "", ""));
        return c.Length > 0
            && (c.Contains(q, StringComparison.Ordinal) || q.Contains(c, StringComparison.Ordinal));
    }

    static bool ArtistMatches(string candidate, string query)
    {
        string q = ArtistKey(query);
        if (q.Length == 0)
            return true;
        string c = ArtistKey(candidate);
        return c.Length > 0
            && (c.Equals(q, StringComparison.Ordinal)
                || c.Contains(q, StringComparison.Ordinal)
                || q.Contains(c, StringComparison.Ordinal));
    }

    static string JoinText(params string[] parts) =>
        string.Join(
            " ",
            parts.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part.Trim())
        );

    static int ValidYear(int year) => year is > 0 and <= 9999 ? year : 0;

    static string LuceneValue(string value)
    {
        string normalized = Regex.Replace((value ?? "").Trim(), @"\s+", " ");
        return "\""
            + normalized.Replace("\\", "\\\\").Replace("\"", "\\\"")
            + "\"";
    }

    static JsonArray RequireArray(JsonNode? root, string property, string description)
    {
        if (root is not JsonObject obj)
            throw new IOException("MusicBrainz returned an unreadable response.");
        if (obj["error"] != null && obj[property] == null)
        {
            string detail = obj["error"] switch
            {
                JsonValue value when value.TryGetValue<string>(out var message) => message,
                JsonObject error => StringValue(error, "message"),
                _ => "",
            };
            throw new IOException(
                detail.Length > 0
                    ? "MusicBrainz returned an error: " + detail.Trim()
                    : "MusicBrainz returned an error."
            );
        }
        if (obj[property] is not JsonArray array)
            throw new IOException($"MusicBrainz returned an unreadable {description}.");
        return array;
    }

    static string StringValue(JsonNode? node, string key) =>
        node is JsonObject obj
        && obj[key] is JsonValue value
        && value.TryGetValue<string>(out var text)
            ? text
            : "";

    static bool TryInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue json)
            return false;
        if (json.TryGetValue<int>(out value))
            return true;
        if (json.TryGetValue<long>(out var wide))
        {
            if (wide is < int.MinValue or > int.MaxValue)
                return false;
            value = (int)wide;
            return true;
        }
        if (json.TryGetValue<string>(out var text))
            return int.TryParse(
                text.Trim(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out value
            );
        return false;
    }

    static long LongValue(JsonNode? node)
    {
        if (node is not JsonValue json)
            return 0;
        if (json.TryGetValue<long>(out var value))
            return value;
        if (json.TryGetValue<int>(out var narrow))
            return narrow;
        if (json.TryGetValue<double>(out var real))
            return real is >= long.MinValue and <= long.MaxValue ? (long)real : 0;
        if (
            json.TryGetValue<string>(out var text)
            && long.TryParse(
                text.Trim(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out value
            )
        )
            return value;
        return 0;
    }

    static string BuildUserAgent()
    {
        var version = typeof(MatchCatalog).Assembly.GetName().Version;
        string label =
            version is { Major: >= 0, Minor: >= 0, Build: >= 0 }
                ? version.ToString(3)
                : "1.0.0";
        return $"Mixamp/{label} (https://github.com/mwgaillardetz/mixamp)";
    }

    static IOException Busy(int status, long waitMs)
    {
        string reason = status == 429 ? "is limiting requests" : "is temporarily busy";
        long seconds = (waitMs + 999) / 1000;
        string when = seconds >= 60 ? $"in about {(seconds + 59) / 60} min" : $"in {seconds} seconds";
        return new IOException($"MusicBrainz {reason} (HTTP {status}). Try again {when} or search Plex.");
    }

    // The service applies its limits across searches and release lookups.
    // Keep the gate until the response headers establish the next safe slot.
    async Task<HttpResponseMessage> SendMusicBrainz(Uri uri, CancellationToken ct)
    {
        long deadline = Environment.TickCount64 + (long)RequestTimeout.TotalMilliseconds;
        await MusicBrainzGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                long wait = musicBrainzNextStart - Environment.TickCount64;
                if (wait > 0)
                {
                    // A long Retry-After is a cooldown, not a reason to leave
                    // the dialog waiting. Subsequent searches honor it too.
                    if (busyStatus != 0 && (wait > 8000 || musicBrainzNextStart >= deadline - 1000))
                        throw Busy(busyStatus, wait);
                    await Task.Delay(TimeSpan.FromMilliseconds(wait), ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.UserAgent.ParseAdd(UserAgent);
                request.Headers.Accept.ParseAdd("application/json");
                musicBrainzNextStart = Environment.TickCount64 + MusicBrainzIntervalMs;
                busyStatus = 0;
                var response = await mb.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                if (response.RequestMessage?.RequestUri is {} target && !SameRequestTarget(target, uri))
                {
                    response.Dispose();
                    throw new IOException("MusicBrainz redirected the request.");
                }
                if ((int)response.StatusCode is not (503 or 429)) return response;
                using (response)
                {
                    busyStatus = (int)response.StatusCode;
                    var retry = response.Headers.RetryAfter;
                    var requested = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.Zero;
                    long backoff = (MusicBrainzIntervalMs << attempt) + Random.Shared.Next(50, 301);
                    long delay = Math.Max(backoff, (long)Math.Ceiling(requested.TotalMilliseconds));
                    musicBrainzNextStart = Environment.TickCount64 + delay;
                    if (attempt >= MaxRetries) throw Busy(busyStatus, delay);
                }
            }
        }
        finally
        {
            MusicBrainzGate.Release();
        }
    }

    static void ValidateMusicBrainzUri(Uri uri)
    {
        if (
            !uri.IsAbsoluteUri
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.Host.Equals("musicbrainz.org", StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0
            || uri.Fragment.Length != 0
        )
            throw new InvalidOperationException(
                "MusicBrainz requests must use HTTPS to musicbrainz.org."
            );
    }

    static bool SameRequestTarget(Uri actual, Uri requested) =>
        actual.IsAbsoluteUri
        && requested.IsAbsoluteUri
        && actual.Scheme.Equals(requested.Scheme, StringComparison.OrdinalIgnoreCase)
        && actual.Host.Equals(requested.Host, StringComparison.OrdinalIgnoreCase)
        && actual.Port == requested.Port
        && string.Equals(actual.PathAndQuery, requested.PathAndQuery, StringComparison.Ordinal);

    static async Task<string> ReadLimited(
        HttpContent content,
        int maxBytes,
        CancellationToken ct
    )
    {
        if (content.Headers.ContentLength is long known && known > maxBytes)
            throw new IOException("MusicBrainz returned an unusually large response.");
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] block = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(block, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new IOException("MusicBrainz returned an unusually large response.");
            buffer.Write(block, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }

    static string RemoteError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return "";
        try
        {
            var node = JsonNode.Parse(body);
            if (node is JsonObject obj && obj["error"] is { } error)
            {
                string message = error switch
                {
                    JsonValue value when value.TryGetValue<string>(out var text) => text,
                    JsonObject nested => StringValue(nested, "message"),
                    _ => "",
                };
                message = Regex.Replace(message.Trim(), @"\s+", " ");
                if (message.Length > 200)
                    message = message[..200] + "…";
                return message;
            }
        }
        catch (JsonException)
        {
            // Only structured MusicBrainz messages are surfaced.
        }
        return "";
    }

    async Task<JsonNode> GetJson(Uri uri, CancellationToken ct)
    {
        ValidateMusicBrainzUri(uri);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        HttpResponseMessage response;
        try
        {
            response = await SendMusicBrainz(uri, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("MusicBrainz did not respond in time.");
        }
        catch (HttpRequestException ex)
        {
            throw new IOException("Could not reach MusicBrainz: " + ex.Message, ex);
        }
        using (response)
        {
            if ((int)response.StatusCode is >= 300 and < 400)
                throw new IOException("MusicBrainz returned an unexpected redirect.");
            if (!response.IsSuccessStatusCode)
            {
                string detail = "";
                try
                {
                    detail = await ReadLimited(response.Content, 16 * 1024, timeout.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                    when (ex is IOException or OperationCanceledException or HttpRequestException)
                {
                    // The status code still explains the failure.
                }
                string message = $"MusicBrainz returned HTTP {(int)response.StatusCode}.";
                string remote = RemoteError(detail);
                if (remote.Length > 0)
                    message += " " + remote;
                throw new IOException(message);
            }
            string body;
            try
            {
                body = await ReadLimited(response.Content, MaxResponseBytes, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException("MusicBrainz did not respond in time.");
            }
            catch (HttpRequestException ex)
            {
                throw new IOException(
                    "MusicBrainz response could not be read: " + ex.Message,
                    ex
                );
            }
            if (string.IsNullOrWhiteSpace(body))
                throw new IOException("MusicBrainz returned an empty response.");
            try
            {
                return JsonNode.Parse(body)
                    ?? throw new IOException("MusicBrainz returned an empty response.");
            }
            catch (JsonException ex)
            {
                throw new IOException("MusicBrainz returned an unreadable response.", ex);
            }
        }
    }
}
