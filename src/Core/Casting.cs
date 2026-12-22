using System.Text.Json.Nodes;

namespace Mixamp.Core;

public sealed record CastChoice(string Id, string Name, string Provider = "Chromecast", bool Available = true);

public sealed record CastSong(string Id, string Title, string Artist, string Album, string Format,
    string AlbumId = "", string Length = "", string ArtistId = "", string AlbumArtistDisplay = "",
    double Duration = 0, int Number = 0, string Guid = "")
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Track? SourceTrack { get; private init; }

    public static CastSong From(Track t) => new(t.Id, t.Title, t.ArtistDisplay, t.Album,
        t.Parts.FirstOrDefault()?.Container ?? t.Format, t.AlbumId, t.Length, t.ArtistId,
        t.AlbumArtistDisplay, t.Duration / 1000d, t.Number, t.Guid) { SourceTrack = t };
}

public sealed record RemoteState(bool Available, bool CanPause, bool CanSeek, bool CanVolume,
    bool CanMute, bool CanNext, bool CanPrevious, int Volume, bool Muted, bool Shuffle,
    string Repeat, double Duration, string Artwork, bool Stalled = false, bool FlowPlayer = false);

// Keep only the playback fields we need, never raw provider data.
public readonly record struct AssistantEvent(string Name, string Id, string? State = null,
    double? Seconds = null, string? ItemId = null);

public interface IAssistantClient : IDisposable
{
    bool Connected { get; }
    string Status { get; }
    event Action<AssistantEvent>? Changed;
    Task<JsonNode?> Call(string command, object args, CancellationToken ct);
}

public interface ICastProvider
{
    string? DeviceName { get; }
    string? DeviceId { get; }
    bool Playing { get; }
    IReadOnlyList<CastSong> Songs { get; }
    int CurrentIndex { get; }
    CastSong? CurrentSong { get; }
    double Position { get; }
    Task<List<CastChoice>> Discover();
    Task Start(string deviceId, Plex api, Scope scope, IReadOnlyList<CastSong> songs,
        double startSeconds, int startIndex, CancellationToken ct);
    Task Control(string command, double value);
}

// Serialize destination changes, but let Stop and a newer selection cancel a slow handoff.
// The old provider remains the UI's source of truth until the new one confirms playback.
public class CastRouter : IDisposable
{
    readonly ICastProvider chromecast;
    public CastRouter(ICastProvider chromecast) => active = this.chromecast = chromecast;
    readonly object lifetime = new();
    readonly SemaphoreSlim gate = new(1);
    CancellationTokenSource? pending;
    volatile AssistantProvider? assistant;
    volatile ICastProvider active;
    bool disposed;

    public string? DeviceName => active.DeviceName;
    public string? DeviceId => active.DeviceId;
    public bool Playing => active.Playing;
    public IReadOnlyList<CastSong> Songs => active.Songs;
    public int CurrentIndex => active.CurrentIndex;
    public CastSong? CurrentSong => active.CurrentSong;
    public double Position => active.Position;
    public RemoteState? Remote => (active as AssistantProvider)?.Remote;
    public bool IsAssistant => Remote != null;
    public bool AssistantEnabled => assistant != null;
    public string AssistantStatus => assistant?.Status ?? "Disabled";

    public void ConfigureAssistant(string url, string token) =>
        SetAssistant(string.IsNullOrWhiteSpace(url) ? null : new AssistantClient(url, token), url);

    public void SetAssistant(IAssistantClient? client, string url = "")
    {
        lock (lifetime)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            pending?.Cancel();
            if (active == assistant) active = chromecast;
            assistant?.Dispose();
            assistant = client == null ? null : new AssistantProvider(client, url);
        }
    }

    public static async Task<int> TestAssistant(string url, string token)
    {
        using var provider = new AssistantProvider(new AssistantClient(url, token));
        return (await provider.Discover().ConfigureAwait(false)).Count;
    }

    public async Task<List<CastChoice>> Discover()
    {
        var ma = assistant;
        if (ma == null) return await chromecast.Discover().ConfigureAwait(false);
        var cast = chromecast.Discover();
        var music = ma.Discover();
        try { await Task.WhenAll(cast, music).ConfigureAwait(false); }
        catch when (cast.IsCompletedSuccessfully && cast.Result.Count > 0 ||
                    music.IsCompletedSuccessfully && music.Result.Count > 0) { /* independent providers */ }
        var choices = cast.IsCompletedSuccessfully ? cast.Result : [];
        if (music.IsCompletedSuccessfully && ma == assistant) choices.AddRange(music.Result);
        return choices;
    }

    public async Task Start(string deviceId, Plex api, Scope scope, IReadOnlyList<CastSong> songs,
        double startSeconds, int startIndex = 0)
    {
        if ((uint)startIndex >= songs.Count) throw new IOException("Choose a Plex track to cast.");
        using var handoff = new CancellationTokenSource();
        ICastProvider target;
        lock (lifetime)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            target = deviceId.StartsWith("ma:", StringComparison.Ordinal)
                ? assistant ?? throw new IOException("Enable Music Assistant first.") : chromecast;
            pending?.Cancel();
            pending = handoff;
        }
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var ct = handoff.Token;
            ct.ThrowIfCancellationRequested();
            var previous = active;
            await target.Start(deviceId, api, scope, songs, startSeconds, startIndex, ct).ConfigureAwait(false);
            lock (lifetime)
            {
                ct.ThrowIfCancellationRequested();
                active = target;
            }
            if (previous != target && previous.DeviceName != null)
            {
                try { await previous.Control("stop", 0).ConfigureAwait(false); }
                catch (Exception ex) when (previous is AssistantProvider && ex is IOException or TimeoutException)
                {
                    await previous.Control("disconnect", 0).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            lock (lifetime) if (pending == handoff) pending = null;
            gate.Release();
        }
    }

    public async Task Control(string command, double value = 0)
    {
        var source = active;
        var device = source.DeviceId;
        if (command is "stop" or "disconnect")
        {
            lock (lifetime) pending?.Cancel();
            // Don't queue a user's exit behind a slow play/pause confirmation.
            // The actual exit still runs under the gate, against the same route.
            if (source is AssistantProvider ma) ma.InterruptTransport(device);
        }
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (source != active || source.DeviceId != device) return;
            await source.Control(command == "disconnect" && source == chromecast ? "stop" : command, value)
                .ConfigureAwait(false);
            if (command is "stop" or "disconnect") active = chromecast;
        }
        finally { gate.Release(); }
    }

    public async Task Enqueue(Scope scope, IReadOnlyList<CastSong> songs, bool next)
    {
        var source = active;
        var device = source.DeviceId;
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (active != source || source.DeviceId != device || source is not AssistantProvider ma)
                throw new IOException("Choose a Music Assistant player first.");
            await ma.Enqueue(scope, songs, next).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public void Dispose()
    {
        lock (lifetime)
        {
            if (disposed) return;
            disposed = true;
            pending?.Cancel();
            assistant?.Dispose(); // The MA queue belongs to the server, not this process.
        }
        Task.Run(() => chromecast.Control("stop", 0)).GetAwaiter().GetResult();
    }
}
