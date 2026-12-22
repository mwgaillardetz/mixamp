using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mixamp.Core;

static class AssistantPlaybackChecks
{
    static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!ready()) await Task.Delay(25,timeout.Token);
    }

    public static async Task Run(Action<bool,string> check)
    {
        var receiver = new Receiver();
        using var router = new CastRouter(receiver);
        using var plex = new Plex(new Uri("https://plex.invalid"),"fixture");
        var scope = new Scope("user","server","2");
        var song = new CastSong("12","Song","Artist","Album","flac",Duration:180,Number:1);
        CastSong[] songs = [song, song with { Id = "13", Title = "Other" }, song];
        await GroupTransportChecks(check, plex, scope, songs);
        await HandoffChecks(check, plex, scope, songs);
        check(!router.AssistantEnabled && (await router.Discover()).Single().Provider == "Chromecast",
            "Music Assistant disabled by default; Chromecast discovery unchanged");
        await router.Start("cast",plex,scope,songs,4);
        var client = new Server();
        router.SetAssistant(client, "https://example.invalid/proxy/");
        var devices = await router.Discover();
        check(devices.Count == 4 && devices.Any(x => x.Id == "ma:group" && x.Available)
            && devices.Any(x => x.Name == "Offline" && !x.Available),
            "Discover players, output protocols, groups and availability; exclude internal and hidden players");
        try { await router.Start("ma:group",plex,scope,[song with { Id = "99", Title = "Missing" }],0); }
        catch (IOException) { }
        check(receiver.Playing && !client.Commands.Contains("player_queues/clear"),
            "Failed resolution leaves both previous destinations untouched");
        client.DelayNextLookup = true;
        var pending = router.Start("ma:speaker",plex,scope,songs,0);
        await client.LookupStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await router.Start("ma:group",plex,scope,songs,42,2);
        try { await pending; } catch (OperationCanceledException) { }
        check(pending.IsCanceled && client.Commands.Count(c => c == "player_queues/clear") == 1,
            "Superseded lookup cannot replace another player's queue");
        check(!receiver.Playing && router.Playing && router.CurrentIndex == 2 && router.Position is >= 42 and < 45
            && router.Songs.SequenceEqual(songs) && client.Items.Count == 3,
            "Confirmed handoff preserves order, duplicate occurrence and seek offset");
        check(router.Remote?.Artwork == "https://example.invalid/proxy/imageproxy/" + new string('a',64) + "?size=512",
            "Artwork uses only the configured proxy and opaque id");
        await router.Control("volume",37);
        check(router.Remote?.Volume == 37, "Acknowledged volume returns a refreshed slider value");
        await router.Control("mute",1);
        await router.Control("seek",11);
        await router.Control("pause");
        check(!router.Playing, "Pause response reflects the server instead of redrawing the old play state");
        await router.Control("shuffle",1);
        await router.Control("repeat",2);
        await Until(() => !router.Playing && router.Remote is { Volume:37, Muted:true, Shuffle:true, Repeat:"all" });
        check(router.Position == 11, "Queue and player controls reflect confirmed remote state");
        await router.Control("play");
        await router.Control("previous");
        check(router.CurrentIndex == 1, "Previous updates the active occurrence before returning");
        await router.Control("next");
        await router.Control("index",0);
        await Until(() => router.CurrentIndex == 0 && router.Playing);
        await router.Enqueue(scope,[songs[1]],true);
        await router.Enqueue(scope,[song],false);
        await Until(() => router.Songs.Count == 5);
        check(client.Options.SequenceEqual(["add","next","add"]), "Play Next and Add use the remote queue");
        client.External();
        await Until(() => router.CurrentSong?.Title == "External");
        check(router.CurrentSong?.Id == "" && router.Songs.Count == 1,
            "External queue replacement updates metadata without fabricating a local Plex identity");
        client.PlayerState = "playing";
        await router.Start("ma:speaker",plex,scope,songs,0);
        check(router.Remote?.CanPause == true,
            "A Music Assistant music queue can pause even without a native player pause feature");
        client.Notify("queue_time_updated","group",seconds:99);
        check(router.Position < 5, "Time updates from another speaker are ignored");
        client.Notify("queue_time_updated","speaker",seconds:34.25);
        check(router.Position is >= 34.25 and < 35, "A live time correction reanchors the playhead immediately");
        client.Notify("queue_updated","speaker","paused",12,"old-item");
        check(router.Playing, "A late pause for a different track cannot freeze this track");
        client.Seconds = 35;
        client.QueueState = "paused";
        client.Notify("queue_updated","speaker","paused",35,"id-0");
        check(!router.Playing && router.Position == 35,
            "A voice pause reported by the queue freezes the playhead despite stale playing output");
        client.Notify("player_updated","speaker","playing");
        client.Notify("queue_time_updated","speaker",seconds:50);
        await router.Control("repeat",1);
        check(router.Remote?.Repeat == "one" && !router.Playing && router.Position == 35,
            "Stale output and time updates do not restart a paused queue after readback");
        client.QueueState = null;
        client.Notify("queue_updated","speaker","playing");
        await Until(() => router.Playing);
        client.PlayerState = "paused"; // no event from the device
        await Until(() => !router.Playing).WaitAsync(TimeSpan.FromSeconds(2.5));
        double frozen = router.Position;
        await router.Control("repeat",0);
        check(!router.Playing && router.Position == frozen,
            "Missing pause events are recovered by readback and a stale queue cannot move the frozen position");
        client.PlayerState = "playing";
        client.Notify("player_updated","speaker","playing");
        await Until(() => router.Playing);
        client.DelayPause = true;
        var pause = router.Control("pause");
        await client.PauseStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            client.Notify("player_updated","group","paused");
            check(router.Playing, "A different player's pause cannot freeze the selected player");
            client.PlayerState = "paused";
            client.Notify("player_updated","speaker","paused");
            check(!router.Playing && !client.ReleasePause.Task.IsCompleted,
                "A player pause event takes effect before the delayed command response");
            await pause.WaitAsync(TimeSpan.FromSeconds(1));
            check(!router.Playing && client.Playing,
                "Confirmed pause releases the controls despite a delayed acknowledgement and stale playing queue");
        }
        finally { client.ReleasePause.SetResult(null); }
        client.PlayerState = "playing";
        client.QueueState = "paused";
        await router.Control("play");
        check(router.Playing, "Player resume restores the transport even while the queue still reports paused");
        client.Notify("queue_updated","speaker","paused");
        check(router.Playing, "A delayed queue pause event cannot undo a confirmed resume");
        client.Source = "other-source";
        client.Notify("player_updated","speaker");
        await Until(() => !router.Playing);
        check(router.Remote is {CanPause:false, CanSeek:false},
            "An external audio source is not mistaken for the selected Music Assistant queue");
        client.Source = null;
        client.QueueState = null;
        client.Notify("player_updated","speaker");
        await Until(() => router.Playing);
        client.PlayerState = "idle";
        client.Notify("player_updated","speaker");
        await Until(() => !router.Playing);
        check(router.Remote?.Available == true, "Stop-based pause leaves the player ready to resume");
        client.PlayerState = null;
        await router.Control("play");
        client.StallPlayerRead = true;
        client.Notify("player_updated","speaker");
        await client.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            client.Notify("player_updated","speaker","paused");
            check(!router.Playing, "Pause takes effect during a stalled state read");
            client.Notify("player_updated","speaker","playing");
            check(router.Playing, "Resume takes effect during a stalled state read");
            await router.Control("toggle").WaitAsync(TimeSpan.FromSeconds(1));
            check(client.Commands.Count(c => c == "player_queues/play_pause") == 1 && !client.Playing,
                "A slow player refresh does not block queue playback controls");
            await router.Control("toggle").WaitAsync(TimeSpan.FromSeconds(1));
            check(client.Playing, "Two rapid toggles use live server state, not a stale Mixamp snapshot");
        }
        finally { client.ReleaseRead.SetResult(); }
        client.FailItemsOnce = true;
        client.Notify("queue_items_updated","speaker");
        await client.RetryStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        check(router.Remote?.Available == true && router.Playing,
            "A racing queue page retries promptly without disabling transport controls");
        client.ResumeRetry.SetResult();
        client.Notify("player_removed","group");
        bool rejected = false;
        try { await router.Control("mute",1); } catch (IOException) { rejected = true; }
        check(rejected && router.DeviceId == "ma:speaker" && router.Remote?.CanMute == false,
            "Stale events ignored, unsupported player controls rejected");
        client.Unavailable = true;
        client.Notify("player_removed","speaker");
        await Until(() => router.Remote?.Available == false);
        client.Unavailable = false;
        client.Notify("player_added","speaker");
        await Until(() => router.Remote?.Available == true);
        check(router.DeviceId == "ma:speaker" && router.Playing, "Player loss and recovery keep the selected destination");
        // Home Assistant flow stream: both state fields say playing, while
        // the same fractional offset is repeatedly published near resume_pos.
        client.HomeAssistant = true;
        client.PlayerState = "playing";
        client.Seconds = 9.164339780807495;
        client.Notify("queue_updated","speaker","playing");
        int starts = client.Commands.Count(c => c == "player_queues/play_index");
        await Until(() => router.Remote?.Stalled == true);
        check(!router.Playing && router.Position == 9.164339780807495 &&
            client.Commands.Count(c => c == "player_queues/play_index") == starts,
            "Frozen Home Assistant flow stops the clock without automatically restarting audio");
        client.Notify("player_updated","speaker","playing");
        client.Notify("queue_updated","speaker","playing",9.164339780807495);
        await router.Control("play");
        check(client.Commands.Count(c => c == "player_queues/play_index") == starts + 1 &&
            client.LastIndex == "id-0" && client.LastOffset == 9 && !router.Playing && router.Remote?.Stalled == true,
            "Play retries the exact stalled item once; a rounded seek echo does not confirm playback");
        client.Seconds = 10.25;
        client.Notify("queue_time_updated","speaker",seconds:10.25);
        await Until(() => router.Playing && router.Remote?.Stalled == false);
        check(router.Position is >= 10.25 and < 12, "Advancing Home Assistant queue time restores playback");
        client.Provider = "unrelated_output--fixture";
        client.QueueState = "playing";
        client.Seconds = 34.22;
        client.ResumePosition = 0;
        client.ClockOffset = -29;
        client.Notify("queue_updated","speaker","playing");
        await Until(() => router.Position >= 34);
        check(router.Position < 36, "Flow handoff uses the queue offset, not the difference between server and desktop clocks");
        await router.Control("pause").WaitAsync(TimeSpan.FromSeconds(1));
        check(!router.Playing && router.Remote is {Stalled:false, FlowPlayer:true} && router.Position == 34.22,
            "An unrelated provider with explicit non-pause features and a finite flow item parks promptly despite playing states");
        client.Notify("queue_updated","speaker","playing",34.22);
        client.Notify("player_updated","speaker","playing");
        await router.Control("repeat",1);
        check(!router.Playing && router.Position == 34.22, "Repeated playing reports cannot overwrite a parked flow position");
        client.HoldRestart = true;
        var restart = router.Control("play");
        await client.RestartStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            // During a real HA restart MA briefly drops flow_mode, publishes
            // the seek target, and can even echo the previous stream clock.
            client.Notify("queue_updated","speaker","playing",34,"id-0");
            client.Notify("queue_time_updated","speaker",seconds:267);
            await Task.Delay(450);
            check(!restart.IsCompleted && !router.Playing && router.Position == 34.22,
                "An in-flight restart cannot be confirmed by a transient playing report or the old stream clock");
        }
        finally
        {
            client.HoldRestart = false;
            client.ReleaseRestart.TrySetResult(null);
        }
        await restart.WaitAsync(TimeSpan.FromSeconds(2));
        check(!router.Playing && router.Position == 34.22 && client.LastOffset == 34,
            "Flow restart waits at the saved offset during buffering");
        client.Seconds = 34.77;
        client.Notify("queue_time_updated","speaker",seconds:34.77);
        await Until(() => router.Playing);
        check(router.Position is >= 34.77 and < 36.1, "Playback resumes when the stream advances past its seek echo");
        client.MissingTimestamp = true;
        client.ResumePosition = 0;
        client.Seconds = 45;
        try
        {
            await router.Control("repeat",0);
            double sparsePosition = router.Position;
            await Until(() => router.Position > sparsePosition + 1.25);
            check(router.Playing && router.Remote is {FlowPlayer:true, Stalled:false},
                "Sparse flow reports with stable nonzero elapsed, no timestamp and no resume position keep advancing without stalling");
        }
        finally { client.MissingTimestamp = false; }
        client.NativePause = true;
        await router.Control("repeat",0);
        check(router.Remote?.FlowPlayer == false, "Native pause keeps a flow-mode player on regular transport");
        starts = client.Commands.Count(c => c == "player_queues/play_index");
        client.PlayerState = null;
        client.QueueState = null;
        await router.Control("pause");
        await router.Control("play");
        check(router.Playing && router.Remote?.FlowPlayer == false &&
            client.Commands.Count(c => c == "player_queues/play_index") == starts,
            "Native pause and resume do not force play_index even with flow_mode true");
        client.NativePause = false;
        client.MissingFeatures = true;
        await router.Control("repeat",1);
        check(router.Remote?.FlowPlayer == false, "Missing supported_features does not opt into specialized flow transport");
        client.MissingFeatures = false;
        client.HomeAssistant = false;
        await router.Control("repeat",0);
        check(router.Remote?.FlowPlayer == false, "An explicit non-pause player without flow_mode uses regular transport");
        client.HomeAssistant = true;
        client.MissingElapsed = true;
        await router.Control("repeat",1);
        check(router.Remote?.FlowPlayer == false, "Flow mode without elapsed telemetry does not opt into specialized transport");
        client.MissingElapsed = false;
        client.UnknownDuration = true;
        try
        {
            await router.Control("repeat",0);
            check(router.Remote is {CanSeek:false, CanPause:false, FlowPlayer:false},
                "Unknown-duration flow with elapsed telemetry and no native pause cannot seek or pause and uses regular transport");
        }
        finally { client.UnknownDuration = false; }
        client.Provider = null;
        client.QueueState = null;
        client.HomeAssistant = false;
        client.PlayerState = null;
        var stops = client.Commands.Count(x => x == "player_queues/stop");
        await router.Control("disconnect");
        check(router.DeviceName == null && client.Commands.Count(x => x == "player_queues/stop") == stops,
            "Disconnect returns to local control without stopping the server");
        await router.Start("ma:group",plex,scope,songs,0);
        await router.Start("cast",plex,scope,songs,0);
        check(receiver.Playing && !router.IsAssistant && client.Commands.Last() == "player_queues/stop",
            "Switching back to Chromecast stops the previous Music Assistant queue");
        await router.Control("stop");
        check(router.DeviceName == null, "Stop returns to local playback");
        client.SkipSelected = true;
        bool failed = false;
        try { await router.Start("ma:group",plex,scope,songs,0); }
        catch (IOException) { failed = true; }
        check(failed && router.DeviceName == null && client.Commands.Last() == "player_queues/stop",
            "Server skipping an unplayable selection cannot complete a handoff");
        client.SkipSelected = false;
        var playlist = Enumerable.Range(0,205).Select(i => songs[i % songs.Length]).ToArray();
        await router.Start("ma:group",plex,scope,playlist,0,201);
        check(router.CurrentIndex == 201 && router.Songs.SequenceEqual(playlist) && client.Items.Count == 205,
            "Large playlist spans multiple bounded uploads and queue pages without changing index or order");
        router.Dispose();
        check(client.Disposed && client.Commands.Last() != "player_queues/stop", "App exit leaves Music Assistant playing");
    }

    static async Task HandoffChecks(Action<bool,string> check, Plex plex, Scope scope, CastSong[] songs)
    {
        var parallel = new Server { StallPlayerRead = true };
        using (var provider = new AssistantProvider(parallel))
        {
            var start = provider.Start("ma:speaker", plex, scope, songs, 0, 2, CancellationToken.None);
            await parallel.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await parallel.QueueRead.Task.WaitAsync(TimeSpan.FromSeconds(2));
            check(!start.IsCompleted && !parallel.Commands.Contains("player_queues/clear"),
                "Independent queue validation runs during blocked player validation without mutating the queue");
            parallel.ReleaseRead.SetResult();
            await start.WaitAsync(TimeSpan.FromSeconds(2));
            check(await parallel.ConfirmationReads.Task.WaitAsync(TimeSpan.FromSeconds(2)) == 2,
                "Fast play_index acknowledgement requires only preflight and confirmation queue reads");
        }
        var delayed = new Server { HoldStart = true, PlayerState = "playing" };
        using (var provider = new AssistantProvider(delayed))
        {
            await provider.Start("ma:speaker", plex, scope, songs, 17, 2, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2));
            check(provider.Playing && provider.CurrentIndex == 2 && provider.Position is >= 17 and < 19
                && delayed.LastIndex == "id-2" && !delayed.StartReply.Task.IsCompleted
                && delayed.Commands.Count(x => x == "player_queues/play_index") == 1,
                "Fresh exact duplicate occurrence confirms start before a blocked play_index reply without resending");
        }
        foreach (var mismatch in new[] { "idle", "source" })
        {
            var server = new Server { HoldStart = true, StartMismatch = mismatch, PlayerState = "playing" };
            using var provider = new AssistantProvider(server);
            var start = provider.Start("ma:speaker", plex, scope, songs, 0, 2, CancellationToken.None);
            await server.ConfirmationReads.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.WhenAny(start, server.NextConfirmationRead.Task).WaitAsync(TimeSpan.FromSeconds(2));
            check(!start.IsCompleted && provider.DeviceId == null,
                $"Exact queue match with {mismatch} output cannot confirm a pending start");
            server.StartMismatch = null;
            await start.WaitAsync(TimeSpan.FromSeconds(2));
            check(provider.Playing && !server.StartReply.Task.IsCompleted,
                $"Transient {mismatch} output waits for a fresh playing player without resending");
        }
        foreach (var mismatch in new[] { "item", "index", "missing_index", "error", "cancel" })
        {
            var server = new Server { HoldStart = true, StartMismatch = mismatch };
            using var provider = new AssistantProvider(server);
            using var cancellation = new CancellationTokenSource();
            var start = provider.Start("ma:speaker", plex, scope, songs, 0,
                mismatch == "missing_index" ? 0 : 2, cancellation.Token);
            await server.StartIssued.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (mismatch == "cancel")
            {
                await server.PostStartRead.Task.WaitAsync(TimeSpan.FromSeconds(2));
                cancellation.Cancel();
            }
            bool rejected = false;
            try { await start.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (IOException) { rejected = mismatch != "cancel"; }
            catch (OperationCanceledException) { rejected = mismatch == "cancel"; }
            check(rejected && provider.DeviceId == null &&
                server.Commands.Count(x => x == "player_queues/play_index") == 1,
                $"Blocked start fails closed for {mismatch} without committing or duplicating playback");
        }
    }

    static async Task GroupTransportChecks(Action<bool,string> check, Plex plex, Scope scope, CastSong[] songs)
    {
        using var router = new CastRouter(new Receiver());
        var client = new Server { HomeAssistant = true, Provider = "universal_group", PlayerState = "playing" };
        router.SetAssistant(client);
        await router.Start("ma:group",plex,scope,songs,0);
        // Observed on a Universal Group whose two members retained stale playback states.
        client.PlayerState = client.QueueState = "idle";
        client.Seconds = 25.19;
        client.ResumePosition = 25;
        await router.Control("repeat",0);
        check(!router.Playing && router.Position == 25.19 && router.Remote is { FlowPlayer: true, Available: true },
            "An idle group keeps the server's saved queue position and remains controllable");
        client.PlayerState = "playing";
        await router.Control("repeat",0);
        check(!router.Playing && router.Position == 25.19,
            "A stale playing output cannot override the idle flow queue");
        client.QueueState = "playing";
        await router.Control("repeat",0);
        check(!router.Playing && router.Position == 25.19,
            "A repeated playing state at the saved offset does not restart the group clock");
        client.QueueState = null;
        await router.Control("play");
        check(client.LastOffset == 25 && !router.Playing, "Play resumes the saved group item without trusting its seek echo");
        client.Seconds = 26.5;
        client.Notify("queue_time_updated","group",seconds:26.5);
        await Until(() => router.Playing);
        await router.Control("pause");
        client.HoldRestart = true;
        var resume = router.Control("play");
        await client.RestartStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            await router.Control("stop").WaitAsync(TimeSpan.FromSeconds(2));
            try { await resume; } catch (OperationCanceledException) { }
            check(resume.IsCanceled && router.DeviceId == null &&
                client.Commands.Count(x => x == "player_queues/stop") == 1,
                "Stop releases a group even while its stream restart is waiting for acknowledgement");
        }
        finally { client.ReleaseRestart.TrySetResult(null); }

        foreach (var exit in new[] {"stop","disconnect"})
        {
            using var slow = new CastRouter(new Receiver());
            var server = new Server { DelayPause = true };
            slow.SetAssistant(server);
            await slow.Start("ma:group",plex,scope,songs,0);
            var pause = slow.Control("pause");
            await server.PauseStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            try
            {
                await slow.Control(exit).WaitAsync(TimeSpan.FromSeconds(2));
                try { await pause; } catch (OperationCanceledException) { }
                check(pause.IsCanceled && slow.DeviceName == null &&
                    server.Commands.Count(x => x == "player_queues/stop") == (exit == "stop" ? 1 : 0),
                    $"{exit} interrupts a blocked pause without replaying it or stopping an unrelated queue");
            }
            finally { server.ReleasePause.TrySetResult(null); }
        }
    }

    sealed class Receiver : ICastProvider
    {
        public string? DeviceId { get; private set; }
        public string? DeviceName => DeviceId;
        public bool Playing => DeviceId != null;
        public IReadOnlyList<CastSong> Songs { get; private set; } = [];
        public int CurrentIndex => 0;
        public CastSong? CurrentSong => Songs.FirstOrDefault();
        public double Position => 0;
        public Task<List<CastChoice>> Discover() => Task.FromResult<List<CastChoice>>([new("cast","Cast")]);
        public Task Start(string deviceId, Plex api, Scope scope, IReadOnlyList<CastSong> songs,
            double startSeconds, int startIndex, CancellationToken ct)
        {
            DeviceId = deviceId;
            Songs = songs;
            return Task.CompletedTask;
        }
        public Task Control(string command, double value)
        {
            if (command == "stop") DeviceId = null;
            return Task.CompletedTask;
        }
    }

    sealed class Server : IAssistantClient
    {
        public bool Connected => !Disposed;
        public bool Disposed { get; private set; }
        public string Status => "Connected";
        public event Action<AssistantEvent>? Changed;
        public readonly ConcurrentQueue<string> Commands = new();
        public readonly List<string> Items = [];
        public readonly List<string> Options = [];
        public bool SkipSelected;
        public bool HoldStart;
        public string? StartMismatch;
        public readonly TaskCompletionSource StartIssued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource QueueRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource PostStartRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<int> ConfirmationReads = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource NextConfirmationRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<JsonNode?> StartReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Unavailable;
        public bool DelayNextLookup;
        public volatile string? PlayerState;
        public volatile string? QueueState, Source;
        public bool DelayPause;
        public readonly TaskCompletionSource PauseStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<JsonNode?> ReleasePause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool StallPlayerRead;
        public volatile bool FailItemsOnce;
        public readonly TaskCompletionSource RetryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ResumeRetry = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool retry;
        public bool Playing => playing;
        public readonly TaskCompletionSource ReadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ReleaseRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource LookupStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int at, volume;
        double seconds;
        public double Seconds { set { lock (Items) seconds = value; } }
        public volatile bool HomeAssistant;
        public volatile string? Provider;
        public volatile bool NativePause, MissingFeatures, MissingElapsed;
        public volatile bool MissingTimestamp, UnknownDuration;
        public volatile int ResumePosition = 9, ClockOffset = 28;
        public volatile bool HoldRestart;
        public readonly TaskCompletionSource RestartStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<JsonNode?> ReleaseRestart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? LastIndex;
        public int LastOffset;
        bool muted, shuffle, playing;
        string repeat = "off";

        public void Notify(string name, string id, string? state = null, double? seconds = null, string? itemId = null)
            => Changed?.Invoke(new(name,id,state,seconds,itemId));
        public void External()
        {
            lock (Items) { Items.Clear(); Items.Add("library://track/50"); at = 0; }
            Notify("queue_items_updated","group");
        }
        object Player(string id)
        {
            var player = JsonSerializer.SerializeToNode(new {
                provider = Provider ?? (HomeAssistant ? "hass_players--test" : "test"),
                playback_state = StartIssued.Task.IsCompleted && StartMismatch == "idle" ? "idle" : PlayerState,
                active_source = StartIssued.Task.IsCompleted && StartMismatch == "source" ? "other-source" : Source ?? id,
                player_id = id, available = !Unavailable && id != "offline", name = id == "offline" ? "Offline" : id,
                type = id == "group" ? "group" : id == "internal" ? "protocol" : "player",
                hide_in_ui = id == "hidden", enabled = id != "disabled",
                supported_features = id == "group" && !HomeAssistant ? new[] {"play_media","pause","volume_set","volume_mute"} :
                    NativePause ? new[] {"play_media","pause"} : new[] {"play_media"},
                output_protocols = new[] { new { available = true } }, volume_level = volume, volume_muted = muted
            })!.AsObject();
            if (MissingFeatures) player.Remove("supported_features");
            return player;
        }
        object Item(string uri, int i) => new {
            queue_item_id = "id-" + i, media_item = new { uri, name = "External" },
            duration = UnknownDuration ? (int?)null : 180,
            image = new { proxy_id = new string('a',64), path = "not-for-display" }
        };
        static object? Track(string key) => key.EndsWith("/99") ? null : new {
            name = key.EndsWith("/12") ? "Song" : "Other", album = new { name = "Album" },
            artists = new[] { new { name = "Artist" } }, duration = 180, track_number = 1,
            provider_mappings = new[] { new { provider_domain = "plex", provider_instance = "plex--unit",
                item_id = key, url = "https://plex.invalid/#!/server/server/details?key=" + key } }
        };
        public Task<JsonNode?> Call(string command, object args, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Commands.Enqueue(command);
            var a = JsonSerializer.SerializeToNode(args)!;
            lock (Items)
            {
                object? result = null;
                switch (command)
                {
                    case "providers":
                        if (DelayNextLookup)
                        {
                            DelayNextLookup = false;
                            LookupStarted.SetResult();
                            return WaitForCancellation(ct);
                        }
                        result = new[] { new { domain = "plex", instance_id = "plex--unit", available = true } }; break;
                    case "music/get_library_item": result = Track(a.Str("item_id")); break;
                    case "music/search": result = new { tracks = new[] { Track("/library/metadata/12"), Track("/library/metadata/13") } }; break;
                    case "players/all": result = new[] {"group","speaker","hidden","internal","disabled","offline"}.Select(Player).ToArray(); break;
                    case "players/get":
                        if (StartIssued.Task.IsCompleted)
                            ConfirmationReads.TrySetResult(Commands.Count(x => x == "player_queues/get"));
                        if (StallPlayerRead)
                        {
                            StallPlayerRead = false;
                            ReadStarted.SetResult();
                            return DelayedPlayer(a.Str("player_id"),ct);
                        }
                        result = Player(a.Str("player_id")); break;
                    case "players/cmd/volume_set": volume = (int)a.Num("volume_level"); break;
                    case "players/cmd/volume_mute": muted = a["muted"]!.GetValue<bool>(); break;
                    case "player_queues/clear": Items.Clear(); at = 0; break;
                    case "player_queues/play_media":
                        var option = a.Str("option");
                        Options.Add(option);
                        Items.InsertRange(option == "next" ? at + 1 : Items.Count, a["media"]!.Deserialize<string[]>()!);
                        break;
                    case "player_queues/items":
                        if (FailItemsOnce)
                        {
                            FailItemsOnce = false;
                            retry = true;
                            return Task.FromResult<JsonNode?>(new JsonArray());
                        }
                        result = Items.Select(Item).Skip((int)a.Num("offset")).Take((int)a.Num("limit")).ToArray();
                        if (retry)
                        {
                            retry = false;
                            RetryStarted.SetResult();
                            return DelayedItems(JsonSerializer.SerializeToNode(result), ct);
                        }
                        break;
                    case "player_queues/get":
                        QueueRead.TrySetResult();
                        if (ConfirmationReads.Task.IsCompleted) NextConfirmationRead.TrySetResult();
                        if (StartIssued.Task.IsCompleted) PostStartRead.TrySetResult();
                        result = new {
                        queue_id = a.Str("queue_id"), active = true,
                        state = StartMismatch == "cancel" ? "paused" : QueueState ?? (playing ? "playing" : "paused"),
                        flow_mode = HomeAssistant && !HoldRestart, resume_pos = HomeAssistant ? ResumePosition : 0,
                        elapsed_time_last_updated = HomeAssistant ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() + ClockOffset : 0,
                        elapsed_time = seconds, current_index = StartMismatch == "missing_index" ? (int?)null :
                            StartMismatch == "index" ? 0 : at, items = Items.Count,
                        current_item = Items.Count > 0 ? Item(Items[at], StartMismatch == "item" ? 0 : at) : null,
                        shuffle_enabled = shuffle, repeat_mode = repeat
                    }; break;
                    case "player_queues/play_index":
                        if (HomeAssistant) ResumePosition = 0;
                        LastIndex = a.Str("index");
                        at = SkipSelected ? 1 : int.Parse(LastIndex[3..]);
                        seconds = LastOffset = (int)a.Num("seek_position"); playing = true;
                        StartIssued.TrySetResult();
                        if (HoldStart)
                            return StartMismatch == "error"
                                ? Task.FromException<JsonNode?>(new IOException("Rejected play_index"))
                                : StartReply.Task.WaitAsync(ct);
                        if (HoldRestart)
                        {
                            RestartStarted.TrySetResult();
                            return ReleaseRestart.Task.WaitAsync(ct);
                        }
                        break;
                    case "player_queues/play": playing = true; break;
                    case "player_queues/play_pause": playing = !playing; break;
                    case "player_queues/pause":
                        if (HomeAssistant) ResumePosition = (int)seconds;
                        if (DelayPause)
                        {
                            DelayPause = false;
                            PauseStarted.SetResult();
                            return ReleasePause.Task.WaitAsync(ct);
                        }
                        playing = false; break;
                    case "player_queues/previous": at--; break;
                    case "player_queues/next": at++; break;
                    case "player_queues/seek": seconds = (int)a.Num("position"); break;
                    case "player_queues/shuffle": shuffle = a["shuffle_enabled"]!.GetValue<bool>(); break;
                    case "player_queues/repeat": repeat = a.Str("repeat_mode"); break;
                    case "player_queues/stop": break;
                    default: throw new Exception("Unexpected command: " + command);
                }
                var response = JsonSerializer.SerializeToNode(result);
                if (command == "player_queues/get" && MissingElapsed)
                    response!.AsObject().Remove("elapsed_time");
                if (command == "player_queues/get" && MissingTimestamp)
                    response!.AsObject().Remove("elapsed_time_last_updated");
                return Task.FromResult(response);
            }
        }
        async Task<JsonNode?> DelayedPlayer(string id, CancellationToken ct)
        {
            await ReleaseRead.Task.WaitAsync(ct);
            return JsonSerializer.SerializeToNode(Player(id));
        }
        async Task<JsonNode?> DelayedItems(JsonNode? items, CancellationToken ct)
        {
            await ResumeRetry.Task.WaitAsync(ct);
            return items;
        }
        static async Task<JsonNode?> WaitForCancellation(CancellationToken ct)
        {
            await Task.Delay(TimeSpan.FromSeconds(4),ct);
            throw new TimeoutException("Superseded handoff did not cancel.");
        }
        public void Dispose() => Disposed = true;
    }
}
