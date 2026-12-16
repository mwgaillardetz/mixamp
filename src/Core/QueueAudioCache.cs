using System.Net;

namespace Mixamp.Core;

public sealed record CachedAudio(Track? Track, byte[] Bytes, string ContentType);

// Playback-only lookahead. Nothing is written to the downloads library, and a
// foreground request never waits for a speculative transfer to finish.
public sealed class QueueAudioCache : IDisposable
{
    public const int Lookahead = 3;
    const int MaxBytes = 48 * 1024 * 1024;
    readonly object gate = new();
    readonly Dictionary<Key, CachedAudio> ready = [];
    readonly List<Key> pending = [];
    Key? active;
    CancellationTokenSource? transfer;
    Task? worker;
    bool disposed;

    // Bind bytes to the actual authenticated client, not just to the song ID.
    sealed record Key(Plex? Plex, Scope? Scope, Navidrome? Nav, string Id);

    static Key? Identify(Plex? plex, Scope scope, Navidrome? nav, string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.StartsWith("local-", StringComparison.Ordinal)) return null;
        if (id.StartsWith("nav:", StringComparison.Ordinal))
            return nav != null && id.StartsWith(nav.Prefix, StringComparison.Ordinal) ? new(null, null, nav, id) : null;
        return plex != null && scope.Library.Length != 0 ? new(plex, scope, null, id) : null;
    }

    public Task WarmAsync(Plex? plex, Scope scope, Navidrome? nav, IEnumerable<string> ids)
    {
        var next = ids.Take(Lookahead).Select(id => Identify(plex, scope, nav, id)).OfType<Key>().Distinct().ToArray();
        lock (gate)
        {
            if (disposed) return Task.CompletedTask;
            foreach (var key in ready.Keys.Except(next).ToArray()) ready.Remove(key);
            if (active != null && !next.Contains(active)) CancelActive();
            pending.Clear();
            foreach (var key in next)
                if (key != active && !ready.ContainsKey(key)) pending.Add(key);
            if (pending.Count != 0) worker ??= Task.Run(FillAsync);
            return worker ?? Task.CompletedTask;
        }
    }

    public CachedAudio? Take(Plex? plex, Scope scope, Navidrome? nav, string id)
    {
        if (Identify(plex, scope, nav, id) is not { } key) return null;
        lock (gate)
        {
            // Don't compete with a skip to a song that's still being fetched.
            if (key == active) CancelActive();
            pending.Remove(key);
            return ready.Remove(key, out var hit) ? hit : null;
        }
    }

    async Task FillAsync()
    {
        while (true)
        {
            Key key;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            lock (gate)
            {
                if (pending.Count == 0) { worker = null; return; }
                active = key = pending[0];
                pending.RemoveAt(0);
                transfer = timeout;
            }
            CachedAudio? audio = null;
            try { audio = await FetchAsync(key, timeout.Token); }
            catch (Exception) { /* A failed prediction must not interrupt playback or the next fetch. */ }
            lock (gate)
            {
                if (audio != null && !timeout.IsCancellationRequested) ready[key] = audio;
                active = null;
                transfer = null;
            }
        }
    }

    static async Task<CachedAudio?> FetchAsync(Key key, CancellationToken ct)
    {
        Track? track = null;
        HttpResponseMessage response;
        if (key.Nav != null)
            response = await key.Nav.Media(key.Id, false, null, false, ct);
        else
        {
            track = await key.Plex!.Fresh(key.Id, ct);
            if (track.LibraryId != key.Scope!.Library || track.Parts is not [var part] ||
                part.Key.Length == 0 || part.Size > MaxBytes) return null;
            response = await key.Plex.OpenAudio(part.Key, null, ct);
        }
        using (response)
        {
            var headers = response.Content.Headers;
            if (response.StatusCode != HttpStatusCode.OK || headers.ContentRange != null ||
                headers.ContentLength is not long size || size is <= 0 or > MaxBytes ||
                track?.Parts[0].Size is > 0 && track.Parts[0].Size != size) return null;
            var mime = headers.ContentType?.MediaType ?? "application/octet-stream";
            if (!mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) &&
                mime != "application/octet-stream") return null;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var bytes = new byte[(int)size];
            await stream.ReadExactlyAsync(bytes, ct);
            return new(track, bytes, mime);
        }
    }

    void CancelActive()
    {
        active = null;
        transfer?.Cancel();
    }

    public void Clear()
    {
        lock (gate)
        {
            ready.Clear();
            pending.Clear();
            CancelActive();
        }
    }

    public void Dispose()
    {
        lock (gate) disposed = true;
        Clear();
    }
}
