using System.Diagnostics;
using System.Net;
using System.Text;
using Mixamp.Core;

public static class MatchCatalogChecks
{
    const string EditionId = "11111111-1111-4111-8111-111111111111";
    const string SearchRelease = "33333333-3333-4333-8333-333333333333";

    public static async Task Run(Library library, Action<bool, string> check)
    {
        var handler = new FixtureHandler();
        using var client = new HttpClient(handler, disposeHandler: true);
        var catalog = new MatchCatalog(library, client);

        handler.FailNext(HttpStatusCode.ServiceUnavailable, "2");
        var releases = await catalog.Search("Sean Paul feat. Sasha", "", "Dutty Rock", true, default);
        check(handler.Requests.Count == 2 && handler.Requests[0].Uri == handler.Requests[1].Uri &&
            Stopwatch.GetElapsedTime(handler.Requests[0].Timestamp,handler.Requests[1].Timestamp).TotalSeconds >= 1.95,
            "MusicBrainz search honors Retry-After before recovering from a 503");
        check(releases.Length == 1, "MusicBrainz release search returns fixture results");
        var release = releases.Single();
        check(release.Key == EditionId && release.Year == 2022, "release preserves UUID and year");
        check(release.Title == "Dutty Rock (20th Anniversary Edition)" &&
            release.Detail == "20th Anniversary Edition", "release preserves edition detail in display title");
        check(Guid.TryParseExact(release.Key, "D", out _) && release.Artist == "Sean Paul",
            "release UUID and main album artist are preserved");

        handler.FailNext(HttpStatusCode.TooManyRequests, "1");
        var songs = await catalog.Songs(release, default);
        check(handler.Requests.Count == 4 && handler.Requests[2].Uri == handler.Requests[3].Uri,
            "MusicBrainz track list recovers from a 429 without repeating the search");
        check(songs.Select(s => (s.Disc, s.Number, s.Title)).SequenceEqual(new[]
        {
            (1, 1, "Intro"), (1, 2, "I'm Still in Love With You"), (2, 1, "Outro"),
        }), "release tracks retain exact disc and track slots");
        check(songs[1].Artist == "Sean Paul feat. Sasha" && songs[1].Duration == 247000,
            "track artist joins and duration are parsed");

        var recordingReleases = await catalog.Search(
            "Sean Paul feat. Sasha", "I'm Still in Love With You", "", true, default);
        check(recordingReleases.Any(r => r.Key == SearchRelease),
            "recording search follows result recordings to their releases");
        check(recordingReleases.Single(r => r.Key == SearchRelease).Artist == "Sean Paul",
            "recording performer is not guessed as a release album artist");

        int requestsBeforeInvalid = handler.Requests.Count;
        bool invalidRejected = false;
        try
        {
            await catalog.Songs(release with { Key = "not/a/uuid" }, default);
        }
        catch (ArgumentException) { invalidRejected = true; }
        check(invalidRejected && handler.Requests.Count == requestsBeforeInvalid,
            "malformed MusicBrainz release keys are rejected before requesting");

        var empty = await catalog.Search("Sean Paul", "", "empty fixture", true, default);
        check(empty.Length == 0, "empty MusicBrainz results are returned as empty");
        bool surfacedError = false;
        try
        {
            await catalog.Search("Sean Paul", "", "error fixture", true, default);
        }
        catch (IOException ex) when (ex.Message.Contains("fixture error", StringComparison.OrdinalIgnoreCase))
        {
            surfacedError = true;
        }
        check(surfacedError, "MusicBrainz API errors are surfaced descriptively");

        var expectedPaths = new HashSet<string>(StringComparer.Ordinal)
        {
            "/ws/2/release/",
            "/ws/2/recording/",
            "/ws/2/release/" + EditionId,
        };
        check(handler.Requests.Count == 7 && handler.Requests.All(request =>
                request.Uri.Scheme == Uri.UriSchemeHttps
                && request.Uri.Host == "musicbrainz.org"
                && expectedPaths.Contains(request.Uri.AbsolutePath)
                && request.Authorization == null
                && !request.Headers.Keys.Any(key => key.StartsWith("X-Plex-", StringComparison.OrdinalIgnoreCase))),
            "injected requests use only expected HTTPS MusicBrainz destinations without auth or Plex headers");
        check(handler.Requests.Zip(handler.Requests.Skip(1)).All(pair =>
                Stopwatch.GetElapsedTime(pair.First.Timestamp, pair.Second.Timestamp) >= TimeSpan.FromMilliseconds(900)),
            "MusicBrainz injected requests are rate limited to at least 900 ms apart");

        using var cancel = new CancellationTokenSource();
        handler.FailNext(HttpStatusCode.ServiceUnavailable, "1", () => cancel.CancelAfter(50));
        bool stopped = false;
        try { await catalog.Search("Artist", "", "Canceled", true, cancel.Token); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { stopped = true; }
        check(stopped && handler.Requests.Count == 8, "canceling a MusicBrainz retry stops before the next GET");

        handler.FailNext(HttpStatusCode.ServiceUnavailable, DateTimeOffset.UtcNow.AddMinutes(2).ToString("R"));
        for (int i=0; i<2; i++)
        {
            bool busy = false;
            try { await new MatchCatalog(library,client).Search("Artist", "", "Busy", true, default); }
            catch (IOException ex) when (ex.Message.Contains("503") && ex.Message.Contains("search Plex")) { busy=true; }
            check(busy && handler.Requests.Count == 9, i==0
                ? "long MusicBrainz cooldown gives retry guidance instead of hanging"
                : "MusicBrainz cooldown survives reopening the dialog without another request");
        }
    }

    sealed class FixtureHandler : HttpMessageHandler
    {
        public sealed record Captured(Uri Uri, string? Authorization, Dictionary<string, string[]> Headers, long Timestamp);
        public List<Captured> Requests { get; } = [];
        Func<HttpResponseMessage>? failure;
        public void FailNext(HttpStatusCode code, string retryAfter, Action? onSend=null)
        {
            failure = () => {
                var response = new HttpResponseMessage(code);
                response.Headers.Add("Retry-After",retryAfter);
                onSend?.Invoke();
                return response;
            };
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var headers = request.Headers.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.ToArray(),
                StringComparer.OrdinalIgnoreCase);
            Requests.Add(new(uri, request.Headers.Authorization?.ToString(), headers, Stopwatch.GetTimestamp()));
            if (failure is {} fail)
            {
                failure = null;
                return Task.FromResult(fail());
            }
            string body;
            string query = Uri.UnescapeDataString(uri.Query);
            if (uri.AbsolutePath == "/ws/2/release/")
            {
                body = query.Contains("error fixture", StringComparison.OrdinalIgnoreCase)
                    ? """{"error":"fixture error: unavailable"}"""
                    : query.Contains("empty fixture", StringComparison.OrdinalIgnoreCase)
                        ? """{"releases":[]}"""
                        : ReleaseSearchJson;
            }
            else if (uri.AbsolutePath == "/ws/2/recording/")
                body = RecordingSearchJson;
            else if (uri.AbsolutePath == "/ws/2/release/" + EditionId)
                body = ReleaseTracksJson;
            else
                body = """{"error":"unexpected fixture path"}""";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }

        const string ReleaseSearchJson = """
        {"releases":[
          {"id":"11111111-1111-4111-8111-111111111111","title":"Dutty Rock","date":"2022-11-11",
           "disambiguation":"20th Anniversary Edition",
           "artist-credit":[{"name":"Sean Paul","artist":{"name":"Sean Paul"},"joinphrase":" feat. "},
                           {"name":"Sasha","artist":{"name":"Sasha"},"joinphrase":""}]}
        ]}
        """;

        const string RecordingSearchJson = """
        {"recordings":[
          {"title":"I'm Still in Love With You",
           "artist-credit":[{"name":"Sean Paul","artist":{"name":"Sean Paul"},"joinphrase":" feat. "},
                            {"name":"Sasha","artist":{"name":"Sasha"},"joinphrase":""}],
           "releases":[
             {"id":"33333333-3333-4333-8333-333333333333","title":"Dutty Rock",
              "artist-credit":[{"name":"Sean Paul","artist":{"name":"Sean Paul"},"joinphrase":""}]}
           ]}
        ]}
        """;

        const string ReleaseTracksJson = """
        {"id":"11111111-1111-4111-8111-111111111111","media":[
          {"position":1,"tracks":[
            {"number":"1","title":"Intro","length":10000,
             "artist-credit":[{"name":"Sean Paul","artist":{"name":"Sean Paul"},"joinphrase":""}]},
            {"number":"2","title":"I'm Still in Love With You","length":247000,
             "artist-credit":[{"name":"Sean Paul","artist":{"name":"Sean Paul"},"joinphrase":" feat. "},
                              {"name":"Sasha","artist":{"name":"Sasha"},"joinphrase":""}]}
          ]},
          {"position":2,"tracks":[
            {"number":"1","title":"Outro","length":12000,
             "artist-credit":[{"name":"Sean Paul","artist":{"name":"Sean Paul"},"joinphrase":""}]}
          ]}
        ]}
        """;
    }
}
