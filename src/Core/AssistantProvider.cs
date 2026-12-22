using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Mixamp.Core;

// MA's player queue (including its index, not the track id) is authoritative. A snapshot
// only carries Plex identities for items that were actually resolved in this session.
public sealed class AssistantProvider : ICastProvider, IDisposable
{
    // A continuous stream may stop and reopen to emulate pause. Its output
    // can report "playing" throughout, even while the queue is parked.
    sealed record FlowSample(double Seconds, double? Updated, long Since, int? Parked = null,
        bool Repeated = false);

    sealed record Snapshot(string Id, string Name, Scope Scope, Dictionary<string,CastSong> Known,
        CastSong[] Songs, string[] ItemIds, int Index, RemoteState State, bool Playing,
        double Seconds, long Timestamp, bool Active, string? Output, double? QueueSeconds,
        long Resumed = 0, FlowSample? Flow = null, TaskCompletionSource? Refreshed = null,
        long PauseAck = 0)
    {
        public string? ItemId => (uint)Index < ItemIds.Length ? ItemIds[Index] : null;
        public double Position
        {
            get
            {
                var position = Seconds + (Playing ? Stopwatch.GetElapsedTime(Timestamp).TotalSeconds : 0);
                // A fresh report of the same position differs from a player
                // that only publishes occasional timing anchors.
                if (Playing && Flow is { Repeated: true }) position = Math.Min(position, Flow.Seconds + 1.25);
                return Math.Clamp(position, 0, State.Duration > 0 ? State.Duration : double.MaxValue);
            }
        }
    }

    readonly IAssistantClient client;
    readonly string? imageBase;
    readonly CancellationTokenSource lifetime = new();
    readonly SemaphoreSlim wake = new(0, 1);
    readonly SemaphoreSlim update = new(1);
    volatile Snapshot? current;
    sealed record TransportWait(string Id, bool Playing, TaskCompletionSource Confirmed, string? RestartItem);
    volatile TransportWait? pending;
    int reload;
    long lastTransport;

    public AssistantProvider(IAssistantClient client, string url = "")
    {
        this.client = client;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "")
        {
            string root = uri.AbsoluteUri.TrimEnd('/');
            imageBase = (root.EndsWith("/ws", StringComparison.Ordinal) ? root[..^3] : root) + "/imageproxy/";
        }
        client.Changed += Changed;
        _ = Watch(lifetime.Token);
    }

    public string Status => client.Status;
    public string? DeviceName => current?.Name;
    public string? DeviceId => current is {} s ? "ma:" + s.Id : null;
    public bool Playing => current?.Playing == true && client.Connected;
    public RemoteState? Remote => current is {} s && !client.Connected ? Offline(s.State) : current?.State;
    public IReadOnlyList<CastSong> Songs => current?.Songs ?? [];
    public int CurrentIndex => current?.Index ?? -1;
    public CastSong? CurrentSong => current is {} s && (uint)s.Index < s.Songs.Length ? s.Songs[s.Index] : null;
    public double Position => current is {} s ? client.Connected ? s.Position : s.Seconds : 0;

    static RemoteState Offline(RemoteState state) => state with {
        Available = false, CanPause = false, CanSeek = false, CanVolume = false,
        CanMute = false, CanNext = false, CanPrevious = false
    };

    static bool Flag(JsonNode node, string key) => node.Str(key) == "true";
    static bool Visible(JsonObject p) => p.Str("player_id") != "" && p.Str("enabled") != "false"
        && !Flag(p,"private") && !Flag(p,"hide_in_ui") && !Flag(p,"hidden")
        && p.Str("type") is not ("protocol" or "display" or "visualizer" or "source" or "light");
    static bool Feature(JsonObject p, string name) =>
        p["supported_features"] is JsonArray features && features.Any(f => f?.ToString() == name);
    static bool Available(JsonObject p) => Visible(p) && Flag(p,"available")
        && (p.Str("synced_to") == "" || p.Str("synced_to") == p.Str("player_id"))
        && (p.Str("active_group") == "" || p.Str("active_group") == p.Str("player_id"))
        && (Feature(p,"play_media") || p["output_protocols"] is JsonArray outputs &&
            outputs.OfType<JsonObject>().Any(o => o.Str("available") != "false"));
    static string Name(JsonObject p) => p.Str("display_name") is {Length: > 0} name ? name : p.Str("name");

    public async Task<List<CastChoice>> Discover()
    {
        var players = await client.Call("players/all", new { return_unavailable = true }, lifetime.Token)
            .ConfigureAwait(false) as JsonArray ?? throw new IOException("Music Assistant did not return players.");
        return players.OfType<JsonObject>().Where(Visible).DistinctBy(p => p.Str("player_id"))
            .Select(p => new CastChoice("ma:" + p.Str("player_id"), Name(p), "Music Assistant", Available(p)))
            .OrderBy(p => p.Name).ToList();
    }

    async Task<JsonObject> Player(string id, CancellationToken ct) =>
        await client.Call("players/get", new { player_id = id }, ct).ConfigureAwait(false) is JsonObject p &&
        p.Str("player_id") == id && Available(p) ? p :
        throw new IOException("This Music Assistant player is unavailable. Check its output or choose its group.");

    async Task<JsonObject> Queue(string id, CancellationToken ct) =>
        await client.Call("player_queues/get", new { queue_id = id }, ct).ConfigureAwait(false) is JsonObject q
        && q.Str("queue_id") == id ? q : throw new IOException("Music Assistant queue unavailable.");

    // Drop each page's JSON before fetching the next: a queue item may include
    // extensive media metadata, stream details and provider URLs.
    sealed record Row(string Id, CastSong Song, double Duration);
    async Task<List<Row>> Items(string id, int count, Dictionary<string,CastSong> known,
        CancellationToken ct, string[]? expected = null)
    {
        List<Row> items = [];
        while (items.Count < count)
        {
            var page = await client.Call("player_queues/items",
                new { queue_id = id, offset = items.Count, limit = 100 }, ct).ConfigureAwait(false);
            if (page is not JsonArray rows || rows.Count == 0 || rows.Count > count - items.Count)
                throw new IOException("Music Assistant queue changed. Try again.");
            foreach (var node in rows)
            {
                if (node is not JsonObject item || item.Str("queue_item_id") == "")
                    throw new IOException("Invalid Music Assistant queue item.");
                if (expected != null && !Uris(item).Contains(expected[items.Count]))
                    throw new IOException("Music Assistant did not load the selected tracks in order. Check Plex sync.");
                items.Add(new(item.Str("queue_item_id"), Song(item,known), Duration(item)));
            }
        }
        return items;
    }

    static IEnumerable<string> Uris(JsonObject item)
    {
        if (item["media_item"] is not JsonObject media) yield break;
        yield return media.Str("uri");
        if (media["provider_mappings"] is JsonArray mappings)
            foreach (var mapping in mappings.OfType<JsonObject>())
                yield return $"{mapping.Str("provider_instance")}://track/{mapping.Str("item_id")}";
    }

    static double Duration(JsonObject? item) => AssistantClient.Seconds(item?["duration"]) ??
        AssistantClient.Seconds((item?["media_item"] as JsonObject)?["duration"]) ?? 0;

    static CastSong Song(JsonObject item, Dictionary<string,CastSong> known)
    {
        foreach (var uri in Uris(item))
            if (known.TryGetValue(uri, out var song)) return song;
        var media = item["media_item"] as JsonObject;
        var artist = media?["artists"] is JsonArray artists ?
            string.Join(", ", artists.OfType<JsonObject>().Select(a => a.Str("name"))) : "";
        var duration = Duration(item);
        return new("", media?.Str("name") ?? item.Str("name"), artist,
            (media?["album"] as JsonObject)?.Str("name") ?? "", "",
            Length: Cue.Format((long)(duration * 1000)), Duration: duration);
    }

    Snapshot Read(JsonObject p, JsonObject q, Scope scope, Dictionary<string,CastSong> known,
        CastSong[] songs, string[] itemIds, Snapshot? prior = null)
    {
        int index = q["current_index"] == null ? -1 : (int)q.Num("current_index");
        var item = q["current_item"] as JsonObject;
        var duration = Duration(item);
        bool group = p.Str("type") == "group";
        bool volume = group && p["group_volume"] != null;
        bool mute = group && p["group_volume_muted"] != null;
        bool Control(string key, string feature) => p.Str(key) switch {
            "none" => false, "" => Feature(p, feature), _ => true
        };
        var repeat = q.Str("repeat_mode");
        // Only use MA's opaque image proxy id, never a provider's raw URL or image path.
        var proxy = (item?["image"] as JsonObject)?.Str("proxy_id");
        var artwork = imageBase != null && proxy is { Length: 64 } && proxy.All(char.IsAsciiHexDigit)
            ? imageBase + proxy + "?size=512" : "";
        // Seeking and track navigation are queue operations: MA can rebuild the
        // stream at an offset even if the hardware has no native seek command.
        var output = AssistantClient.PlayerState(p, q.Str("queue_id"));
        bool active = Flag(q,"active") && output != "other_source";
        var elapsed = AssistantClient.Seconds(q["elapsed_time"]);
        bool nativePause = Feature(p,"pause");
        // Opt in from this queue's current capabilities, not the provider
        // name. Missing feature data is not evidence that pause is absent.
        bool restartableFlow = active && duration > 0 && elapsed != null && Flag(q,"flow_mode")
            && p["supported_features"] is JsonArray && !nativePause;
        var state = new RemoteState(true, active && (duration > 0 || nativePause), active && duration > 0,
            volume || Control("volume_control","volume_set"), mute || Control("mute_control","volume_mute"),
            active && index >= 0 && (index + 1 < songs.Length || repeat == "all"), active && index >= 0,
            (int)p.Num(volume ? "group_volume" : "volume_level"), Flag(p,mute ? "group_volume_muted" : "volume_muted"),
            Flag(q,"shuffle_enabled"), repeat, duration, artwork, FlowPlayer: restartableFlow);
        if (prior?.ItemId != item?.Str("queue_item_id")) prior = null;
        var queueState = q.Str("state");
        var resumed = prior?.Resumed ?? 0;
        if (output == "playing" && prior?.Output is "paused" or "idle") resumed = Stopwatch.GetTimestamp();
        if (queueState == "playing" || output is "paused" or "idle") resumed = 0;
        // A voice pause can reach the queue before the speaker catches up.
        // Conversely, don't undo a new resume with its old paused queue.
        bool playing = active && (output switch {
            "paused" or "idle" => false,
            "playing" => queueState is not ("paused" or "idle") || !restartableFlow && RecentResume(resumed),
            _ => queueState == "playing"
        });
        var updated = AssistantClient.Seconds(q["elapsed_time_last_updated"]);
        double seconds = elapsed ?? prior?.Position ?? 0;
        if (prior != null && (queueState == "playing" && (!playing || prior.QueueSeconds == elapsed) ||
            playing && queueState is "paused" or "idle"))
            seconds = prior.Position; // stale playing anchor, including during a speaker pause
        else if (!state.FlowPlayer && playing && queueState == "playing" && elapsed != null && updated is > 0)
            seconds += Math.Clamp(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()/1000d - updated.Value, 0, 60);
        var next = new Snapshot(p.Str("player_id"), Name(p), scope, known, songs, itemIds, index, state, playing,
            seconds, Stopwatch.GetTimestamp(), active, output, elapsed, resumed);
        if (!restartableFlow || elapsed is not {} offset) return next;
        var resume = AssistantClient.Seconds(q["resume_pos"]);
        // A group without native pause can stop its stream while its members
        // keep reporting "playing". Preserve MA's saved position across those
        // echoes, just as we do after an explicit pause acknowledgement.
        if (queueState is "idle" or "paused" && resume is > 0 && Math.Abs(resume.Value - offset) < 1)
            return next with { Flow = new(offset, updated, next.Timestamp, (int)resume.Value) };
        return playing && queueState == "playing" ? ReadFlow(next, prior, offset, updated, resume) : next;
    }

    static Snapshot ReadFlow(Snapshot next, Snapshot? prior, double elapsed, double? updated, double? resume)
    {
        var sample = prior?.Flow is {} last && last.Seconds == elapsed
            ? last : new FlowSample(elapsed, updated, next.Timestamp);
        bool saved = resume.HasValue && Math.Abs(resume.Value - elapsed) < 1;
        // On these outputs PAUSE stops the stream and saves resume_pos.
        // Require both a successful command and the queue's saved offset.
        if (prior is { PauseAck: > 0 } && Stopwatch.GetElapsedTime(prior.PauseAck).TotalSeconds < 3)
        {
            if (saved && resume is {} point)
                return next with { Playing = false, Seconds = elapsed, Flow = sample with { Parked = (int)point } };
            next = next with { PauseAck = prior.PauseAck };
        }
        if (prior != null && (prior.Flow?.Parked != null || prior.State.Stalled))
        {
            // MA publishes the whole-second seek target before the stream
            // opens. Do not confirm a restart just because the target echoed.
            var target = prior.Flow?.Parked ?? (int)prior.Seconds;
            if (elapsed == prior.Seconds || elapsed == target)
                return next with { Playing = false, Seconds = prior.Seconds, Flow = prior.Flow,
                    State = next.State with { Stalled = prior.State.Stalled } };
        }
        // No local pause: voice commands or a broken stream can also leave
        // an unmoving offset. Distinguish this from a confirmed pause.
        if (elapsed > 0 && (saved && resume > 0 || updated > sample.Updated))
        {
            if (Stopwatch.GetElapsedTime(sample.Since).TotalSeconds >= 2)
                return next with { Playing = false, Seconds = elapsed, Flow = sample,
                    State = next.State with { Stalled = true } };
            sample = sample with { Repeated = true };
        }

        // Interpolate only between samples, using the local monotonic clock.
        // The MA server's wall clock can be tens of seconds off this computer.
        double position = elapsed;
        if (prior is { Playing: true, Flow: {} previous } && elapsed >= previous.Seconds)
            position = elapsed == previous.Seconds ? prior.Position : Math.Clamp(prior.Position, elapsed, elapsed + 1.25);
        return next with { Seconds = position, Flow = sample };
    }

    static bool RecentResume(long timestamp) => timestamp != 0 && Stopwatch.GetElapsedTime(timestamp).TotalSeconds < 1.5;

    static Dictionary<string,CastSong> Map(string[] uris, IReadOnlyList<CastSong> songs,
        Dictionary<string,CastSong>? prior = null)
    {
        var known = prior == null ? new Dictionary<string,CastSong>() : new(prior);
        for (int i = 0; i < uris.Length; i++) known[uris[i]] = songs[i];
        return known;
    }

    async Task Add(string id, string[] uris, bool next, CancellationToken ct)
    {
        var batches = uris.Chunk(100);
        // Every NEXT inserts at the same position.
        foreach (var media in next ? batches.Reverse() : batches)
            await client.Call("player_queues/play_media",
                new { queue_id = id, media, option = next ? "next" : "add" }, ct).ConfigureAwait(false);
    }

    public async Task Start(string deviceId, Plex api, Scope scope, IReadOnlyList<CastSong> songs,
        double startSeconds, int startIndex, CancellationToken cancellation)
    {
        using var handoff = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellation);
        var ct = handoff.Token;
        var id = deviceId[3..];
        var uris = await AssistantResolver.Resolve(client, scope, songs, ct).ConfigureAwait(false);
        await update.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.WhenAll(Player(id, ct), Queue(id, ct)).ConfigureAwait(false);
            // REPLACE starts index zero immediately. Stage without playing instead so
            // a duplicate selected by position doesn't briefly play the wrong song.
            await client.Call("player_queues/clear", new { queue_id = id }, ct).ConfigureAwait(false);
            await Add(id, uris, false, ct).ConfigureAwait(false);
            var known = Map(uris,songs);
            var items = await Items(id, uris.Length, known, ct, uris).ConfigureAwait(false);
            var ids = items.Select(i => i.Id).ToArray();
            if (ids.Distinct().Count() != ids.Length)
                throw new IOException("Music Assistant returned invalid queue item identifiers.");
            var seek = items[startIndex].Duration > startSeconds ? (int)Math.Max(0,startSeconds) : 0;
            try
            {
                using var command = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var response = client.Call("player_queues/play_index",
                    new { queue_id = id, index = ids[startIndex], seek_position = seek }, command.Token);
                // Observe failures even when a confirmed queue transition lets us leave
                // before the transport reply. Never resend a pending play_index.
                _ = response.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                // Fast replies keep the ordinary single confirmation read. A slow
                // stream-open acknowledgement must not delay a fresh exact match.
                if (!response.IsCompleted)
                    await Task.WhenAny(response, Task.Delay(100, ct)).ConfigureAwait(false);
                var timer = Stopwatch.StartNew();
                try
                {
                    while (timer.Elapsed < TimeSpan.FromSeconds(15))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (response.IsCompleted) await response.ConfigureAwait(false);
                        var q = await Queue(id, ct).ConfigureAwait(false);
                        var itemId = q["current_item"]?.Str("queue_item_id");
                        if (Flag(q,"active") && q.Str("state") == "playing" && itemId != null)
                        {
                            // MA may automatically skip a track that fails to load.
                            if (itemId != ids[startIndex] || q["current_index"] == null ||
                                q.Num("current_index") != startIndex)
                                throw new IOException("Music Assistant could not play the selected track.");
                            var player = await Player(id, ct).ConfigureAwait(false);
                            ct.ThrowIfCancellationRequested();
                            if (response.IsCompleted) await response.ConfigureAwait(false);
                            var next = Read(player, q, scope, known, songs.ToArray(), ids);
                            // Before an ACK, queue state alone is insufficient: the
                            // output may still be opening or playing another source.
                            if (client.Connected && next.Playing &&
                                (response.IsCompletedSuccessfully ||
                                    AssistantClient.PlayerState(player, id) == "playing"))
                            {
                                var previous = current;
                                current = next;
                                if (previous != null && previous.Id != id)
                                {
                                    using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                    cleanup.CancelAfter(TimeSpan.FromSeconds(2));
                                    try { await Stop(previous.Id, cleanup.Token).ConfigureAwait(false); }
                                    catch (Exception) when (!ct.IsCancellationRequested) { /* New player is already playing. */ }
                                }
                                Wake();
                                return;
                            }
                        }
                        await Task.Delay(250, ct).ConfigureAwait(false);
                    }
                    throw new IOException("Music Assistant did not confirm playback. Check the selected player.");
                }
                finally { command.Cancel(); }
            }
            catch
            {
                // Never stop an unrelated queue that another controller has since started.
                if (client.Connected && !lifetime.IsCancellationRequested)
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try
                    {
                        var q = await Queue(id,cleanup.Token).ConfigureAwait(false);
                        if (q["current_item"]?.Str("queue_item_id") is {} itemId && ids.Contains(itemId))
                            await Stop(id,cleanup.Token).ConfigureAwait(false);
                    }
                    catch { /* Keep the original handoff failure. */ }
                }
                throw;
            }
        }
        finally { update.Release(); }
    }

    public async Task Enqueue(Scope scope, IReadOnlyList<CastSong> songs, bool next)
    {
        var ct = lifetime.Token;
        if (current is not {} session || session.Scope != scope) throw new IOException("Choose the player again.");
        if (songs.Count == 0) throw new IOException("Select Plex tracks to add to the queue.");
        var uris = await AssistantResolver.Resolve(client, scope, songs, ct).ConfigureAwait(false);
        await update.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (current is not {} s || s.Id != session.Id || !s.State.Available)
                throw new IOException("The player changed or is unavailable.");
            await Add(s.Id, uris, next, ct).ConfigureAwait(false);
            var known = Map(uris, songs, s.Known);
            Replace(s.Id, latest => latest with { Known = known });
            Wake(true);
        }
        finally { update.Release(); }
    }

    Task Stop(string id, CancellationToken ct) => client.Call("player_queues/stop", new { queue_id = id }, ct);

    // Commands are serialized, but player events and readbacks must remain live
    // while a speaker is slow to acknowledge a command.
    void Replace(string id, Func<Snapshot, Snapshot> change)
    {
        while (current is {} before && before.Id == id)
            if (ReferenceEquals(Interlocked.CompareExchange(ref current, change(before), before), before)) return;
    }

    void ConfirmTransport()
    {
        if (pending is { RestartItem: null } wait && current is {} s && s.Id == wait.Id && s.State.Available
            && client.Connected && s.Playing == wait.Playing)
            wait.Confirmed.TrySetResult();
    }

    internal void InterruptTransport(string? device)
    {
        if (pending is {} wait && "ma:" + wait.Id == device)
            wait.Confirmed.TrySetCanceled();
    }

    // A speaker may report the new state well before the command reply. Once
    // the transition is confirmed, release the controls instead of queueing
    // subsequent clicks behind a missing acknowledgement. Never resend.
    async Task SetPlaying(Snapshot session, bool play, string path, object args, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(play && session.State.FlowPlayer ? 20 : 7));
        var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (session.Playing != play)
        {
            pending = new(session.Id, play, confirmed, play && session.State.FlowPlayer ? session.ItemId : null);
            if (Restarting(session))
                Replace(session.Id, latest => latest with { PauseAck = 0 }); // invalidate any in-flight read
        }
        try
        {
            var response = client.Call(path, args, deadline.Token);
            if (await Task.WhenAny(response, confirmed.Task).ConfigureAwait(false) == confirmed.Task)
                deadline.Cancel();
            await response.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (confirmed.Task.IsCanceled) throw;
            if (!confirmed.Task.IsCompleted)
                throw new TimeoutException("Music Assistant did not confirm playback. Check the player.");
        }
        finally { pending = null; }
    }

    public async Task Control(string command, double value)
    {
        var ct = lifetime.Token;
        TaskCompletionSource refreshed;
        await update.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (current is not {} s) return;
            var caps = s.State;
            var id = s.Id;
            if (command is "stop" or "disconnect")
            {
                if (command == "stop") await Stop(id, ct).ConfigureAwait(false);
                current = null;
                return;
            }
            if (!caps.Available) throw new IOException("Music Assistant player is unavailable.");
            if (caps.FlowPlayer && command == "toggle") command = s.Playing ? "pause" : "play";
            (string path, object args) request = command switch {
                // A toggle on a stalled queue would ask MA to pause again.
                // Only a user Play retries the stream, at its last real offset.
                "play" when (caps.Stalled || s.Flow?.Parked != null) && s.ItemId is {} itemId => ("player_queues/play_index",
                    new { queue_id = id, index = itemId, seek_position = s.Flow?.Parked ?? (int)s.Position }),
                // The cached snapshot may still reflect the last button press.
                // Let the queue owner choose pause vs resume from its live state.
                "toggle" when !s.Playing || caps.CanPause => ("player_queues/play_pause", new { queue_id = id }),
                "play" or "pause" or "next" or "previous" when command switch {
                    "pause" => caps.CanPause, "next" => caps.CanNext, "previous" => caps.CanPrevious, _ => true
                } => ($"player_queues/{command}", new { queue_id = id }),
                "volume" when caps.CanVolume => ("players/cmd/volume_set",
                    new { player_id = id, volume_level = Math.Clamp((int)value,0,100) }),
                "mute" when caps.CanMute => ("players/cmd/volume_mute", new { player_id = id, muted = value != 0 }),
                "seek" when caps.CanSeek => ("player_queues/seek",
                    new { queue_id = id, position = (int)Math.Clamp(value,0,caps.Duration) }),
                "shuffle" => ("player_queues/shuffle", new { queue_id = id, shuffle_enabled = value != 0 }),
                "repeat" => ("player_queues/repeat", new { queue_id = id,
                    repeat_mode = value switch { 1 => "one", 2 => "all", _ => "off" } }),
                "index" when (uint)value < s.ItemIds.Length => ("player_queues/play_index",
                    new { queue_id = id, index = s.ItemIds[(int)value] }),
                _ => throw new IOException("This Music Assistant player does not support that control.")
            };
            bool transport = command is "play" or "pause" or "toggle" or "next" or "previous" or "index" or "seek";
            if (transport)
            {
                Interlocked.Exchange(ref lastTransport, Stopwatch.GetTimestamp());
                if (command == "pause") Replace(id, latest => latest with { Resumed = 0 });
                Wake();
            }
            if (command is "pause" or "play")
                await SetPlaying(s, command == "play", request.path, request.args, ct).ConfigureAwait(false);
            else
                await client.Call(request.path, request.args, ct).ConfigureAwait(false);
            if (transport) Interlocked.Exchange(ref lastTransport, Stopwatch.GetTimestamp());
            if (command == "pause" && caps.FlowPlayer)
                Replace(id, latest => latest.ItemId == s.ItemId && latest.Playing
                    ? latest with { PauseAck = Stopwatch.GetTimestamp() } : latest);
            if (command is "play" or "pause" && current?.Playing == (command == "play"))
            {
                Wake();
                return; // An event/read already confirmed it. Don't wait for another round trip.
            }
            // Only a read started after this acknowledgement can confirm the new state.
            refreshed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Replace(id, latest => latest with {
                Refreshed = refreshed, QueueSeconds = command == "seek" ? null : latest.QueueSeconds
            });
            Wake(command == "shuffle");
        }
        finally { update.Release(); }
        // Let the UI render the confirmed state on the first response. A slow
        // read must not hold up subsequent buttons for the network timeout.
        try { await refreshed.Task.WaitAsync(TimeSpan.FromMilliseconds(300), ct).ConfigureAwait(false); }
        catch (TimeoutException) { /* Watch will publish the result asynchronously. */ }
    }

    void Wake(bool items = false)
    {
        if (items) Interlocked.Exchange(ref reload, 1);
        lock (wake) if (wake.CurrentCount == 0) wake.Release();
    }

    void Changed(AssistantEvent e)
    {
        if (current is not {} s || (e.Name is not ("connected" or "disconnected") && e.Id != s.Id)) return;
        if (Restarting(s) && e.Name is "queue_updated" or "queue_time_updated" or "player_updated") return;
        if (e.Name == "queue_time_updated")
        {
            if (s.State.FlowPlayer) { Wake(); return; }
            if (e.Seconds is {} seconds)
                Replace(e.Id, latest => !latest.Playing ? latest : latest with {
                    Seconds = seconds, Timestamp = Stopwatch.GetTimestamp(),
                    Flow = latest.Flow?.Seconds == seconds ? latest.Flow : null
                });
            return;
        }
        if (e.Name is "player_updated" or "queue_updated" && e.State is "playing" or "paused" or "idle")
        {
            Replace(e.Id, latest => ApplyPlayback(latest, e));
            ConfirmTransport();
        }
        Wake(e.Name is "queue_items_updated" or "connected");
    }

    // While a player opens a stream MA can temporarily clear flow_mode, echo the
    // seek target as playing and can even report the previous stream's clock.
    // Neither those events nor a concurrent read can confirm the new stream.
    bool Restarting(Snapshot s) => pending is { RestartItem: not null } wait &&
        wait.Id == s.Id && wait.RestartItem == s.ItemId;

    static Snapshot ApplyPlayback(Snapshot s, AssistantEvent e)
    {
        if (!s.Active || e.ItemId is {Length: > 0} && e.ItemId != s.ItemId) return s;
        bool player = e.Name == "player_updated";
        bool playing = e.State == "playing";
        if (!player && s.Output is "playing" or "paused" or "idle")
        {
            if (playing && !s.Playing || !playing && s.Playing && RecentResume(s.Resumed)) return s;
        }
        // A volume-only player update can repeat a stale "playing" report.
        if (player && e.State == s.Output) return s;
        if (s.State.FlowPlayer && playing) return s; // require a moving queue on readback
        if (playing == s.Playing && !player && (playing || e.Seconds == null)) return s;
        return s with {
            Playing = playing, Output = player ? e.State : s.Output,
            Flow = !playing && s.Flow?.Parked != null ? s.Flow : null,
            State = s.State with { Stalled = false },
            Seconds = e.Seconds ?? s.Position, QueueSeconds = e.Seconds ?? s.QueueSeconds,
            Timestamp = Stopwatch.GetTimestamp(),
            Resumed = playing && !s.Playing ? Stopwatch.GetTimestamp() : s.Resumed
        };
    }

    async Task Watch(CancellationToken ct)
    {
        bool retry = false;
        try
        {
            while (true)
            {
                // Some players update after the command result and omit an
                // event. Also bound the delay for missed external pauses.
                var recent = Stopwatch.GetElapsedTime(Interlocked.Read(ref lastTransport)).TotalSeconds < 3;
                var snapshot = current;
                await wake.WaitAsync(snapshot == null ? Timeout.Infinite : retry || recent ? 250 :
                    !snapshot.State.Available ? 5000 :
                    snapshot.State.FlowPlayer && snapshot.Playing ? 500 : 1250, ct).ConfigureAwait(false);
                if (current?.Refreshed == null) await Task.Delay(45, ct).ConfigureAwait(false);
                if (current is not {} s) continue;
                if (Restarting(s)) continue;
                // State reads can stall on a slow speaker, reconnect or large queue.
                // Never hold the command gate while waiting for those network calls.
                Snapshot next;
                bool refreshItems = Interlocked.Exchange(ref reload, 0) != 0;
                try
                {
                    var player = Player(s.Id, ct);
                    var queue = Queue(s.Id, ct);
                    await Task.WhenAll(player,queue).ConfigureAwait(false);
                    var p = player.Result;
                    var q = queue.Result;
                    var songs = s.Songs;
                    var ids = s.ItemIds;
                    int count = (int)q.Num("items");
                    int at = (int)q.Num("current_index");
                    if (refreshItems || songs.Length != count ||
                        (uint)at < ids.Length && q["current_item"]?.Str("queue_item_id") != ids[at])
                    {
                        var items = await Items(s.Id, count, s.Known, ct).ConfigureAwait(false);
                        songs = items.Select(i => i.Song).ToArray();
                        ids = items.Select(i => i.Id).ToArray();
                    }
                    next = Read(p,q,s.Scope,s.Known,songs,ids,s);
                    retry = false;
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    Interlocked.Exchange(ref reload, 1);
                    // The queue can change between fetching its length and its
                    // pages. Give it one quick reread before disabling controls.
                    if (client.Connected && s.State.Available && !retry)
                    {
                        retry = true;
                        continue;
                    }
                    retry = false;
                    next = s with { Playing = false, State = Offline(s.State), Refreshed = null };
                }
                if (ReferenceEquals(Interlocked.CompareExchange(ref current, next, s), s))
                {
                    ConfirmTransport();
                    s.Refreshed?.TrySetResult();
                }
                else if (current?.Id == s.Id) Wake(refreshItems);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        client.Changed -= Changed;
        lifetime.Cancel();
        client.Dispose();
        current = null;
    }
}
