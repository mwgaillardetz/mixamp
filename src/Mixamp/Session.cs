using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Input;
using System.Windows.Threading;

namespace Mixamp;

sealed class Command(Func<string, Task> run, Action<string> error, Func<string, bool> available, Func<string,bool> canInterrupt)
    : ICommand
{
    readonly HashSet<string> active = [];
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) =>
        available(parameter as string ?? "") && !active.Contains(parameter as string ?? "");

    public async void Execute(object? parameter)
    {
        var key = parameter as string ?? "";
        if (!CanExecute(parameter))
            return;
        bool exclusive = !canInterrupt(key);
        if (exclusive) active.Add(key);
        CommandManager.InvalidateRequerySuggested();
        try
        {
            await run(key);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            error(Session.Message(ex));
        }
        finally
        {
            if (exclusive) active.Remove(key);
            CommandManager.InvalidateRequerySuggested();
        }
    }
}

sealed partial class Session : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    void Changed([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new(name));

    public static string Message(Exception ex) =>
        ex is HttpRequestException h
            ? $"Connection failed{(h.StatusCode.HasValue ? $" (HTTP {(int)h.StatusCode})" : "")}. Check access and reconnect."
        : ex is IOException or FormatException or ArgumentException or TimeoutException ? ex.Message
        : "Operation failed (" + ex.GetType().Name + ").";

    public Store Store { get; }
    readonly Account account;
    public Plex? Api { get; private set; }
    public Scope Scope { get; private set; } = new("", "", "");
    Library? library;
    internal Library Library => library ?? throw new IOException("Connect to a library first.");
    string[] importRoots = [];
    readonly IPlayback audio;
    readonly CastSession cast=new();
    CancellationTokenSource connection = new(),
        sync = new(),
        playback = new(),
        search = new();
    CancellationTokenSource scrolling = new();
    CancellationTokenSource? playlistRead;
    PlaylistBrowser? playlistBrowser;
    string playlistSort="";
    bool playlistDescending;
    System.Windows.Data.ListCollectionView? queueView;
    public System.Collections.IEnumerable DisplayRows => (System.Collections.IEnumerable?)queueView ?? Rows;
    bool Ranged => Section is "Songs" or "Playlists";
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    DateTime nextReport;
    int generation,
        readGeneration,
        index = -1;
    string status = "Connect to Plex to open your music library.",
        searchText = "",
        section = "Songs",
        caption = "Your library",
        order = "Artist",
        queueId = "",
        playlistId = "";
    bool descending,
        owned,
        serverOwned,
        writable;
    public string Caption
    {
        get => caption;
        set
        {
            caption = value;
            Changed();
        }
    }
    string libraryProgress = "", rangeProgress = "", refreshProgress = "";
    bool retryRange,retryRefresh;
    public bool CanRetryBrowse => Ranged && (retryRange || retryRefresh);
    void BrowseStatusChanged()
    {
        Changed(nameof(LibraryProgress));
        Changed(nameof(CanRetryBrowse));
    }
    void RangeStatus(string text,bool failed=false)
    {
        rangeProgress=text;retryRange=failed;BrowseStatusChanged();
    }
    void RefreshStatus(string text,bool failed=false)
    {
        refreshProgress=text;retryRefresh=failed;BrowseStatusChanged();
    }
    public Task RetryBrowse() => retryRange ? Viewport(viewportFirst,viewportLast) : Refresh();
    static string BrowseFailure(Exception ex) => ex switch {
        OperationCanceledException or TimeoutException => "Plex timed out.",
        IOException or HttpRequestException => Message(ex),
        _ => "Mixamp could not read the track list returned by Plex."
    };
    public string LibraryProgress
    {
        get => Ranged && rangeProgress!="" ? rangeProgress : Ranged && refreshProgress!="" ? refreshProgress : libraryProgress;
        private set { libraryProgress = value; Changed(); }
    }

    readonly Queue<string> editSteps = new();
    bool editDismissed;
    public string EditStatus => editDismissed ? "" : editSteps.LastOrDefault() ?? "";
    internal void DismissEdit() { editDismissed=true; Changed(nameof(EditStatus)); }
    public string EditDetails => string.Join("\n",editSteps);
    internal void BeginEditStatus(string message) { Status=""; editDismissed=false; editSteps.Clear(); ReportEdit(message); }
    internal void ReportEdit(string message)
    {
        var dispatcher=Application.Current.Dispatcher;
        if (!dispatcher.CheckAccess()) { dispatcher.Invoke(() => ReportEdit(message)); return; }
        if (editSteps.Count == 64) editSteps.Dequeue();
        editSteps.Enqueue(message);
        Changed(nameof(EditStatus)); Changed(nameof(EditDetails));
    }
    public string Status
    {
        get => AssistantTransportPending ? pendingTransport!.Message : status;
        set
        {
            status = value;
            Changed();
        }
    }
    public string Section
    {
        get => section;
        private set
        {
            creditRequest?.Cancel();navPageRequest?.Cancel();
            ArtistProfile=null;
            if (!restoringPage) SavePageState();
            if(section!=value){
                playlistRead?.Cancel();playlistBrowser=null;
                search.Cancel();search=new();searchText="";Changed(nameof(SearchText));
                scrolling.Cancel();
                RangeStatus("");RefreshStatus("");
            }
            section = value;
            RememberPage();
            BrowseStatusChanged();
            Changed();
            Changed(nameof(ViewTitle));Changed(nameof(LocalOptionsVisible));Changed(nameof(CurrentLocalPlaylist));
            Changed(nameof(IsStationQueue));
            Changed(nameof(SpeakerQueueRow));
            Changed(nameof(ShuffleLabel));
        }
    }
    public string SearchText
    {
        get => searchText;
        set
        {
            if(searchText==value)return;
            searchEdits++;
            searchText = value;
            Changed();
            ScheduleSearch();
        }
    }
    public string SearchField { get; set; } = "";
    public string CurrentPlaylistId => Section == "Playlists" ? playlistId : "";
    public string CollectionCount { get; private set; } = "";
    public string ViewTitle => Section == "Playlists"
        ? Playlists.FirstOrDefault(p => p.Id == playlistId)?.Name ?? "Playlist"
        : Section is "Artist" or "Album" ? creditPage?.Name ?? Section
        : Section==NavLists ? navPlaylist?.Name ?? Section
        : Section=="Local playlists" ? localPlaylist?.Name ?? Section
        : OnAssistant && Section=="Up Next" ? CastName + " · Up Next"
        : IsStationQueue ? stationName + " · Up Next" : Section;
    bool shuffleEnabled;
    public bool IsShuffleEnabled
    {
        get => OnAssistant ? cast.Remote?.Shuffle == true : shuffleEnabled;
        private set
        {
            if(shuffleEnabled==value)return;
            shuffleEnabled=value;
            shuffleHistory.Clear();shuffleVisited.Clear();shuffleHistoryIndex=-1;
            shufflePlan.Clear();
            nextShufflePage = null;
            WarmQueue();
            Changed();
            Changed(nameof(ShuffleLabel));
        }
    }
    public string ShuffleLabel => IsShuffleEnabled ? "Turn shuffle off" : "Turn shuffle on";
    readonly List<int> shuffleHistory = [];
    readonly HashSet<int> shuffleVisited = [];
    readonly Queue<int> shufflePlan = new();
    int shuffleHistoryIndex=-1;
    Func<int,CancellationToken,Task<SongPage>>? shufflePage;
    sealed record ShuffleBatch(Track[] Tracks, int[] Order, int Count, bool More, bool SourceSkipped);
    Task<ShuffleBatch>? nextShufflePage;
    int shuffleOffset;
    Track? shuffleSourceTrack;
    bool shuffleSourceSkipped;

    void RememberShuffleTrack()
    {
        if(!IsShuffleEnabled || (uint)index>=Queue.Count)return;
        shuffleVisited.Add(index);
        if(shufflePlan.Contains(index))shufflePlan.Clear();
        if(shuffleHistoryIndex>=0 && shuffleHistory[shuffleHistoryIndex]==index)return;
        if(shuffleHistoryIndex+1<shuffleHistory.Count)
            shuffleHistory.RemoveRange(shuffleHistoryIndex+1,shuffleHistory.Count-shuffleHistoryIndex-1);
        shuffleHistory.Add(index);
        shuffleHistoryIndex=shuffleHistory.Count-1;
    }

    // Planned entries aren't history until Next actually plays them. Going back
    // first replays the forward history before consuming the rest of the plan.
    IEnumerable<int> UpcomingIndices()
    {
        if (!IsShuffleEnabled)
        {
            for (int i = index + 1; i < Queue.Count; i++) yield return i;
            yield break;
        }

        for (int i = shuffleHistoryIndex + 1; i < shuffleHistory.Count; i++)
            yield return shuffleHistory[i];
        foreach (int i in shufflePlan) yield return i;

        foreach (int next in ShuffleCandidates())
        {
            shufflePlan.Enqueue(next);
            yield return next;
        }
    }

    IEnumerable<int> ShuffleCandidates()
    {
        var planned = shufflePlan.ToHashSet();
        var candidates = Enumerable.Range(0, Queue.Count)
            .Where(i => i != index && !shuffleVisited.Contains(i) && !planned.Contains(i)).ToArray();
        for (int remaining = candidates.Length; remaining > 0;)
        {
            int slot = Random.Shared.Next(remaining);
            int next = candidates[slot];
            candidates[slot] = candidates[--remaining];
            yield return next;
        }
    }

    readonly QueueAudioCache queueAudio = new();
    bool warmingEnabled, warmScheduled;

    void ClearQueueAudio()
    {
        warmingEnabled = false;
        nextShufflePage = null;
        queueAudio.Clear();
    }

    void ScheduleWarmQueue()
    {
        if (!warmingEnabled || warmScheduled) return;
        // Bulk edits fire once per row, before the caller adjusts the playhead.
        warmScheduled = true;
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            warmScheduled = false;
            WarmQueue();
        }));
    }

    void WarmQueue()
    {
        if (!warmingEnabled || Current == null || cast.DeviceName != null || previewing ||
            external != null || Current.Guid == "nav-radio") return;

        if (IsShuffleEnabled && shufflePage != null && ShuffleExhausted)
        {
            if (nextShufflePage == null) queueAudio.Clear();
            _ = WarmShufflePage();
            return;
        }
        WarmTracks(UpcomingIndices().Select(i => Queue[i]));
    }

    void WarmTracks(IEnumerable<Track> upcoming)
    {
        var ids = new List<string>(QueueAudioCache.Lookahead);
        Plex? plex = null;
        Navidrome? nav = null;
        foreach (var track in upcoming.Take(QueueAudioCache.Lookahead))
        {
            if (track.Id.Length == 0 || Store.IsLocal(track) || track.Guid == "nav-radio") continue;
            if (IsNav(track.Id))
            {
                try
                {
                    var server = NavServer;
                    if (!track.Id.StartsWith(server.Prefix, StringComparison.Ordinal)) continue;
                    nav = server;
                }
                catch (Exception) { continue; } // A missing saved login must not interrupt playback.
            }
            else
            {
                if (Api == null || DownloadedIds.Contains(track.Id) ||
                    track.LibraryId is { Length: > 0 } && track.LibraryId != Scope.Library) continue;
                plex = Api;
            }
            ids.Add(track.Id);
        }
        _ = queueAudio.WarmAsync(plex, Scope, nav, ids);
    }

    string radioCursor = "";
    string stationName = "";
    bool sonicRadio;
    int stationLimit;
    public bool IsStationQueue => !OnAssistant && Section == "Up Next" && stationName.Length > 0;
    void SetStationName(string name,bool sonic=false,int limit=0)
    {
        radioCursor = "";
        stationName = name;
        sonicRadio = sonic;
        stationLimit = limit;
        Changed(nameof(ViewTitle));
        Changed(nameof(IsStationQueue));
        Changed(nameof(ShuffleLabel));
    }
    public void PreviewEq(string mode) => audio.EqMode = mode;
    public string EqMode
    {
        get => audio.EqMode;
        set { audio.EqMode = value; Store.Set("installation", "eq", value); Status = $"EQ · {audio.EqProfile}"; }
    }
    public bool Playing => cast.DeviceName==null ? audio.Playing : OnAssistant
        ? !AssistantTransportPending && shownPlaying : cast.Playing;
    public string TransportAction => Playing ? "Pause" : "Play";
    public bool Descending => Section=="Playlists" ? playlistDescending : descending;
    public string SortColumn => Section=="Playlists" ? playlistSort : order;

    public void RestoreSort(IEnumerable<string> columns)
    {
        if (Store.Get("installation", "songSort")?.Split('|') is [var column, var direction]
            && direction is ("asc" or "desc") && columns.Contains(column))
        {
            order = column;
            descending = direction == "desc";
        }
    }
    public sealed record PlaylistEntry(string Id, string Name, bool Smart = false);
    public IReadOnlyList<PlaylistEntry> Playlists { get; private set; } = [];
    public Func<Track,bool> IsRowSelected { get; set; } = _ => false;
    public string Now => cast.CurrentSong?.Title ?? (OnAssistant ? CastName : Current?.Title) ?? "Ready to play";
    public System.Windows.Media.Imaging.BitmapImage? Artwork { get; private set; }
    public string Byline => cast.CurrentSong?.Artist ?? NowPlayingTrack?.ArtistDisplay ?? "";
    public string PlayerFormat => cast.CurrentSong==null && NowPlayingTrack?.Format is {Length:>0} format ? "   ·   "+format.ToUpperInvariant() : "";
    public MusicCredit? PlayingCredit(string field)
    {
        if(cast.CurrentSong is {} song)
        {
            if(field=="album")return song.AlbumId=="" ? null : new("Album",song.AlbumId,song.Album,false);
            if(field=="performer" && song.Artist!=song.AlbumArtistDisplay)return new("Performer",song.Artist,song.Artist,false);
            return song.ArtistId=="" ? null : new("Artist",song.ArtistId,song.AlbumArtistDisplay,false);
        }
        return NowPlayingTrack is {} track ? MusicCredit.For(track,field) : null;
    }
    public Track? Current { get; private set; }
    public Track? NowPlayingTrack => cast.DeviceName == null ? Current : cast.CurrentSong?.SourceTrack;
    public string PlayingAlbumId => cast.CurrentSong?.AlbumId ?? NowPlayingTrack?.AlbumId ?? "";
    public string PlayingTrackId => cast.CurrentSong?.Id ?? NowPlayingTrack?.Id ?? "";
    public System.Collections.IEnumerable PlayingQueue => cast.DeviceName == null ? Queue : cast.Songs;
    public int PlayingQueueIndex => cast.DeviceName != null ? cast.CurrentIndex :
        (uint)index < Queue.Count && Queue[index].Id == Current?.Id ? index : -1;
    public string PlayingAlbumTitle => cast.CurrentSong?.Album ?? NowPlayingTrack?.Album ?? "";
    public string Clock => Cue.Format(Position);
    long? resumePosition;
    public long Position => cast.DeviceName==null ? resumePosition ?? audio.Position : OnAssistant && AssistantTransportPending
        ? Math.Clamp(pendingTransport!.Position, 0, Maximum)
        : (long)(cast.Position*1000);
    object? speakerRemoteSnapshot;
    object? speakerQueueSnapshot;
    int speakerIndexSnapshot = -1;
    bool speakerPlayingSnapshot;
    public bool Seekable => !ChangingPlayer && (cast.DeviceName==null ? Current?.Duration > 0 :
        cast.Remote is { Available:true, CanSeek:true } && Maximum>0);
    Cue activeCue = new();
    bool previewing;
    public long Minimum => cast.DeviceName!=null || Current == null ? 0 : activeCue.Start ?? 0;
    public long Maximum => cast.DeviceName!=null ? (long)((cast.Remote is {Duration:>0} r ? r.Duration : cast.CurrentSong?.Duration ?? 0)*1000)
        : Current == null ? 0 : activeCue.End ?? Current.Duration;
    public string ClipClock =>
        cast.DeviceName!=null ? $"{Clock} / {Cue.Format(Maximum)}" : Current == null
            ? ""
            : $"Original {Clock} / {Current.Length}   ·   Playback {Cue.Format(Math.Clamp(Position - Minimum, 0, Maximum - Minimum))} / {Cue.Format(Maximum - Minimum)}";
    public double Volume
    {
        get => OnAssistant ? (cast.Remote?.Volume ?? 0)/100d : audio.Volume;
        set
        {
            if (!OnAssistant) audio.Volume = value;
            else if (CanVolume && Math.Round(value*100)!=cast.Remote?.Volume) ChangeRemote("volume",Math.Round(value*100));
        }
    }
    public bool Repeat { get; set; }
    Track? selected;
    public Track? Selected
    {
        get => selected;
        set
        {
            selected = value;
            Changed();
        }
    }
    public Func<int> SelectedIndex { get; set; } = () => -1;
    public Func<Track[]> Selection { get; set; } = () => [];
    public IReadOnlyList<Track> Rows { get; private set; } = [];
    public ObservableCollection<Track> Queue { get; } = [];
    public ICommand Action { get; }
    public bool CanWrite => writable && Api != null;
    public string LibraryName { get; private set; } = "";
    string serverName = "";
    Uri? external;
    int reconnects;

    public Session(Store store, IPlayback audio)
    {
        this.audio = audio;
        audio.EqMode = store.Get("installation", "eq") ?? "Auto";
        Store = store;
        RestoreAssistant();
        account = new(store, names => Dialogs.Choose("Choose your Plex Home profile", names), Dialogs.HomePin);
        Action = new Command(
            Run,
            s => Status = s,
            cmd => (!initializing || cmd is "Cancel" or "Plex connection…" or "Shuffle") &&
                (cmd switch
                {
                    "Add to local playlist…" => Selected is {} localTrack && Store.IsLocal(localTrack),
                    "Delete local playlist…" => Section=="Local playlists" && localPlaylist!=null,
                    "Remove from local playlist" => Section=="Local playlists" && localPlaylist!=null && Selected!=null,
                    "Remove from Local library…" => Section=="Local library" && Selected!=null,
                    "Download selected tracks" => Selected!=null && Api!=null && Section!="Downloads",
                    "Download playlist" => Section=="Playlists" && Api!=null,
                    "Remove downloaded playlist…" => Section=="Downloads" && downloadedPlaylist.Length>0,
                    "Remove downloads…" => Section=="Downloads" && Selected!=null,
                    "Google Cast…" => CanCast,
                    "Play on this computer" => CanReturn && !ChangingPlayer,
                    "Disconnect" => OnAssistant && !ChangingPlayer,
                    "Stop casting" => cast.DeviceName!=null && SpeakerAvailable && !ChangingPlayer,
                    "Resume on speaker" => cast.DeviceName!=null && SpeakerAvailable && !ChangingPlayer && !AssistantTransportPending,
                    "Pause on speaker" => cast.DeviceName!=null && !ChangingPlayer && !AssistantTransportPending && SpeakerAvailable && (!OnAssistant || cast.Remote?.CanPause==true),
                    "Previous on speaker" or "Previous" => !ChangingPlayer && (cmd=="Previous" || cast.DeviceName!=null) &&
                        (!OnAssistant || cast.Remote is { Available:true, CanPrevious:true }),
                    "Next on speaker" or "Next" => !ChangingPlayer && (cmd=="Next" || cast.DeviceName!=null) &&
                        (!OnAssistant || cast.Remote is { Available:true, CanNext:true }),
                    "Toggle" => !ChangingPlayer && !AssistantTransportPending && SpeakerAvailable && (!OnAssistant || !Playing || cast.Remote?.CanPause==true),
                    "Ended" => !ChangingPlayer && cast.DeviceName == null,
                    "Stop" or "Shuffle" or "Repeat off" or "Repeat one" or "Repeat all" => !ChangingPlayer && SpeakerAvailable,
                    "Mute" or "Unmute" => CanMute && !ChangingPlayer,
                    "Internet radio" or "Local clip" when OnAssistant => false,
                    "Delete tracks from server" => !batchBusy && Api != null && Selected != null,
                    "Undo" or "Redo" => !batchBusy && Api != null,
                    "Rename file" => !batchBusy && Api != null && Selected != null && Selection().Length == 1,
                    "Organize files by artist" => !batchBusy && Api != null && Selected != null,
                    "Remove from queue" => !OnAssistant && Section == "Up Next" && Selected != null,
                    "Remove from playlist" or "Move up" => Section == "Playlists"
                        && Selected?.PlaylistItem.Length > 0,
                    "New playlist" => Api != null,
                     "Library Shuffle" => Api != null,
                    "Shuffle artist" or "Sonically similar radio" => Api != null && Selected != null && Selection().Length == 1,
                    "Edit…" => !batchBusy && Api != null && Selected != null,
                    "Add to playlist" => Api != null && Selected != null,
                    "Song Info" => Selected != null,
                    "Play" or "Play full track once" or "Add to Queue" or "Play Next" =>
                        Selected != null && !ChangingPlayer && SpeakerAvailable,
                    "Choose import folder…" or "Import music…" or "Sync" or "File access settings…" or "Radio" or "Playlists" => Api != null,
                    _ => true,
                }),
            cmd => cast.DeviceName == null && external == null &&
                (cmd == "Next" && index + 1 < Queue.Count || cmd == "Previous" && index > 0)
        );
        Queue.CollectionChanged += (_, e) =>
        {
            nextShufflePage = null;
            shufflePlan.Clear();
            ScheduleWarmQueue();
            if(e.Action==System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                ClearQueueAudio();
                shuffleHistory.Clear();shuffleVisited.Clear();shuffleHistoryIndex=-1;
                shufflePage=null;
                return;
            }
            if(shuffleHistory.Count==0 ||
                e.Action==System.Collections.Specialized.NotifyCollectionChangedAction.Add &&
                e.NewStartingIndex==Queue.Count-e.NewItems!.Count)return;
            int Map(int i)
            {
                if(e.Action==System.Collections.Specialized.NotifyCollectionChangedAction.Add)
                    return i>=e.NewStartingIndex ? i+e.NewItems!.Count : i;
                if(e.Action==System.Collections.Specialized.NotifyCollectionChangedAction.Remove)
                    return i<e.OldStartingIndex ? i : i<e.OldStartingIndex+e.OldItems!.Count ? -1 : i-e.OldItems.Count;
                if(e.Action==System.Collections.Specialized.NotifyCollectionChangedAction.Move)
                {
                    if(i==e.OldStartingIndex)return e.NewStartingIndex;
                    if(e.OldStartingIndex<i && i<=e.NewStartingIndex)return i-1;
                    if(e.NewStartingIndex<=i && i<e.OldStartingIndex)return i+1;
                }
                return i;
            }
            var visited=shuffleVisited.Select(Map).Where(i=>i>=0).ToArray();
            shuffleVisited.Clear();shuffleVisited.UnionWith(visited);
            for(int i=shuffleHistory.Count-1;i>=0;i--)
            {
                int mapped=Map(shuffleHistory[i]);
                if(mapped>=0)shuffleHistory[i]=mapped;
                else
                {
                    shuffleHistory.RemoveAt(i);
                    if(i<=shuffleHistoryIndex)shuffleHistoryIndex--;
                }
            }
        };
        audio.Ended += () => { if (!resumePosition.HasValue) Action.Execute("Ended"); };
        audio.Skip += d => { if (!resumePosition.HasValue && !OnAssistant) Action.Execute(d < 0 ? "Previous" : "Next"); };
        audio.StateChanged += playing =>
        {
            if (OnAssistant || resumePosition.HasValue)
            {
                if (playing && audio.Playing) audio.Stop();
                return;
            }
            if(cast.DeviceName!=null)return;
            Changed(nameof(Playing));
            Changed(nameof(TransportAction));
            if (Current == null)
                return;
            if (playing)
            {
                if (!warmingEnabled && cast.DeviceName == null)
                {
                    warmingEnabled = true;
                    WarmQueue();
                }
                timer.Start();
            }
            else
                timer.Stop();
            nextReport = DateTime.UtcNow.AddSeconds(10);
            _ = Report(playing ? "playing" : "paused");
            if (playing)
                Status = audio.Route;
        };
        audio.Failed += async msg =>
        {
            if(cast.DeviceName!=null || resumePosition.HasValue)return;
            ClearQueueAudio();
            Changed(nameof(Playing));
            Changed(nameof(TransportAction));
            timer.Stop();
            _ = Report("stopped");
            Status = msg;
            var lost = external;
            var track = Current;
            var token = playback.Token;
            if (lost?.IsFile == false && track != null && reconnects++ < 2)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(reconnects), token);
                    if (external == lost && !token.IsCancellationRequested)
                        await Start(track, true, lost);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Status = Message(ex);
                }
            }
        };
        timer.Tick += (s, e) =>
        {
            if(cast.DeviceName!=null)
            {
                if(OnAssistant && ReferenceEquals(speakerRemoteSnapshot, cast.Remote) &&
                    speakerIndexSnapshot == cast.CurrentIndex && ReferenceEquals(speakerQueueSnapshot, cast.Songs) &&
                    speakerPlayingSnapshot == cast.Playing)
                {
                    Changed(nameof(Position));
                    Changed(nameof(Clock));
                    Changed(nameof(ClipClock));
                }
                else UpdatePlayer();
                return;
            }
            timer.Interval = TimeSpan.FromSeconds(1);
            if(!audio.Playing){timer.Stop();UpdatePlayer();return;}
            Changed(nameof(Clock));
            Changed(nameof(ClipClock));
            Changed(nameof(Position));
            if (DateTime.UtcNow >= nextReport)
            {
                nextReport = DateTime.UtcNow.AddSeconds(10);
                _ = Report(audio.Playing ? "playing" : "paused");
            }
        };
    }

    public void Seek(long ms)
    {
        if(ChangingPlayer)return;
        if(OnAssistant && Seekable)ChangeRemote("seek",ms/1000d);
        if(cast.DeviceName!=null)return;
        if(resumePosition.HasValue)
        {
            resumePosition=Math.Clamp(ms,Minimum,Maximum);
            UpdatePlayer();
            return;
        }
        audio.Seek(ms);
        Changed(nameof(Position));
        _ = Report(audio.Playing ? "playing" : "paused");
    }

    readonly SemaphoreSlim timeline = new(1);
    string currentQueue = "";

    async Task Report(string state)
    {
        if (resumePosition.HasValue || Current == null || Api == null || external != null || playingDownload)
            return;
        var track = Current;
        var id = currentQueue;
        var api = Api;
        long position = audio.Position;
        await timeline.WaitAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await api.Call(
                $"/:/timeline?ratingKey={Plex.E(track.Id)}&key=/library/metadata/{Plex.E(track.Id)}&state={state}&time={position}&duration={track.Duration}"
                    + (
                        id != "" && track.QueueItem != ""
                            ? $"&containerKey=/playQueues/{Plex.E(id)}&playQueueItemID={Plex.E(track.QueueItem)}"
                            : ""
                    ),
                ct: timeout.Token
            );
        }
        catch (Exception)
        { /* Timeline availability must not interrupt audio. */
        }
        finally
        {
            timeline.Release();
        }
    }

    SongRows? startupRows;
    string startupOrder="";
    bool startupDescending;
    int viewportFirst,viewportLast;
    Task? restoring;
    bool initializing;
    public bool IsInitializing => initializing;
    public bool IsLibraryInteractive => !initializing;
    void SetInitializing(bool value)
    {
        initializing = value;
        Changed(nameof(IsInitializing)); Changed(nameof(IsLibraryInteractive));
        CommandManager.InvalidateRequerySuggested();
    }
    public Func<bool> PlaylistsExpanded { get; set; } = () => false;

    int searchEdits;
    bool loadedLibrarySearch;
    record LibrarySearch(string Section,string Query,string Field,double Offset,MusicCredit? Credit=null,
        string ReleaseFilter="all",bool Expanded=false,bool AllTracks=false);

    public void SaveLibrarySearch()
    {
        if(!loadedLibrarySearch && searchEdits==0)return;
        string value=(Section is "Songs" or "Local library" or NavSongs) && !string.IsNullOrWhiteSpace(SearchText)
            ? JsonSerializer.Serialize(new LibrarySearch(Section,SearchText,SearchField,ReadListOffset())) : "";
        if(Section is "Artist" or "Album" && creditPage!=null)
            value=JsonSerializer.Serialize(new LibrarySearch(Section,SearchText,SearchField,ReadListOffset(),creditPage,
                ReleaseFilter,ReleasesExpanded,ArtistTracksVisible));
        Store.Set(Scope.Key,"librarySearch",value);
    }

    public async Task Resume()
    {
        var scopeJson=Store.Get("installation","lastScope");
        var launchScope=scopeJson==null?Scope:JsonSerializer.Deserialize<Scope>(scopeJson)!;
        LibrarySearch? saved=null;
        if(Store.Get(launchScope.Key,"librarySearch") is { Length:>0 } json)
        {
            try{saved=JsonSerializer.Deserialize<LibrarySearch>(json);}catch(JsonException){}
        }
        if(saved?.Section=="Songs" && searchEdits==0)ApplyLibrarySearch(saved);
        await ResumeLibrary(scopeJson);
        loadedLibrarySearch=true;
        if(saved==null || Scope!=launchScope || searchEdits!=0)return;
        if(saved.Credit is {} credit)
        {
            if(!(credit.Local?Store.HasLocalMusic:IsNav(credit.Id)?HasNav:Api!=null))return;
            await OpenCredit(credit);
            if(creditPage!=credit || Section!=saved.Section || searchEdits!=0)return;
            SetArtistView(saved.ReleaseFilter,saved.Expanded,saved.AllTracks);
            Changed(nameof(ArtistTracksVisible));
        }
        if(saved.Section=="Local library" && Store.HasLocalMusic && Section!="Local library")OpenLocal(saved.Section);
        if(saved.Section==NavSongs && HasNav && Section!=NavSongs)await OpenNav(NavSongs);
        if(Section!=saved.Section || searchEdits!=0)return;
        if(Section!="Songs"){ApplyLibrarySearch(saved);FilterQueue();}
        if(saved.Offset>0 && double.IsFinite(saved.Offset))RestoreListOffset?.Invoke(saved.Offset);
    }

    void ApplyLibrarySearch(LibrarySearch saved)
    {
        SearchField=saved.Field is "artist" or "album" or "title"?saved.Field:"";
        Changed(nameof(SearchField));
        searchText=saved.Query;
        Changed(nameof(SearchText));
    }

    async Task ResumeLibrary(string? value)
    {
        if (value==null)
        {
            RestoreQueue();
            if(Store.HasLocalMusic)OpenLocal("Local library");
            else if(HasNav)await OpenNav(NavSongs);
            else {Section="Up Next";Show(Queue);}
            return;
        }
        var saved=JsonSerializer.Deserialize<Scope>(value)!;
        Scope=saved;
        RestoreQueue();
        RefreshDownloadMarkers();
        if (SearchText.Length==0 && Store.ReadLaunchSongs(saved,order,descending) is { } last)
        {
            var rows = new SongRows();
            rows.Apply(0,last,0,_ => false);
            startupRows=rows;
            startupOrder=order;
            startupDescending=descending;
            Show(rows);
            Status = "";
        }
        try { restoring=Connect(saved.Account=="demo" && saved.Server=="mixamp-demo", saved); await restoring; }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Status=Message(ex);
            if(Api==null && Store.HasLocalMusic){OpenLocal("Local library");return;}
            if(Api==null && Downloads.HasTracks){downloadedPlaylist="";OpenDownloads(false);Status="Plex is offline. Downloaded music is available.";return;}
            if(Api==null && HasNav){await OpenNav(NavSongs);return;}
            if(Api==null && saved.Account!="demo")
            {
                try { await OpenPlex(Status); }
                catch (OperationCanceledException) { }
                catch (Exception retry) { Status=Message(retry); }
            }
        }
        finally {restoring=null;}
    }

    record QueueState(Track[] Tracks, int Index, string QueueId, bool Repeat, string? StationName = null,bool Sonic=false,string Cursor="",Track? Current=null,long Position=0,int StationLimit=0);
    bool queueInitialized;

    void SaveQueue()
    {
        if (queueInitialized || Current!=null || Queue.Count>0)
            Store.Set(
                Scope.Key,
                "queue",
                JsonSerializer.Serialize(new QueueState(Queue.ToArray(), index, queueId, Repeat, stationName, sonicRadio, radioCursor,
                    !previewing && Current?.Id.Length>0 ? Current : null,resumePosition ?? audio.Position,stationLimit))
            );
    }

    void RestoreQueue()
    {
        queueInitialized=true;
        if (Store.Get(Scope.Key, "queue") is not { } json)
            return;
        var state = JsonSerializer.Deserialize<QueueState>(json)!;
        foreach (var t in state.Tracks)
            Queue.Add(t);
        index = state.Index;
        queueId = state.QueueId;
        SetStationName(state.StationName ?? (queueId.Length > 0 ? "Radio" : ""),state.Sonic,
            state.StationLimit>0 ? state.StationLimit : queueId.Length>0 ? Store.GeneratedTrackCount : 0);
        radioCursor=state.Cursor;
        Repeat = state.Repeat;
        if(state.Current is { } track)
        {
            Current=track;
            activeCue=new();
            resumePosition=track.Duration>0 && state.Position<track.Duration ? Math.Max(0,state.Position) : 0;
            UpdatePlayer();
            _ = LoadArt(track, playback.Token);
        }
    }

    internal Task ConnectFixture() => Connect(true);

    bool choosingConnection;
    async Task OpenPlex(string? message=null)
    {
        if(choosingConnection)return;
        choosingConnection=true;
        try
        {
            if(restoring is {IsCompleted:false})
            {
                try { await restoring; } catch(Exception ex) { message=Message(ex); }
            }
            if(Scope.Library.Length==0){await Connect(false);return;}
            var label=Store.Get(Scope.Key,"caption") ?? LibraryName;
            var choice=Dialogs.ChooseConnection("Connect to Plex",
                [string.IsNullOrEmpty(label)?"Open saved library":"Open "+label,"Change library…","Switch account…"],
                [account.RemoteOnly(Scope.Server),null,null],message);
            if(choice.Index==0)
                await Connect(Scope.Account=="demo" && Scope.Server=="mixamp-demo",Scope,choice.Remote,prompt:true);
            else await Connect(false,fresh:choice.Index==2);
        }
        catch(OperationCanceledException){Status="Connection canceled.";}
        finally {choosingConnection=false;}
    }

    async Task Connect(bool demo, Scope? resume = null,bool? remote=null,bool prompt=false,bool fresh=false)
    {
        connection.Cancel();
        connection = new();
        var ct = connection.Token;
        SetInitializing(resume == null || !Store.HasBrowseCache(resume));
        LibraryProgress = resume == null ? "Connecting to library…" : "Reconnecting to library…";
        Plex? candidate = null;
        try
        {
            string user,
                machine,
                name;
            bool owner, canDelete;
            Action? remember=null;
            if (demo)
            {
                user = "demo";
                machine = "mixamp-demo";
                name = "Demo server";
                owner = canDelete = true;
                candidate = new(
                    new Uri("http://127.0.0.1:32491"),
                    account.Identifier,
                    "fixture-only"
                );
                if ((await candidate.Call("/identity", ct: ct)).Str("machineIdentifier") != machine)
                    throw new IOException("Loopback server is not the Mixamp fixture.");
            }
            else
            {
                Status = "Waiting for Plex sign-in and server discovery…";
                using var discoveryTimeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
                if(resume!=null && !prompt)discoveryTimeout.CancelAfter(TimeSpan.FromSeconds(8));
                PlexDiscovery discovery;
                try { discovery=resume==null ? await account.Discover(discoveryTimeout.Token,freshLogin:fresh)
                    : await account.DiscoverSaved(resume,prompt,discoveryTimeout.Token); }
                catch(OperationCanceledException) when(!ct.IsCancellationRequested && discoveryTimeout.IsCancellationRequested)
                { throw new TimeoutException("Plex is taking longer than expected to reconnect."); }
                user = discovery.AccountId;
                remember=discovery.Remember;
                var servers=discovery.Servers;
                JsonNode s;
                if(resume!=null)
                    s=servers.FirstOrDefault(server=>server.Str("clientIdentifier")==resume.Server)
                        ?? throw new IOException("The saved Plex server is unavailable.");
                else
                {
                    if(servers.Length==0)throw new IOException("This Plex account has no available servers.");
                    var choice=Dialogs.ChooseConnection("Choose your Plex server",servers.Select(server=>server.Str("name")).ToArray(),
                        servers.Select(server=>(bool?)account.RemoteOnly(server.Str("clientIdentifier"))).ToArray());
                    s=servers[choice.Index];remote=choice.Remote;
                }
                machine = s.Str("clientIdentifier");
                name = s.Str("name");
                owner = s.Str("owned").ToLowerInvariant() is "true" or "1";
                canDelete = s["canDelete"]?.GetValue<bool>() == true;
                candidate = await account.Connect(s,ct,remote);
            }
            var sections = (await candidate.Call("/library/sections", ct: ct))
                .Items("Directory")
                .Where(d => d.Str("type") == "artist")
                .ToArray();
            if(sections.Length==0)throw new IOException("This server has no music libraries available to your account.");
            var lib = resume != null
                ? sections.FirstOrDefault(l => l.Str("key") == resume.Library)
                    ?? throw new IOException("The saved music library is unavailable.")
                : sections[
                sections.Length == 1
                    ? 0
                    : Dialogs.Choose(
                        "Music libraries",
                        sections.Select(s => s.Str("title")).ToArray()
                    )
            ];
            ct.ThrowIfCancellationRequested();
            ++RouteVersion;
            await cast.Control(OnAssistant ? "disconnect" : "stop");
            if(resume==null && startupRows!=null){startupRows=null;Show([]);}
            SaveQueue();
            sync.Cancel();
            search.Cancel();
            // Reconnecting from Songs keeps the section, so its setter won't renew this token.
            search = new();
            generation++;
            Stop();
            Queue.Clear();
            index = -1;
            queueId = playlistId = "";
            SetStationName("");
            Api?.Dispose();
            Api = candidate;
            candidate = null;
            Scope = new(user, machine, lib.Str("key"));
            RefreshDownloadMarkers();
            library = new(Api,Scope);
            var openedLibrary = library;
            LibraryName = lib.Str("title");
            importRoots = MusicImport.Roots(lib);
            var rangeApi = Api;
            Func<string,Track,Task<Mapping?>>? rangeResolver = !demo && owner
                ? (root,track) => ResolveRangeFolder(root,track,rangeApi)
                : null;
            Store.ConfigureRangeFolders(Scope,importRoots,owner,rangeResolver);
            serverName = name;
            owned = canDelete;
            serverOwned = owner;
            allowDownloads=owner || lib.Str("allowSync").ToLowerInvariant() is "1" or "true";
            downloadedPlaylist="";
            writable = owner || lib.Str("allowEdit").ToLowerInvariant() is "1" or "true";
            Playlists = [];
            Changed(nameof(Playlists));
            Caption = LibraryName + "  /  " + name;
            remember?.Invoke();
            if(remote.HasValue && !demo)account.SaveRoute(machine,remote.Value);
            Store.Set("installation", "lastScope", JsonSerializer.Serialize(Scope));
            Store.Set(Scope.Key, "caption", Caption);
            if (name.Length != 0) Store.Set(Scope.Key, "serverName", name);
            RestoreQueue();
            Section = "Songs";
            ClearNavigationHistory();
            LibraryProgress = IsInitializing ? "Preparing your library for first use…" : "Opening saved library…";
            bool cached = await library.PrepareBrowse(Store, ct);
            await Refresh(ct);
            if (retryRefresh) throw new IOException("The first page could not be loaded. Retry connecting to finish setup.");
            SetInitializing(false);
            if (cached) _ = CheckLibraryChanges(openedLibrary, ct);
            if(PlaylistsExpanded())await ReloadPlaylists();
        }
        finally
        {
            candidate?.Dispose();
            if (connection.Token == ct) { LibraryProgress = ""; SetInitializing(false); }
        }
    }

    async Task CheckLibraryChanges(Library openedLibrary, CancellationToken ct)
    {
        try
        {
            if (await openedLibrary.CheckBrowseChanges(ct) && library == openedLibrary)
            {
                if (Section == "Songs" && Selected == null) await Refresh(ct);
                else LibraryProgress = "Library changes found. Reopen Library to refresh this view.";
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (library == openedLibrary) LibraryProgress = "Saved library is ready. Change check failed: " + Message(ex); }
    }

    internal async Task RefreshFileIndex(Plex api, MoveCheck check)
    {
        if(Api!=api || library==null)return;
        await library.UpdateArtistIndex(check.Updated);
        if(Api!=api)return;
        for(int i=0;i<Queue.Count;i++)
            if(check.Updated.TryGetValue(Queue[i].Id,out var track))
                Queue[i]=track with {QueueItem=Queue[i].QueueItem,PlaylistItem=Queue[i].PlaylistItem};
        if(!playingDownload && Current is {} current && check.Updated.TryGetValue(current.Id,out var replacement))
        {
            Current=replacement with {QueueItem=current.QueueItem,PlaylistItem=current.PlaylistItem};
            UpdatePlayer();
        }
        if(Section=="Playlists")await PlaylistRows();
        else if(Section is "Songs" or "Artist" or "Album")await Refresh();
    }

    async Task Sync()
    {
        sync.Cancel();
        sync = new();
        if (library != null) await library.CheckBrowseChanges(sync.Token);
        await Refresh(sync.Token);
    }

    async void ScheduleSearch()
    {
        search.Cancel();
        search = new();
        var ct = search.Token;
        try
        {
            await Task.Delay(180, ct);
            if(queueView!=null)FilterQueue();else await Refresh(ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Status = Message(ex); }
    }

    Task<SongPage> ReadPage(int offset,CancellationToken ct)
    {
        if(Section!="Playlists")return Library.Songs(offset,order,descending,SearchText,ct,SearchField);
        var browser=playlistBrowser ?? throw new IOException("Reopen the playlist to continue.");
        var query=SearchText;var sort=playlistSort;var reverse=playlistDescending;
        return Task.Run(()=>browser.Read(offset,query,sort,reverse,ct),ct);
    }

    public async Task Refresh(CancellationToken ct = default)
    {
        if(Section is "Artist" or "Album" && creditPage!=null){await LoadCredit(creditPage);return;}
        if (!Ranged || Api==null || Section=="Playlists" && playlistBrowser==null) return;
        var sectionAtStart=Section;
        using var request=Section=="Playlists" ? CancellationTokenSource.CreateLinkedTokenSource(ct,playlistRead!.Token) : null;
        if(request!=null)ct=request.Token;
        int generation=++readGeneration;
        scrolling.Cancel();
        RangeStatus("");
        RefreshStatus(Section=="Playlists" ? (SearchText.Length==0?"Loading playlist…":"Searching playlist…") : startupRows!=null?"Refreshing library…":"Loading tracks…");
        var api=Api;
        var column=order;
        var reverse=descending;
        var query=SearchText;
        SongPage page;
        try { page=await ReadPage(0,ct); }
        catch(Exception ex)
        {
            if (generation==readGeneration && Api==api && Section==sectionAtStart){
                if(ct.IsCancellationRequested)RefreshStatus("");
                else RefreshStatus("Couldn’t load tracks. "+BrowseFailure(ex),true);
            }
            return;
        }
        if (generation!=readGeneration || Api!=api || Section!=sectionAtStart || ct.IsCancellationRequested) return;
        RefreshStatus("");
        if (Section=="Songs" && string.IsNullOrWhiteSpace(query))
        {
            Store.SaveLaunchSongs(Scope,column,reverse,page);
            CollectionCount=page.Total is {} total ? $"{total:N0} in library" : "";
            Changed(nameof(CollectionCount));
        }
        if(Section=="Songs" && startupRows!=null && Rows==startupRows && column==startupOrder && reverse==startupDescending && query=="")
        {
            var rows=startupRows;
            startupRows=null;
            rows.Apply(0,page,viewportFirst,IsRowSelected);
            if(viewportLast>=SongPage.Size)await Viewport(viewportFirst,viewportLast);
        }
        else
        {
            startupRows=null;
            var rows=new SongRows();
            rows.Apply(0,page,0,IsRowSelected);
            Show(rows);
        }
        Status=page.Total is int count ? $"{count:N0} tracks" : "Connected to Plex";
    }

    (SongRows Rows,int First,int Last)? loadingRange;
    public async Task Viewport(int first,int last)
    {
        viewportFirst=first;viewportLast=last;
        if(Api==null || !Ranged || Rows is not SongRows rows || rows.Count==0)return;
        first=Math.Clamp(first,0,rows.Count-1);last=Math.Clamp(last,first,rows.Count-1);
        int start=first-first%SongPage.Size,end=last-last%SongPage.Size;
        if(loadingRange==(rows,start,end) && !scrolling.IsCancellationRequested)return;
        scrolling.Cancel();scrolling=new();
        var ct=scrolling.Token;
        var seq=readGeneration;
        loadingRange=(rows,start,end);
        try
        {
            for(int offset=start;offset<=end;offset+=SongPage.Size)
            {
                if(rows.HasPage(offset))continue;
                RangeStatus($"Loading tracks {offset+1:N0}–{Math.Min(offset+SongPage.Size,rows.Count):N0}…");
                var page=await ReadPage(offset,ct);
                if(ct.IsCancellationRequested || seq!=readGeneration || !Ranged || rows!=Rows)return;
                rows.Apply(offset,page,first,IsRowSelected);
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { }
        catch(Exception ex)
        {
            if(!ct.IsCancellationRequested && seq==readGeneration && rows==Rows && Ranged)
                RangeStatus("Couldn’t load tracks. "+BrowseFailure(ex),true);
        }
        finally{
            if(scrolling.Token==ct){
                loadingRange=null;
                if(!retryRange || rows.HasPage(start) && rows.HasPage(end))RangeStatus("");
            }
        }
    }

    public async Task<Cue> ReadCue(Scope scope,Track track,CancellationToken ct=default)
    {
        if(Api==null)
        {
            var (cue,verify)=await Store.FindCueAsync(scope,track,ct);
            return verify ? new Cue() : cue;
        }
        return await new Library(Api,scope).PlaybackCue(Store,track,ct);
    }

    void Show(IReadOnlyList<Track> list)
    {
        var previousView = queueView;
        Rows = list;
        queueView=ReferenceEquals(list,Queue)?new System.Windows.Data.ListCollectionView(Queue):(Section=="Downloads" || IsMusicPage || Section=="Up Next")?new System.Windows.Data.ListCollectionView(list.ToArray()):null;
        FilterQueue();
        Changed(nameof(Rows));Changed(nameof(DisplayRows));
        // DataGrid clears the old view's sorting while switching ItemsSource.
        // Keep that view usable until WPF has processed its binding updates,
        // then unsubscribe it from the queue rather than retaining old views.
        if (previousView != null)
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle,
                new Action(previousView.DetachFromSourceCollection));
    }

    void FilterQueue()
    {
        if(queueView==null)return;
        var words=MusicSearch.Words(SearchText);
        queueView.Filter=words.Length==0 ? null : item=>MusicSearch.Matches((Track)item,words);
    }

    public async Task Sort(string col)
    {
        if(Section=="Playlists"){
            playlistDescending=col==playlistSort && !playlistDescending;playlistSort=col;
            await Refresh();return;
        }
        descending = col == order && !descending;
        order = col;
        var direction = descending;
        await Refresh();
        if (order == col && descending == direction)
            Store.Set("installation", "songSort", $"{col}|{(direction ? "desc" : "asc")}");
    }

    void Stop()
    {
        ClearQueueAudio();
        resumePosition=null;
        playback.Cancel();
        timer.Stop();
        timer.Interval = TimeSpan.FromSeconds(1);
        audio.Stop();
        Current = null;
        external = null;
        UpdatePlayer();
    }

    void UpdatePlayer()
    {
        if (cast.DeviceName != null || shownDevice != null)
        {
            RefreshSpeaker();
            speakerRemoteSnapshot = cast.Remote;
            speakerIndexSnapshot = cast.CurrentIndex;
            speakerQueueSnapshot = cast.Songs;
            speakerPlayingSnapshot = cast.Playing;
            Changed(nameof(CanVolume));
            Changed(nameof(Volume));
            Changed(nameof(IsShuffleEnabled));
            Changed(nameof(ShuffleLabel));
            Changed(nameof(SpeakerQueueRow));
        }
        foreach (
            var n in new[]
            {
                nameof(PlayingTrackId),
                nameof(PlayingQueueIndex),
                nameof(Playing),
                nameof(TransportAction),
                nameof(Now),
                nameof(Byline),nameof(PlayerFormat),
                nameof(Position),
                nameof(Maximum),
                nameof(Minimum),
                nameof(ClipClock),
                nameof(Seekable),
                nameof(Clock),
            }
        )
            Changed(n);
    }

    int localStarts;
    async Task Start(Track track, bool full = false, Uri? uri = null, Cue? preview = null,long? fromPosition=null)
    {
        if(ChangingPlayer || OnAssistant)throw new IOException("Switch to this computer first.");
        ++RouteVersion;
        localStarts++;
        try { await StartLocal(track,full,uri,preview,fromPosition); }
        finally { localStarts--; }
    }

    async Task StartLocal(Track track, bool full, Uri? uri, Cue? preview, long? fromPosition)
    {
        if(cast.DeviceName!=null)await cast.Control("stop");
        bool navMusic=IsNav(track.Id);
        if(navMusic)uri=await NavPlayback(track);
        bool localMusic=Store.IsLocal(track);
        if(localMusic)
        {
            track=Store.LocalTrack(track.Id);
            if(!File.Exists(track.FilePath))throw new IOException("The local audio file is missing: "+track.FilePath);
            uri=new Uri(track.FilePath);
        }
        var download=uri==null ? Downloads.Get(track.Id) : null;
        if(download!=null && download.Track.Identity!=track.Identity)download=null;
        if(download!=null)uri=new Uri(download.File);
        if (uri == null && Api == null)
            throw new IOException("Connect to the selected Plex library for playback.");
        warmingEnabled = false;
        nextShufflePage = null;
        CachedAudio? cached = null;
        if (preview != null || track.Guid == "nav-radio" || uri != null && !navMusic && !uri.IsFile)
            queueAudio.Clear();
        else if (navMusic)
            cached = queueAudio.Take(null, Scope, NavServer, track.Id);
        else if (uri == null && (string.IsNullOrEmpty(track.LibraryId) || track.LibraryId == Scope.Library))
            cached = queueAudio.Take(Api, Scope, null, track.Id);
        _ = Report("stopped");
        playback.Cancel();
        playback = new();
        var ct = playback.Token;
        resumePosition=null;
        audio.Stop();
        Current = null;
        external = null;
        timer.Stop();
        timer.Interval = TimeSpan.FromSeconds(1);
        UpdatePlayer();
        if (uri == null)
        {
            if (cached != null && (cached.Track is not { } hit || hit.Id != track.Id || hit.Identity != track.Identity))
                cached = null;
            var fresh = cached?.Track ?? await Api!.Fresh(track.Id, ct);
            if (fresh.Identity != track.Identity)
                throw new IOException(
                    "The media part has changed. Sync and select the recording again."
                );
            track = fresh with { QueueItem = track.QueueItem, PlaylistItem = track.PlaylistItem };
        }
        var cueScope = track.LibraryId is { Length: > 0 } ? Scope with { Library = track.LibraryId } : Scope;
        var cue =
            full || localMusic || uri?.IsFile == false
                ? new Cue()
                : preview
                    ?? (download == null ? await ReadCue(cueScope, track, ct)
                        : (await Store.FindCueAsync(cueScope, track, ct, download.Cue)).Cue);
        if (track.Duration > 0)
            cue.Validate(track.Duration);
        if (cached != null)
            await audio.StartCached(track, cue, navMusic ? null : Api, uri, cached, ct);
        else
            await audio.Start(track, cue, Api, uri, ct);
        ct.ThrowIfCancellationRequested();
        if(fromPosition is long ms && ms>(cue.Start??0) && ms<(cue.End??track.Duration))audio.Seek(ms);
        if(localMusic)Store.RecordLocalPlay(track.Id);
        playingDownload=download!=null || localMusic || navMusic;
        external = playingDownload ? null : uri;
        currentQueue = queueId;
        activeCue = cue;
        previewing = preview != null;
        Current = track;
        if(!previewing && external==null)RememberShuffleTrack();
        warmingEnabled = true;
        WarmQueue();
        UpdatePlayer();
        timer.Start();
        nextReport = DateTime.UtcNow.AddSeconds(10);
        Status = audio.Route;
        if(playingDownload && !navMusic){Artwork=null;Changed(nameof(Artwork));}
        else _ = LoadArt(track, ct);
    }

    async Task LoadArt(Track track, CancellationToken ct)
    {
        Artwork = null;
        Changed(nameof(Artwork));
        if (Api == null && !IsNav(track.Id) || track.Thumb == "")
            return;
        try
        {
            var image = IsNav(track.Id) ? await DecodeCover(await NavImage(track.Thumb,ct),ct,false) : await Thumbnail(Api!, track.Thumb, ct);
            ct.ThrowIfCancellationRequested();
            if(cast.DeviceName!=null && ct==playback.Token)return;
            Artwork = image;
            Changed(nameof(Artwork));
        }
        catch (Exception)
        { /* A missing cover does not change playback. */
        }
    }

    internal static async Task<System.Windows.Media.Imaging.BitmapImage> Thumbnail(Plex api, string key, CancellationToken ct, bool albumCover = false)
    {
        return await DecodeCover(await api.Thumbnail(key,ct,albumCover),ct,albumCover);
    }

    internal static Task<System.Windows.Media.Imaging.BitmapImage> DecodeCover(byte[] bytes,CancellationToken ct,bool albumCover)
    {
        return Task.Run(
            () =>
            {
                using var stream = new MemoryStream(bytes);
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit();
                if (!albumCover) bmp.DecodePixelWidth = 96;
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.StreamSource = stream;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            },
            ct
        );
    }

    public Task Preview(Track t, Cue cue) => Start(t, preview: cue);

    Task<Track[]> SelectedTracks(bool allowLocal=false) => ResolveTracks(Selection(),allowLocal);

    async Task<Track[]> ResolveTracks(Track[] tracks,bool allowLocal=false)
    {
        if(!allowLocal && tracks.Any(t=>Store.IsLocal(t)||IsNav(t.Id)))throw new IOException("Choose tracks from the Plex library.");
        if(Api==null && restoring!=null && !IsMusicPage && Section!="Downloads")await restoring;
        var rows=Rows;
        var generation=readGeneration;
        foreach(var group in tracks.Select((track,i)=>(track,i)).Where(x=>x.track is SongRows.Placeholder)
            .GroupBy(x=>((SongRows.Placeholder)x.track).Position / SongPage.Size))
        {
            var offset=group.Key*SongPage.Size;
            var page=await ReadPage(offset,search.Token);
            if(rows!=Rows || generation!=readGeneration)throw new IOException("Select the tracks again in the current view.");
            foreach(var (track,i) in group)
            {
                int local=((SongRows.Placeholder)track).Position-offset;
                if(local>=page.Tracks.Count)throw new IOException("The library changed. Select the tracks again.");
                tracks[i]=page.Tracks[local];
            }
        }
        if(Section=="Playlists" && tracks.Any(t=>t.Id==""))throw new IOException("This entry is unavailable.");
        return tracks;
    }

    public async Task PlayExpanded(int position, object item)
    {
        var api=Api;
        int version=RouteVersion;
        Track[]? album=null;
        if(item is AlbumSong song)
        {
            var id=PlayingAlbumId;
            album=IsNav(id)?await NavServer.Tracks(id,false,default):await Library.ReadAlbumQueue(id,default);
            if(api!=Api || id!=PlayingAlbumId || version!=RouteVersion)return;
            position=Array.FindIndex(album,t=>t.Id==song.Id);
            if(position<0)throw new IOException("The album changed. Select the track again.");
        }
        if(ChangingPlayer)return;
        if(OnAssistant)
        {
            if(!SpeakerAvailable)throw new IOException("The player isn’t available.");
            if(album!=null)await SendQueue(CastDevice!,album,position);
            else if(Equals(cast.Songs.ElementAtOrDefault(position),item))await cast.Control("index",position);
            UpdatePlayer();return;
        }
        if(cast.DeviceName!=null)
        {
            var songs=album==null ? cast.Songs.Skip(position).ToArray() : album.Skip(position).Select(CastSong.From).ToArray();
            var scope=Scope;
            var device=CastDevice!;
            await Task.Run(()=>cast.Start(device,api!,scope,songs,0));
            UpdatePlayer();return;
        }
        if(album!=null)
        {
            Queue.Clear();foreach(var track in album)Queue.Add(track);
            queueId="";SetStationName("");
        }
        else if((uint)position>=Queue.Count || !ReferenceEquals(item,Queue[position]))return;
        index=position;await Start(Queue[index]);
    }

    async Task PlaySelection(bool full)
    {
        int version=RouteVersion;
        int selectedRow=SelectedIndex();
        var selected = await SelectedTracks(allowLocal:true);
        if (selected.Length == 0 || ChangingPlayer || version!=RouteVersion)
            return;
        if(OnAssistant)
        {
            if(Section=="Up Next")
            {
                int row=Array.FindIndex(speakerRows,t=>ReferenceEquals(t,Selected));
                if(row>=0)await PlayExpanded(row,speakerSongs[row]);
            }
            else if(Section=="Playlists" && selected.Length==1)
            {
                var (tracks,at)=await ReadSpeakerPlaylist(selected[0],selectedRow);
                if(version==RouteVersion && OnAssistant)await SendQueue(CastDevice!,tracks,at);
            }
            else if((Section=="Downloads" || IsMusicPage) && selected.Length==1)
            {
                var rows=DisplayRows.Cast<Track>().ToArray();
                await SendQueue(CastDevice!,rows,Array.IndexOf(rows,selected[0]));
            }
            else await SendQueue(CastDevice!,selected,0);
            return;
        }
        if (Section == "Up Next")
        {
            index = SelectedQueueIndex();
            if (index < 0)
                return;
        }
        else
        {
            Queue.Clear();
            if((Section=="Downloads" || IsMusicPage ||
                IsShuffleEnabled && (Section is "Artist" or "Album")) && selected.Length==1){
                foreach(Track t in DisplayRows)Queue.Add(t);
                index=SelectedIndex();
                if(index<0 || index>=Queue.Count)index=Queue.IndexOf(selected[0]);
            }else{
                foreach(var t in selected)Queue.Add(t);
                index=0;
            }
            queueId = "";
            SetStationName("");
            if(selected.Length==1 && (Section is "Songs" or "Playlists"))
            {
                var sourceLibrary=Library;
                var query=SearchText;
                var field=SearchField;
                var sort=Section=="Playlists" ? playlistSort : order;
                var reverse=Section=="Playlists" ? playlistDescending : descending;
                var browser=Section=="Playlists" ? new PlaylistBrowser(sourceLibrary,playlistId) : null;
                shufflePage=browser==null
                    ? (offset,ct)=>sourceLibrary.Songs(offset,sort,reverse,query,ct,field)
                    : (offset,ct)=>browser.Read(offset,query,sort,reverse,ct);
                shuffleOffset=0;
                shuffleSourceTrack=selected[0];
                shuffleSourceSkipped=false;
            }
        }
        await Start(Queue[index], full);
    }

    bool ShuffleExhausted => shuffleHistoryIndex + 1 >= shuffleHistory.Count && shufflePlan.Count == 0 &&
        !Enumerable.Range(0, Queue.Count).Any(i => i != index && !shuffleVisited.Contains(i));

    // Keep lazy library/playlist pages private until Next. Turning shuffle off
    // before then must leave a single-song selection as a single-song queue.
    async Task<ShuffleBatch> ReadShufflePage()
    {
        var source = shuffleSourceTrack;
        bool skipped = shuffleSourceSkipped;
        var page = await shufflePage!(shuffleOffset, playback.Token);
        var tracks = new List<Track>();
        foreach (var track in page.Tracks)
        {
            if (!skipped && source != null && track.Id == source.Id &&
                (string.IsNullOrEmpty(source.PlaylistItem) || track.PlaylistItem == source.PlaylistItem))
            {
                skipped = true;
                continue;
            }
            if (track.Id != "") tracks.Add(track);
        }
        var order = Enumerable.Range(0, tracks.Count).ToArray();
        Random.Shared.Shuffle(order);
        return new(tracks.ToArray(), order, page.Tracks.Count, page.More, skipped);
    }

    async Task WarmShufflePage()
    {
        var pending = nextShufflePage ??= ReadShufflePage();
        try
        {
            var page = await pending;
            if (pending == nextShufflePage && warmingEnabled && cast.DeviceName == null)
                WarmTracks(page.Order.Select(i => page.Tracks[i]));
        }
        catch (Exception)
        {
            if (pending == nextShufflePage) nextShufflePage = null;
        }
    }

    async Task<bool> LoadShufflePage()
    {
        int version=RouteVersion;
        while(shufflePage is {} read)
        {
            var pendingPlayback=playback;
            int pendingIndex=index, pendingCount=Queue.Count;
            var pendingTrack=Current;
            var page=await (nextShufflePage ?? ReadShufflePage());
            if(version!=RouteVersion || ChangingPlayer || shufflePage!=read || playback!=pendingPlayback || index!=pendingIndex ||
                Queue.Count!=pendingCount || Current!=pendingTrack || !IsShuffleEnabled)return false;
            nextShufflePage = null;
            shuffleOffset+=page.Count;
            shuffleSourceSkipped = page.SourceSkipped;
            if(!page.More || page.Count==0)shufflePage=null;
            foreach(var track in page.Tracks)Queue.Add(track);
            foreach(int i in page.Order)shufflePlan.Enqueue(pendingCount + i);
            if(Queue.Count>pendingCount)return true;
        }
        return true;
    }

    int SelectedQueueIndex()
    {
        int row = SelectedIndex();
        if(row>=0 && queueView != null){
            if(row>=queueView.Count)return -1;
            var selected=queueView.GetItemAt(row);
            int occurrence=0;
            for(int i=0;i<row;i++)
                if(ReferenceEquals(queueView.GetItemAt(i),selected))occurrence++;
            for(int i=0;i<Queue.Count;i++)
                if(ReferenceEquals(Queue[i],selected) && occurrence--==0)return i;
            return -1;
        }
        if (row >= 0 && row < Queue.Count && ReferenceEquals(Queue[row], Selected)) return row;
        return Selected == null ? -1 : Queue.IndexOf(Selected);
    }

    async Task Advance(int step, bool ended = false)
    {
        if (ChangingPlayer || cast.DeviceName != null) return;
        int version=RouteVersion;
        if (ended && previewing)
        {
            await Report("stopped");
            if (version==RouteVersion) Stop();
            return;
        }
        if (external != null)
        {
            if (ended && !external.IsFile && Current != null && reconnects++ < 2)
            {
                var url = external;
                var track = Current;
                var ct = playback.Token;
                await Task.Delay(TimeSpan.FromSeconds(reconnects), ct);
                if(version!=RouteVersion)return;
                await Start(track, true, url);
                return;
            }
            if (ended)
                Stop();
            return;
        }
        if (ended && Repeat && Current != null)
        {
            await Start(Current);
            return;
        }
        int next = index + step;
        if(IsShuffleEnabled)
        {
            RememberShuffleTrack();
            if(step>0 && ShuffleExhausted)
            {
                if(!await LoadShufflePage() || version!=RouteVersion)return;
            }
            if(step<0)
            {
                next=-1;
                while(shuffleHistoryIndex>0)
                {
                    next=shuffleHistory[--shuffleHistoryIndex];
                    if(next>=0)break;
                }
                if(next<0)return;
            }
            else
            {
                next=-1;
                while(shuffleHistoryIndex+1<shuffleHistory.Count)
                {
                    next=shuffleHistory[++shuffleHistoryIndex];
                    if(next>=0)break;
                }
                if(next<0)
                {
                    next = shufflePlan.TryDequeue(out var planned) ? planned : ShuffleCandidates().FirstOrDefault(Queue.Count);
                }
            }
        }
        if (next >= Queue.Count && !sonicRadio && queueId != "" && Queue.Count > 0 && Queue.Count < stationLimit)
        {
            var last = string.IsNullOrEmpty(radioCursor) ? Queue[^1].QueueItem : radioCursor;
            var pendingQueue=queueId;
            var pendingIndex=index;
            var pendingPlayback=playback;
            var pendingTracks=Queue.ToArray();
            var window=await Library.ContinueQueue(queueId,last,stationLimit);
            if(version!=RouteVersion || queueId!=pendingQueue || index!=pendingIndex || playback!=pendingPlayback ||
                Queue.Count!=pendingTracks.Length ||
                pendingTracks.Where((track,i)=>!ReferenceEquals(track,Queue[i])).Any())return;
            var batch = window
                .Items("Metadata")
                .Select(Track.Read)
                .ToList();
            int anchor = batch.FindIndex(t => t.QueueItem == last);
            if (anchor >= 0) radioCursor=batch[^1].QueueItem;
            if (anchor >= 0)
                foreach (var t in batch.Skip(anchor + 1))
                    if (Queue.Count < stationLimit && t.QueueItem != "" && !Queue.Any(q => q.QueueItem == t.QueueItem))
                        Queue.Add(t);
        }
        if (next >= Queue.Count)
        {
            var currentPlayback = playback;
            await Report("stopped");
            if (version==RouteVersion && currentPlayback == playback) Stop();
            return;
        }
        if (next < 0)
            return;
        index = next;
        await Start(Queue[index]);
    }

    public async Task ReloadPlaylists()
    {
        if (Api == null) return;
        var api = Api;
        var entries = (await Library.Playlists()).Select(p => new PlaylistEntry(p.Str("ratingKey"), p.Str("title"),
            p.Str("smart").ToLowerInvariant() is "1" or "true")).ToList();
        if (api != Api) return;
        Playlists = entries;
        Changed(nameof(Playlists));
        Changed(nameof(ViewTitle));
    }

    public async Task OpenPlaylist(string id)
    {
        if (restoring is { IsCompleted: false }) await restoring;
        if (initializing) return;
        playlistId = id;playlistSort="";playlistDescending=false;
        Section = "Playlists";
        searchText="";Changed(nameof(SearchText));
        Show([]);
        await PlaylistRows();
    }

    async Task<string?> WritePlaylistTracks(Plex? api, Library library, string? id, string name, Track[] tracks)
    {
        foreach (var track in tracks)
        {
            if (api != Api) throw new OperationCanceledException();
            var result = await library.AddToPlaylist(id,name,track);
            id ??= result.Items("Metadata").Single().Str("ratingKey");
        }
        return id;
    }

    public async Task AppendToPlaylist(PlaylistEntry entry, Track[] selection)
    {
        var api = Api;
        var library = Library;
        var tracks = await ResolveTracks(selection);
        if (tracks.Any(t => t.Id.Length == 0)) throw new IOException("This track is unavailable.");
        Status = $"Adding to {entry.Name}…";
        try { await WritePlaylistTracks(api,library,entry.Id,entry.Name,tracks); }
        finally
        {
            if (Api == api && Section == "Playlists" && playlistId == entry.Id) await PlaylistRows();
        }
        if (Api == api) Status = $"Added {tracks.Length:N0} {(tracks.Length == 1 ? "track" : "tracks")} to {entry.Name}";
    }

    public async Task DeletePlaylist(PlaylistEntry entry)
    {
        if (MessageBox.Show($"Remove the playlist “{entry.Name}”? Its tracks stay in your library.",
                "Remove playlist", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        await Library.DeletePlaylist(entry.Id);
        if (playlistId == entry.Id && Section == "Playlists")
            await Run("Songs");
        await ReloadPlaylists();
    }

    async Task PlaylistRows()
    {
        playlistRead?.Cancel();playlistRead?.Dispose();playlistRead=new();
        playlistBrowser=new(Library,playlistId);
        scrolling.Cancel();Show([]);
        await Refresh();

    }

    public IReadOnlyList<RadioOption> Stations { get; private set; } = [];
    public string RadioMessage { get; private set; } = "";
    int stationRequest;

    async Task BrowseRadio(bool byArtist)
    {
        var artist = byArtist ? Selected ?? throw new IOException("Select a track by this artist.") : null;
        var request = ++stationRequest;
        var api = Api;
        RadioMessage = "Loading stations…";
        Stations = [];
        Section = "Radio";
        Show([]);
        try
        {
            var stations = await Library.RadioStations(artist);
            if (request != stationRequest || Section != "Radio" || api != Api) return;
            Stations = stations;
            RadioMessage = stations.Count == 0 ? "Plex returned no stations for this artist." : "";
        }
        catch (Exception ex)
        {
            if (request != stationRequest || Section != "Radio" || api != Api) return;
            RadioMessage = Message(ex);
        }
        Changed(nameof(Stations));
    }

    public Task<List<RadioChoice>> RadioChoices(RadioOption option) => Library.RadioChoices(option, null);

    int radioPlayRequest;
    public void CancelPendingStation() => ++radioPlayRequest;
    public async Task PlayRadio(RadioOption option, IReadOnlyList<string> choices)
    {
        int version=RouteVersion;
        var api = Api;
        int request = ++radioPlayRequest;
        int browse = stationRequest;
        string originSection = Section;
        int limit=Store.GeneratedTrackCount;
        var q = await Library.StartRadio(option, choices, null, limit);
        if (api != Api || Section != originSection || browse != stationRequest || request != radioPlayRequest || version!=RouteVersion || ChangingPlayer) return;
        var entries = q.Items("Metadata").Take(limit).Select(Track.Read).ToList();
        if (entries.Count == 0)
            throw new IOException("Plex returned an empty station.");
        if(OnAssistant){await SendQueue(CastDevice!,entries,0);await Run("Up Next");return;}
        Queue.Clear();
        foreach (var t in entries)
            Queue.Add(t);
        index = 0;
        queueId = q.Str("playQueueID");
        SetStationName(option.Name,option.Kind=="sonic",limit);
        Section = "Up Next";
        Show(Queue);
        await Start(Queue[0]);
    }

    async Task Shuffle(string command)
    {
        int version=RouteVersion;
        var library=Library;
        var section=Section;
        var playlist=playlistId;
        int request=++radioPlayRequest;
        var source=command=="Shuffle artist" ? "artist" : "library";
        var key=source=="artist" ? (await SelectedTracks()).Single().ArtistId : "";
        var tracks=await library.ShuffleCollection(Store,source,key);
        if(library!=this.library || request!=radioPlayRequest || Section!=section || playlistId!=playlist || version!=RouteVersion || ChangingPlayer)return;
        if(OnAssistant){await SendQueue(CastDevice!,tracks,0);await Run("Up Next");return;}
        Queue.Clear();
        foreach(var track in tracks)Queue.Add(track);
        index=0;queueId="";SetStationName("");
        Section="Up Next";Show(Queue);
        await Start(Queue[0]);
    }

    public async Task Run(string cmd)
    {
        if(cmd=="Shuffle"){
            if(OnAssistant){await cast.Control("shuffle",IsShuffleEnabled?0:1);UpdatePlayer();}
            else IsShuffleEnabled=!IsShuffleEnabled;
            return;
        }
        if (initializing && cmd is not ("Cancel" or "Plex connection…")) return;
        if (restoring is { IsCompleted: false } && cmd is not ("Cancel" or "Plex connection…")) await restoring;
        switch (cmd)
        {
            case "Add source…": await AddSource();break;
            case NavSongs:case NavRadio: await OpenNav(cmd);break;
            case "Google Cast…":
                int version=RouteVersion;
                Status="Looking for Google Cast devices…";
                var speakers=(await cast.Discover()).Where(s=>s.Provider=="Chromecast" && s.Available).ToArray();
                if(speakers.Length==0)throw new IOException("No Google Cast devices found. Check that your device is on the same network.");
                var chosen=speakers[Dialogs.Choose("Play on Google Cast",speakers.Select(s=>s.Name).ToArray())];
                if(version==RouteVersion)await CastTo(chosen);
                break;
            case "Resume on speaker": await SetSpeakerPlaying(true);break;
            case "Pause on speaker": await SetSpeakerPlaying(false);break;
            case "Previous on speaker": await cast.Control("previous");break;
            case "Next on speaker": await cast.Control("next");break;
            case "Mute": case "Unmute": await cast.Control("mute",cmd=="Mute"?1:0);UpdatePlayer();break;
            case "Repeat off": case "Repeat one": case "Repeat all":
                await cast.Control("repeat",cmd=="Repeat off"?0:cmd=="Repeat one"?1:2);UpdatePlayer();break;
            case "Stop casting": case "Disconnect": case "Play on this computer": await LeaveSpeaker(cmd);break;
            case "Local library": case "Local playlists": case "New local playlist…": case "Add local audio files…":
            case "Add to local playlist…": case "Remove from local playlist": case "Remove from Local library…": case "Delete local playlist…":
                await LocalMusicAction(cmd);break;
            case "Downloads": OpenDownloads(true); break;
            case "Download playlist": await DownloadPlaylist(new(playlistId,ViewTitle)); break;
            case "Download selected tracks": await DownloadMusic((await SelectedTracks()).Select(t=>t.Id)); break;
            case "Remove downloaded playlist…":
                if (MessageBox.Show("Remove this downloaded playlist? Tracks saved separately or in other playlists stay on this device.", "Downloads", MessageBoxButton.OKCancel)==MessageBoxResult.OK)
                { Downloads.RemovePlaylist(downloadedPlaylist); RefreshDownloadMarkers(); downloadedPlaylist=""; OpenDownloads(false); }
                break;
            case "Remove downloads…":
                var remove=(await SelectedTracks()).Select(t=>t.Id).ToArray();
                if (MessageBox.Show($"Remove {remove.Length} downloaded tracks from this device?", "Remove downloads", MessageBoxButton.OKCancel)==MessageBoxResult.OK)
                { Downloads.Remove(remove); RefreshDownloadMarkers(); OpenDownloads(false); }
                break;
            case "Plex connection…":
                await OpenPlex();
                break;
            case "Cancel":
                connection.Cancel();
                sync.Cancel();
                break;
            case "Choose import folder…":
            case "Import music…":
                await ImportMusic(cmd == "Choose import folder…");
                break;
            case "Sync":
                await Sync();
                break;
            case "Songs":
                bool leavingPage=Section!="Songs";
                Section = "Songs";
                if(leavingPage)Show([]);
                await Refresh();
                break;
            case "New playlist":
            case "Add to playlist":
                var library = Library;
                var api = Api;
                var tracks = await SelectedTracks();
                if (tracks.Length == 0 && cmd != "New playlist")
                    return;
                string? dest = null,
                    name = "";
                if (cmd == "New playlist")
                {
                    name = Dialogs.Input("New playlist name");
                    if (name.Length == 0) throw new IOException("Enter a playlist name.");
                    if (tracks.Length == 0)
                        dest = (await library.CreatePlaylist(name)).Items("Metadata").Single().Str("ratingKey");
                }
                else
                {
                    var lists = await library.Playlists();
                    var playlistChoice = Dialogs.Choose("Add to playlist",lists.Select(p=>p.Str("title")).Append("New playlist…").ToArray());
                    if (playlistChoice < lists.Count) dest = lists[playlistChoice].Str("ratingKey");
                    else
                    {
                        name = Dialogs.Input("New playlist name");
                        if (string.IsNullOrWhiteSpace(name)) throw new IOException("Enter a playlist name.");
                    }
                }
                dest = await WritePlaylistTracks(api,library,dest,name,tracks);
                if (Api != api) return;
                await ReloadPlaylists();
                if (Api == api) await OpenPlaylist(dest!);
                break;
            case "Remove from playlist":
            {
                if (Section != "Playlists" || Selected == null || Selected.PlaylistItem == "")
                    throw new IOException("Select a playlist entry.");
                var id = playlistId;
                var view = playlistBrowser;
                var removalLibrary = Library;
                var entries = (await SelectedTracks()).Select(t => t.PlaylistItem).Where(item => item != "").Distinct().ToArray();
                if (view != playlistBrowser || Section != "Playlists") return;
                foreach (var entry in entries) await removalLibrary.Remove(id, entry);
                if (view == playlistBrowser && Section == "Playlists") await PlaylistRows();
                break;
            }
            case "Move up":
                if (Section != "Playlists" || Selected == null || Selected.PlaylistItem == "")
                    throw new IOException("Select a playlist entry.");
                {
                    if(playlistSort!="" || !string.IsNullOrWhiteSpace(SearchText))
                        throw new IOException("Reopen the playlist in its original order to move an entry.");
                    var selected=Selected;var view=playlistBrowser;var id=playlistId;
                    int i = SelectedIndex();
                    if (i < 1)
                        return;
                    string after="0";
                    if(i>1){
                        int start=(i-2)/SongPage.Size*SongPage.Size;
                        var page=await ReadPage(start,playlistRead!.Token);
                        if(view!=playlistBrowser || page.Tracks.Count<=i-2-start)return;
                        after=page.Tracks[i-2-start].PlaylistItem;
                        if(after=="")throw new IOException("The previous playlist entry is unavailable.");
                    }
                    await Library.Move(id,selected.PlaylistItem,after);
                }
                await PlaylistRows();
                break;
            case "Radio":
                await BrowseRadio(false);
                break;
            case "Artist radio":
                await BrowseRadio(true);
                break;
            case "Internet radio":
                var urls = JsonSerializer.Deserialize<List<string>>(
                    Store.Get(Scope.Key, "stations") ?? "[]"
                )!;
                int choice = Dialogs.Choose("Internet radio", urls.Append("Add stream…").ToArray());
                string url =
                    choice == urls.Count
                        ? Dialogs.Input("Direct HTTP(S) stream URL")
                        : urls[choice];
                if (
                    !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    || uri.Scheme is not ("http" or "https")
                    || uri.UserInfo != ""
                    || uri.Query.Contains("X-Plex-Token", StringComparison.OrdinalIgnoreCase)
                )
                    throw new IOException(
                        "Enter a direct HTTP(S) radio URL without Plex credentials."
                    );
                if (!urls.Contains(url))
                {
                    urls.Add(url);
                    Store.Set(Scope.Key, "stations", JsonSerializer.Serialize(urls));
                }
                reconnects = 0;
                await Start(External(uri.Host, 0), true, uri);
                break;
            case "Local clip":
                var picker = new Microsoft.Win32.OpenFileDialog
                {
                    Filter = "Audio|*.wav;*.flac;*.m4a;*.mp3",
                };
                if (picker.ShowDialog() != true)
                    return;
                using (var f = TagLib.File.Create(picker.FileName))
                {
                    var local = External(
                        Path.GetFileName(picker.FileName),
                        (long)f.Properties.Duration.TotalMilliseconds
                    );
                    var clipStart = Cue.Parse(Dialogs.Input("Clip start", "0:00"));
                    var clipStop = Dialogs.Input("Clip stop", local.Length);
                    var cue = new Cue(clipStart, clipStop == local.Length ? local.Duration : Cue.Parse(clipStop));
                    cue.Validate(local.Duration);
                    await Start(local, false, new Uri(picker.FileName), cue);
                }
                break;
            case "Up Next":
                Section = cmd;
                Show(OnAssistant ? speakerRows : Queue);
                break;
            case "Play":
            case "Play full track once":
                await PlaySelection(cmd != "Play");
                break;
            case "Stop":
                if(cast.DeviceName!=null){await Run("Stop casting");break;}
                ClearQueueAudio();
                if(audio.Playing)audio.Toggle();
                if(Seekable)Seek(Minimum);
                UpdatePlayer();
                break;
            case "Toggle":
                if(ChangingPlayer)break;
                if(OnAssistant){await SetSpeakerPlaying(!Playing);break;}
                if(cast.DeviceName!=null){await cast.Control("toggle");break;}
                if(resumePosition is long savedPosition && Current is {} savedTrack)
                {
                    try { await Start(savedTrack,fromPosition:savedPosition); }
                    catch when(Current==null && !playback.IsCancellationRequested)
                    {
                        Current=savedTrack; resumePosition=savedPosition; UpdatePlayer(); throw;
                    }
                    break;
                }
                if (Current == null && Selected == null && Queue.Count > 0)
                {
                    index = Math.Clamp(index, 0, Queue.Count-1);
                    await Start(Queue[index]);
                }
                else if (Current == null)
                    await PlaySelection(false);
                else
                {
                    audio.Toggle();
                }
                break;
            case "Next":
            case "Ended":
            case "Previous":
                if(cast.DeviceName!=null){if(cmd!="Ended")await cast.Control(cmd=="Previous"?"previous":"next");break;}
                await Advance(cmd == "Previous" ? -1 : 1, cmd == "Ended");
                break;
            case "Add to Queue":
            case "Play Next":
                int route=RouteVersion;
                var additions=await SelectedTracks(allowLocal:true);
                if(route==RouteVersion)await QueueTracks(additions,cmd=="Play Next");
                break;
            case "Remove from queue":
                if (OnAssistant || Section != "Up Next" || Selected == null)
                    throw new IOException("Select an entry in Up Next.");
                int pos = SelectedQueueIndex();
                if (pos >= 0)
                {
                    Queue.RemoveAt(pos);
                    if (pos <= index)
                        index--;
                }
                break;
            case "Library Shuffle":
            case "Shuffle artist":
                await Shuffle(cmd);
                break;
            case "Sonically similar radio":
                var seed = (await SelectedTracks()).Single();
                await PlayRadio(new("sonic", "", seed.Title + " Radio"), [seed.Id]);
                break;
            case "Edit…":
                var metadataApi = Api!;
                var metadataScope = Scope;
                var editIds = (await SelectedTracks()).Select(t => t.Id).Distinct().ToArray();
                if (!MetadataWindow.ConfirmSelection(editIds.Length)) break;
                var metadata = await TrackMetadata.Open(metadataApi, metadataScope, editIds);
                if (Api != metadataApi || Scope != metadataScope) break;
                var changes = MetadataWindow.Edit(metadata, this);
                if (changes != null && !batchBusy)
                {
                    var tags = TrackMetadata.ArtistTags(changes);
                    var writer = new FileWriter(Store, metadataScope, metadataApi);
                    var paths = new Dictionary<string,string>();
                    int moved = 0;
                    batchBusy=true;
                    BeginEditStatus(tags == null ? "Saving Plex metadata…" : "Checking access to the music folder…");
                    try
                    {
                        if (tags != null) await EnsureFileAccess(metadata.Tracks);
                        async Task WriteTags(Track track,string batch,ArtistRelocation? move)
                        {
                            await Task.Run(() => writer.Write(track,tags!,batch,move,ReportEdit));
                            paths[track.Id]=move?.To ?? track.FilePath;
                            if (move != null) moved++;
                        }
                        try { await metadata.Save(Store,changes,tags == null ? null : WriteTags,ReportEdit); }
                        finally
                        {
                            if(tags!=null && paths.Count>0)
                            {
                                ReportEdit($"Saved {paths.Count} file(s). Moved {moved}. Checking the destination and the old Plex entry…");
                                var check=await metadata.VerifyArtist(tags["ALBUMARTIST"],paths,ReportEdit);
                                await RefreshFileIndex(metadataApi,check);
                                ReportEdit($"Saved {paths.Count} file(s). Moved {moved}. "+check.Message);
                            }
                        }
                        if (tags == null) ReportEdit($"Saved Plex metadata for {metadata.Count} track(s).");
                    }
                    catch (Exception ex) { ReportEdit($"Couldn’t finish saving. {paths.Count} file(s) saved. {Message(ex)}"); throw; }
                    finally { try { if(tags==null && Api==metadataApi)await Sync(); } finally { batchBusy=false; } }
                }
                break;
            case "Song Info":
                var sel = (await SelectedTracks()).DistinctBy(t => t.Id).ToArray();
                if (sel.Any(t => t.LibraryId is { Length: > 0 } && t.LibraryId != Scope.Library))
                    throw new IOException(
                        "Connect to the track’s music library to edit this entry."
                    );
                if (MetadataWindow.ConfirmSelection(sel.Length))
                    new Editor(this, sel, await ReadCue(Scope,sel[0])).ShowDialog();
                break;
            case "Delete tracks from server":
            case "Rename file":
            case "Organize files by artist":
                await BatchFiles(cmd);
                break;
            case "Undo":
            case "Redo":
                await ReplayHistory(cmd == "Redo");
                break;
            case "File access settings…":
                await FileAccessSettings();
                break;
        }
    }

    async Task ImportMusic(bool folderOnly)
    {
        var api = Api ?? throw new IOException("Connect to a Plex music library first.");
        var scope = Scope;
        var ct = connection.Token;
        if (importRoots.Length == 0)
            throw new IOException("Plex didn’t provide any music folders for this library. Check your library access.");
        var root = importRoots.Length == 1 ? importRoots[0] : importRoots[Dialogs.Choose("Import into music folder", importRoots)];
        string? ChooseFolder()
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the local or shared folder for " + root };
            return dialog.ShowDialog(Dialogs.Owner) == true ? dialog.FolderName : null;
        }
        if (folderOnly)
        {
            if (ChooseFolder() is {} chosen)
            {
                Store.Set(scope.Key, "import-folder:" + root, chosen);
                Status = "Import folder saved.";
            }
            return;
        }
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import music", Multiselect = true,
            Filter = "Audio files|" + string.Join(";", MusicImport.Extensions.Select(e => "*" + e))
        };
        if (picker.ShowDialog(Application.Current.MainWindow) != true) return;
        var files = picker.FileNames;
        var mappings = JsonSerializer.Deserialize<Mapping[]>(Store.Get(scope.Key, "mappings") ?? "[]") ?? [];
        var folder = MusicImport.SavedFolder(Store, scope, root, mappings);
        if (folder == null || !Directory.Exists(folder))
        {
            folder = ChooseFolder();
            if (folder == null) return;
        }
        ct.ThrowIfCancellationRequested();
        Store.Set(scope.Key, "import-folder:" + root, folder);
        IProgress<string> progress = new Progress<string>(text => Status = text);
        var result = await MusicImport.Run(api, scope, root, folder, files,
            (i, name) => progress.Report($"Importing {i} of {files.Length} · {name}"), ct);
        if (Api == api && Section == "Songs" && result.Copied > 0) await Sync();
        Status = result.Summary;
        if (result.Errors.Count > 0) Dialogs.Review("Import results", result.Summary, result.Errors, null);
    }

    static Track External(string title, long ms) =>
        new("", title, "", "", "", "", "", 0, 0, 0, ms, "", "", 0, "", []);

    public void Dispose()
    {
        playlistRead?.Cancel();navPageRequest?.Cancel();
        ++RouteVersion;
        coverRequest?.Cancel();
        cast.Dispose();
        SaveQueue();
        scrolling.Cancel();
        sync.Cancel();
        connection.Cancel();
        search.Cancel();
        Stop();
        queueAudio.Dispose();
        Api?.Dispose();
        audio.Dispose();
    }
}
