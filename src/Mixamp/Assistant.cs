using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Input;

namespace Mixamp;

public partial class MainWindow
{
    void ConfigureCastMenu(MenuItem menu, MenuItem repeat, Func<string, MenuItem> action)
    {
        var original = menu.Items.Cast<MenuItem>().ToArray();
        var icon = (TextBlock)menu.Header;
        int request = 0;
        void Indicator()
        {
            string label = vm.CastName == null ? "Cast to a device" :
                (vm.SpeakerAvailable ? "Casting to " : "Unavailable: ") + vm.CastName;
            menu.ToolTip = label;
            System.Windows.Automation.AutomationProperties.SetName(menu,label);
            if (vm.CastName != null) icon.SetResourceReference(TextBlock.ForegroundProperty,"Accent");
            else icon.ClearValue(TextBlock.ForegroundProperty);
            repeat.Visibility = vm.OnAssistant ? Visibility.Collapsed : Visibility.Visible;
        }
        MenuItem Label(string text) => new() { Header = text.Replace("_","__"), IsEnabled = false };
        void Reset()
        {
            request++;
            menu.Items.Clear();
            if (vm.AssistantEnabled) menu.Items.Add(Label("Looking for players…"));
            else foreach (var item in original) menu.Items.Add(item);
            Indicator();
        }
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.AssistantEnabled)) Reset();
            if (e.PropertyName == nameof(vm.CastDevice)) Indicator();
        };
        Reset();
        menu.SubmenuClosed += (_, e) => { if (e.OriginalSource == menu) request++; };
        menu.SubmenuOpened += async (_, e) =>
        {
            if (e.OriginalSource != menu || !vm.AssistantEnabled) return;
            int current = ++request;
            int version = vm.RouteVersion;
            var loading = Label("Looking for players…");
            menu.Items.Add(loading);
            while (menu.Items.Count > 1) menu.Items.RemoveAt(0);
            if (vm.CastName is { } name)
            {
                menu.Items.Insert(0,Label((vm.SpeakerAvailable ? "Connected to " : "Unavailable: ") + name));
                void Add(string command, bool tick = false)
                {
                    var entry = action(command);
                    entry.IsChecked = tick;
                    entry.ToolTip = command switch
                    {
                        "Disconnect" => "Leave playback running on the player.",
                        "Play on this computer" => vm.CanReturn ? "Move playback here at the current position."
                            : "Choose an available Plex track to move playback here.",
                        "Stop casting" => "Stop playback on the player and disconnect.",
                        _ => null
                    };
                    ToolTipService.SetShowOnDisabled(entry,true);
                    menu.Items.Insert(menu.Items.Count-1,entry);
                }
                Add(vm.Playing ? "Pause on speaker" : "Resume on speaker");
                Add("Previous on speaker");
                Add("Next on speaker");
                if (vm.OnAssistant)
                {
                    Add(vm.Muted ? "Unmute" : "Mute");
                    Add("Shuffle",vm.IsShuffleEnabled);
                    foreach (var mode in new[] {"off","one","all"}) Add("Repeat "+mode, vm.SpeakerRepeat == mode);
                    menu.Items.Insert(menu.Items.Count-1,new Separator());
                    Add("Play on this computer");
                    Add("Disconnect");
                }
                Add("Stop casting");
                menu.Items.Insert(menu.Items.Count-1,new Separator());
            }
            if (!vm.CanCast && vm.CastName == null)
                menu.Items.Insert(0,Label("Choose a Plex track to cast."));
            try
            {
                var choices = await vm.DiscoverPlayers();
                if (request != current || !menu.IsSubmenuOpen) return;
                if (version != vm.RouteVersion) { loading.Header = "Playback changed. Reopen Cast."; return; }
                foreach (var provider in new[] {"Chromecast","Music Assistant"})
                {
                    var players = choices.Where(c => c.Provider == provider).ToArray();
                    var heading = Label(provider);
                    heading.FontWeight = FontWeights.Bold;
                    menu.Items.Add(heading);
                    if (players.Length == 0)
                        menu.Items.Add(Label(provider=="Music Assistant" && vm.AssistantStatus!="Connected"
                            ? vm.AssistantStatus : "No devices found"));
                    foreach (var player in players)
                    {
                        var entry = new MenuItem
                        {
                            Header = player.Name.Replace("_","__"),
                            InputGestureText = player.Available ? "" : "Unavailable",
                            IsChecked = vm.CastDevice == player.Id,
                            IsEnabled = player.Available && vm.CanCast && vm.CastDevice != player.Id
                        };
                        entry.Click += async (_, _) =>
                        {
                            if (version != vm.RouteVersion || !vm.CanCast) return;
                            try { await vm.CastTo(player); }
                            catch (OperationCanceledException) { }
                            catch (Exception ex) { vm.Status = Session.Message(ex); }
                        };
                        menu.Items.Add(entry);
                    }
                }
                menu.Items.Remove(loading);
            }
            catch (UnauthorizedAccessException)
            {
                if (request == current) loading.Header = "Check the Music Assistant token in Settings.";
            }
            catch (Exception ex)
            {
                if (request == current) loading.Header = Session.Message(ex);
            }
        };
    }
}

sealed partial class Session
{
    const string AssistantKey = "musicAssistantLogin";
    internal sealed record AssistantLogin(string Url, string Token);
    AssistantLogin? assistantLogin;
    internal bool HasAssistantLogin => !string.IsNullOrEmpty(Store.Get("installation", AssistantKey));
    internal string AssistantUrl => assistantLogin?.Url ?? "";
    internal bool AssistantEnabled => cast.AssistantEnabled;
    internal bool OnAssistant => cast.IsAssistant;
    internal string? CastDevice => cast.DeviceId;
    internal string? CastName => cast.DeviceName;
    internal string AssistantStatus => cast.AssistantStatus;
    internal Task<List<CastChoice>> DiscoverPlayers() => cast.Discover();
    internal bool ChangingPlayer { get; private set; }
    internal int RouteVersion { get; private set; }

    void RestoreAssistant()
    {
        if (!HasAssistantLogin) return;
        try
        {
            var data = ProtectedData.Unprotect(Convert.FromBase64String(Store.Get("installation", AssistantKey)!),
                null, DataProtectionScope.CurrentUser);
            try
            {
                if (JsonSerializer.Deserialize<AssistantLogin>(data) is { Url.Length: > 0, Token.Length: > 0 } saved)
                {
                    cast.ConfigureAssistant(saved.Url, saved.Token);
                    assistantLogin = saved;
                }
            }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        catch (Exception) { Status = "Reconnect Music Assistant in Settings."; }
    }

    internal AssistantLogin AssistantCredentials(string url, string token)
    {
        if (!Uri.TryCreate(url,UriKind.Absolute,out var uri) || uri.Scheme is not ("http" or "https" or "ws" or "wss") ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new IOException("Enter the Music Assistant server URL without credentials, a query or a fragment.");
        if (token.Length == 0 && assistantLogin?.Url == url) return assistantLogin;
        if (token.Length == 0) throw new IOException("Enter an access token for this server.");
        return new(url, token);
    }

    internal void SaveAssistantLogin(AssistantLogin? login)
    {
        if (ChangingPlayer) throw new IOException("Wait for the player to connect, then try again.");
        if (login != null && login == assistantLogin) return;
        string encoded = "";
        if (login != null)
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(login);
            try { encoded = Convert.ToBase64String(ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser)); }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        Store.Set("installation", AssistantKey, encoded);
        bool wasActive = OnAssistant;
        cast.ConfigureAssistant(login?.Url ?? "", login?.Token ?? "");
        assistantLogin = login;
        RouteVersion++;
        if (wasActive)
        {
            timer.Stop();
            Status = "Disconnected from Music Assistant. Playback stays on the player.";
        }
        Changed(nameof(AssistantEnabled));
        UpdatePlayer();
    }

    public bool CanVolume => !ChangingPlayer && (!OnAssistant || cast.Remote is { Available: true, CanVolume: true });
    internal bool SpeakerAvailable => !OnAssistant || cast.Remote?.Available == true;
    internal bool CanMute => cast.Remote is { Available: true, CanMute: true };
    internal bool Muted => cast.Remote?.Muted == true;
    internal string SpeakerRepeat => cast.Remote?.Repeat ?? "off";
    internal bool CanReturn => cast.CurrentSong?.SourceTrack != null && SpeakerAvailable;
    internal bool CanCast => !ChangingPlayer && localStarts == 0 && Api != null &&
        (cast.DeviceName != null ? cast.CurrentSong?.SourceTrack != null : Queue.Count > 0 || Selected != null);

    int volumeChange;
    async void ChangeRemote(string command, double value)
    {
        int version = RouteVersion;
        try
        {
            if (command == "volume")
            {
                int change = ++volumeChange;
                await Task.Delay(100);
                if (change != volumeChange || version != RouteVersion || !CanVolume) return;
            }
            if (!OnAssistant || ChangingPlayer || !SpeakerAvailable) return;
            await cast.Control(command, value);
            if (version == RouteVersion) UpdatePlayer();
        }
        catch (Exception ex) { if (version == RouteVersion) Status = Message(ex); }
    }

    CastSong[] ToSongs(IEnumerable<Track> tracks)
    {
        var list = tracks.ToArray();
        if (list.Length == 0 || list.Any(t => t.Id == "" || Store.IsLocal(t) || IsNav(t.Id)))
            throw new IOException("Choose Plex tracks to cast.");
        return list.Select(CastSong.From).ToArray();
    }

    async Task<(Track[] Tracks, int Index)> ReadSpeakerPlaylist(Track selected, int row)
    {
        var browser = playlistBrowser ?? throw new IOException("Reopen the playlist to continue.");
        var version = RouteVersion;
        var generation = readGeneration;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(playlistRead!.Token, search.Token);
        var ct = request.Token;
        var words = MusicSearch.Words(SearchText);
        // A search changes the visible offset, not the contents of the playlist. Use a
        // private browser for that case so loading the queue doesn't reset the search.
        var whole = words.Length == 0 ? null : new PlaylistBrowser(Library, playlistId);
        var sort = playlistSort;
        var reverse = playlistDescending;
        var tracks = new List<Track>();
        int at = -1, visible = 0, offset = 0;
        while (true)
        {
            var page = whole == null ? await ReadPage(offset, ct)
                : await Task.Run(() => whole.Read(offset, "", sort, reverse, ct), ct);
            ct.ThrowIfCancellationRequested();
            if (browser != playlistBrowser || generation != readGeneration || version != RouteVersion ||
                row != SelectedIndex() || ChangingPlayer) throw new OperationCanceledException();
            foreach (var track in page.Tracks)
            {
                bool shown = whole == null || track.Id.Length > 0 && MusicSearch.Matches(track, words);
                // Match the occurrence, not just the rating key: duplicates are intentional.
                if (shown && visible++ == row && track.Id == selected.Id && track.PlaylistItem == selected.PlaylistItem)
                    at = tracks.Count;
                if (track.Id.Length > 0) tracks.Add(track);
            }
            if (!page.More) break;
            if (page.Tracks.Count == 0) throw new IOException("The playlist couldn’t be loaded. Try again.");
            offset += page.Tracks.Count;
        }
        if (at < 0) throw new IOException("The playlist changed. Select the track again.");
        return (tracks.ToArray(), at);
    }

    internal async Task CastTo(CastChoice device)
    {
        if (!device.Available || !CanCast) return;
        int version = RouteVersion;
        var scope = Scope;
        int selectedRow = SelectedIndex();
        int at = Math.Max(0, cast.DeviceName != null ? cast.CurrentIndex : index);
        bool fromSelection = cast.DeviceName == null && Queue.Count == 0;
        var tracks = cast.DeviceName != null ? cast.Songs.Select(s => s.SourceTrack ??
                throw new IOException("This queue contains tracks outside Plex.")).ToArray()
            : Queue.Count > 0 ? Queue.ToArray() : await SelectedTracks();
        if (fromSelection && device.Provider == "Music Assistant" && Section == "Playlists" && tracks.Length == 1)
            (tracks, at) = await ReadSpeakerPlaylist(tracks[0], selectedRow);
        if (version != RouteVersion || Scope != scope || (uint)at >= tracks.Length)
            throw new IOException("The queue changed. Choose the player again.");
        var seconds = NowPlayingTrack?.Id == tracks[at].Id ? Position / 1000d : 0;
        await SendQueue(device.Id, tracks, at, seconds);
    }

    async Task SendQueue(string device, IEnumerable<Track> tracks, int at, double seconds = 0)
    {
        if (ChangingPlayer) throw new IOException("A player is already connecting.");
        if (localStarts > 0) throw new IOException("Wait for the current track to load, then choose a player.");
        if (device == CastDevice && !SpeakerAvailable) throw new IOException("The player isn’t available.");
        var api = Api ?? throw new IOException("Connect to Plex first.");
        var scope = Scope;
        bool assistant = device.StartsWith("ma:", StringComparison.Ordinal);
        var songs = ToSongs(assistant ? tracks : tracks.Skip(at));
        ChangingPlayer = true;
        int version = ++RouteVersion;
        Status = "Connecting to player…";
        Changed(nameof(CanVolume));
        Changed(nameof(Seekable));
        CommandManager.InvalidateRequerySuggested();
        try
        {
            if (assistant)
            {
                if (!OnAssistant)
                {
                    // Retire the local player, including its media keys and decoder retries.
                    // Play can reopen it at the saved position even if the handoff fails.
                    if (audio.Playing) _ = Report("paused");
                    if (Current != null) resumePosition ??= audio.Position;
                    playback.Cancel();
                    playback = new();
                    audio.Stop();
                    if (CastDevice == null) timer.Stop();
                    UpdatePlayer();
                }
                ClearQueueAudio();
                await cast.Start(device, api, scope, songs, seconds, at);
            }
            else await Task.Run(() => cast.Start(device, api, scope, songs, seconds));
            if (version != RouteVersion || api != Api || scope != Scope || cast.DeviceId != device) return;
            if (!assistant)
            {
                ClearQueueAudio();
                if (audio.Playing)
                {
                    audio.Toggle();
                    _ = Report("paused");
                }
            }
            timer.Interval = assistant ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromSeconds(1);
            timer.Start();
            Status = assistant ? SpeakerPlaybackStatus(cast.Playing) : "Playing on " + cast.DeviceName;
        }
        catch (OperationCanceledException) when (assistant && version == RouteVersion)
        {
            Status = "Couldn’t confirm playback on the player.";
            throw;
        }
        finally
        {
            ChangingPlayer = false;
            Changed(nameof(CanVolume));
            CommandManager.InvalidateRequerySuggested();
            if (version == RouteVersion) UpdatePlayer();
        }
    }

    string SpeakerPlaybackStatus(bool playing) => (playing ? "Playing on " : "Paused on ") + CastName;
    string SpeakerStatus => cast.Remote?.Stalled == true
        ? $"Playback stalled on {CastName}. Press Play to retry."
        : SpeakerPlaybackStatus(cast.Playing);

    sealed record TransportRequest(int Version, string Message, long Position);
    TransportRequest? pendingTransport;
    bool AssistantTransportPending => pendingTransport?.Version == RouteVersion;

    async Task SetSpeakerPlaying(bool play)
    {
        if (ChangingPlayer || AssistantTransportPending || CastDevice == null) return;
        string command = play ? "play" : "pause";
        if (!OnAssistant) { await cast.Control(command); return; }

        var request = new TransportRequest(RouteVersion, (play ? "Resuming on " : "Pausing on ") + CastName + "…",
            (long)(cast.Position*1000));
        pendingTransport = request;
        Changed(nameof(Status));
        Changed(nameof(Playing));
        Changed(nameof(TransportAction));
        Changed(nameof(Position));
        Changed(nameof(Clock));
        Changed(nameof(ClipClock));
        CommandManager.InvalidateRequerySuggested();
        bool CurrentRequest() => request.Version == RouteVersion && OnAssistant;
        try
        {
            await cast.Control(command).WaitAsync(TimeSpan.FromSeconds(play && cast.Remote?.FlowPlayer == true ? 22 : 10));
            // Acknowledgement can precede the player's state change.
            for (int i = 0; i < 50 && CurrentRequest() && SpeakerAvailable && cast.Playing != play; i++)
                await Task.Delay(100);
            if (CurrentRequest())
                Status = SpeakerAvailable && cast.Remote?.Stalled == true
                    ? SpeakerStatus
                    : SpeakerAvailable && cast.Playing == play ? SpeakerPlaybackStatus(play)
                    : $"Couldn’t confirm {(play ? "playback" : "pause")} on {CastName}.";
        }
        catch (Exception ex)
        {
            if (CurrentRequest()) Status = ex is TimeoutException or OperationCanceledException
                ? $"No response from {CastName}. Check the player." : Message(ex);
        }
        finally
        {
            if (ReferenceEquals(request, pendingTransport))
            {
                pendingTransport = null;
                if (CurrentRequest()) UpdatePlayer();
                Changed(nameof(Status));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    internal async Task QueueTracks(Track[] tracks, bool next)
    {
        if (ChangingPlayer) throw new IOException("Wait for the player to connect.");
        if (OnAssistant)
        {
            if (!SpeakerAvailable) throw new IOException("The player isn’t available.");
            await cast.Enqueue(Scope, ToSongs(tracks), next);
            UpdatePlayer();
            return;
        }
        int at = next ? Math.Clamp(index + 1, 0, Queue.Count) : Queue.Count;
        foreach (var track in tracks) Queue.Insert(at++, track);
    }

    async Task LeaveSpeaker(string command)
    {
        if (ChangingPlayer || cast.DeviceName == null) return;
        var song = cast.CurrentSong;
        var tracks = cast.Songs;
        var at = cast.CurrentIndex;
        var position = Position;
        bool resume = command == "Play on this computer";
        if (resume && (song?.SourceTrack == null || (uint)at >= tracks.Count || tracks[at] != song))
            throw new IOException("Choose an available Plex track to move playback here.");
        int version = ++RouteVersion;
        ChangingPlayer = true;
        try { await cast.Control(command == "Disconnect" ? "disconnect" : "stop"); }
        finally { ChangingPlayer = false; }
        if (version != RouteVersion || cast.DeviceName != null) return;
        timer.Stop();
        UpdatePlayer();
        if (!resume)
        {
            Status = command == "Disconnect" ? "Disconnected. Playback stays on the player." : "Casting stopped";
            return;
        }
        var track = song!.SourceTrack!;
        await Start(track, fromPosition:position);
        if (version + 1 != RouteVersion || Current?.Id != track.Id || cast.DeviceName != null) return;
        Queue.Clear();
        index = tracks.Take(at).Count(t => t.SourceTrack != null);
        foreach (var item in tracks)
            if (item.SourceTrack is { } source) Queue.Add(source);
        queueId = currentQueue = "";
        SetStationName("");
        WarmQueue();
    }

    // Keep the saved local queue and its playhead independent of server-side edits.
    IReadOnlyList<CastSong> speakerSongs = [];
    Track[] speakerRows = [];
    public Track? SpeakerQueueRow => OnAssistant && Section == "Up Next" ? speakerRows.ElementAtOrDefault(PlayingQueueIndex) : null;
    string? shownDevice;
    string? shownName;
    bool shownAvailable;
    bool shownPlaying;
    bool shownStalled;
    void RefreshSpeaker()
    {
        bool playing = cast.Playing;
        bool stalled = cast.Remote?.Stalled == true;
        if (OnAssistant && SpeakerAvailable && (shownPlaying != playing || shownStalled != stalled || shownDevice != CastDevice ||
            shownName != CastName || !shownAvailable))
            Status = SpeakerStatus;
        shownPlaying = playing;
        shownStalled = stalled;
        var songs = OnAssistant ? cast.Songs : Array.Empty<CastSong>();
        bool changed = shownDevice != CastDevice || !speakerSongs.SequenceEqual(songs);
        if (changed)
        {
            speakerSongs = songs;
            speakerRows = songs.Select(s => s.SourceTrack is { } t ? t with { } :
                new Track("", s.Title, s.Artist, s.AlbumArtistDisplay, s.Album, "", "", 0, s.Number, 0,
                    (long)(s.Duration * 1000), "", s.Format, 0, "", [])).ToArray();
            if (Section == "Up Next") Show(OnAssistant ? speakerRows : Queue);
            Changed(nameof(PlayingQueue));
            Changed(nameof(IsStationQueue));
        }
        if (changed || shownAvailable != SpeakerAvailable || shownName != CastName)
        {
            if (OnAssistant && !SpeakerAvailable) Status = CastName + " is unavailable. Reconnecting…";
            shownDevice = CastDevice;
            shownName = CastName;
            shownAvailable = SpeakerAvailable;
            Changed(nameof(CastDevice));
            Changed(nameof(ViewTitle));
        }
        RefreshSpeakerArt();
        CommandManager.InvalidateRequerySuggested();
    }

    static readonly HttpClient coverClient = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { MaxResponseContentBufferSize = 8 * 1024 * 1024, Timeout = TimeSpan.FromSeconds(8) };
    (string? Device, string? Song, string? Art, string? Thumb) coverKey;
    CancellationTokenSource? coverRequest;
    async void RefreshSpeakerArt()
    {
        var track = cast.CurrentSong;
        var url = cast.Remote?.Artwork;
        var key = (CastDevice, track?.Id, url, track?.SourceTrack?.Thumb);
        if (coverKey == key) return;
        coverKey = key;
        coverRequest?.Cancel();
        if (CastDevice == null && Current != null && !playingDownload)
        {
            _ = LoadArt(Current, playback.Token);
            return;
        }
        Artwork = null;
        Changed(nameof(Artwork));
        var ct = (coverRequest = new()).Token;
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            {
                var image = await DecodeCover(await coverClient.GetByteArrayAsync(uri, ct), ct, false);
                if (ct.IsCancellationRequested) return;
                Artwork = image;
                Changed(nameof(Artwork));
            }
            else if (track?.SourceTrack != null) await LoadArt(track.SourceTrack, ct);
        }
        catch (Exception) { /* Playback doesn't depend on cover art. */ }
    }
}
