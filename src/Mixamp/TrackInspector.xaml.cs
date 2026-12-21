using System.Globalization;
using System.Windows.Automation;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace Mixamp;

public sealed class InspectorQueueMarker : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [int index, int playing] ? index == playing ? "▶" : (index + 1).ToString(culture) : "";

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public partial class TrackInspector : UserControl
{
    Session vm = null!;
    Scope scope = null!;
    Plex? api;
    Track? selection, track, playing;
    CancellationTokenSource? request;
    bool detailsRequested, lyricsRequested;

    public TrackInspector()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                (Window.GetWindow(this) as MainWindow)?.RefreshDetails();
                (QueueTab.IsChecked == true ? QueueTab : LyricsTab.IsChecked == true ? LyricsTab : DetailsTab).Focus();
            }
            else Clear();
        };
        Unloaded += (_, _) => Clear();
    }

    void Collapse(object sender, RoutedEventArgs e) => (Window.GetWindow(this) as MainWindow)?.CloseInspector();

    void InspectorKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        Collapse(sender, e);
    }

    void Clear()
    {
        request?.Cancel();
        request?.Dispose();
        request = null;
        selection = track = playing = null;
        detailsRequested = lyricsRequested = false;
        if (More.ContextMenu != null)
        {
            More.ContextMenu.IsOpen = false;
            More.ContextMenu = null;
        }
        Artwork.Fill = null;
        Note.Visibility = Visibility.Visible;
        LyricsText.Text = LyricsMessage.Text = Message.Text = "";
        PlaybackSection.Visibility = Visibility.Collapsed;
        if (!IsVisible)
        {
            QueueRows.ItemsSource = null;
            QueueRows.Tag = null;
            if (vm != null) vm.Queue.CollectionChanged -= QueueChanged;
        }
    }

    internal void Inspect(Session session, Track? item)
    {
        if (!IsVisible) return;
        if (item?.Id.Length == 0) item = null;
        if (request == null)
        {
            vm = session;
            vm.Queue.CollectionChanged += QueueChanged;
        }
        if (request != null && ReferenceEquals(selection, item) && api == vm.Api && scope == vm.Scope)
        {
            if (QueueTab.IsChecked == true) RefreshQueue();
            if (!ReferenceEquals(playing, vm.NowPlayingTrack) && track != null && Store.IsLocal(track))
                ShowStatistics(track);
            playing = vm.NowPlayingTrack;
            return;
        }

        Clear();
        request = new();
        scope = vm.Scope;
        api = vm.Api;
        selection = track = item;
        playing = vm.NowPlayingTrack;
        Details.ScrollToTop();
        Lyrics.ScrollToTop();
        ShowTab();
    }

    // The same rating key can refer to a different track after a server switch.
    bool Current(CancellationToken token) =>
        !token.IsCancellationRequested && IsVisible && scope == vm.Scope && api == vm.Api;

    void TabChanged(object sender, RoutedEventArgs e)
    {
        if (request != null) ShowTab();
    }

    void TabKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        RadioButton[] tabs = [DetailsTab, LyricsTab, QueueTab];
        var i = Array.FindIndex(tabs, t => t.IsChecked == true);
        var next = e.Key switch
        {
            Key.Left => (i + tabs.Length - 1) % tabs.Length,
            Key.Right => (i + 1) % tabs.Length,
            Key.Home => 0,
            Key.End => tabs.Length - 1,
            _ => -1
        };
        if (next < 0) return;
        e.Handled = true;
        tabs[next].IsChecked = true;
        tabs[next].Focus();
    }

    void ShowTab()
    {
        bool queue = QueueTab.IsChecked == true, lyrics = LyricsTab.IsChecked == true;
        Prompt.Text = lyrics ? "Select or play a track to see its lyrics." : "Select or play a track to see its details.";
        Prompt.Visibility = Visible(track == null && !queue);
        Details.Visibility = Visible(track != null && !queue && !lyrics);
        Lyrics.Visibility = Visible(track != null && lyrics);
        QueuePane.Visibility = Visible(queue);
        if (queue) RefreshQueue();
        else if (track != null)
        {
            if (lyrics && !lyricsRequested)
            {
                lyricsRequested = true;
                _ = LoadLyrics(track, request!.Token);
            }
            else if (!lyrics && !detailsRequested)
            {
                detailsRequested = true;
                _ = LoadDetails(track, request!.Token);
            }
        }
    }

    static Visibility Visible(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    async Task LoadDetails(Track item, CancellationToken ct)
    {
        Favorite.IsEnabled = false;
        Favorite.IsChecked = false;
        PlaybackSection.IsEnabled = true;
        ShowTrack(item);
        if (item.Guid == "nav-radio") return;
        try
        {
            Favorite.IsChecked = vm.Store.IsFavorite(scope, item.Id);
            Favorite.ToolTip = Favorite.IsChecked == true ? "Remove from favorites" : "Add to favorites";
            Favorite.IsEnabled = true;
        }
        catch (Exception ex) { Message.Text = Session.Message(ex); }

        if (!Store.IsLocal(item) && !Session.IsNav(item.Id) && api != null)
        {
            try
            {
                var fresh = await new Library(api, scope).InspectorTrack(item.Id, ct);
                if (!Current(ct)) return;
                if (item.Parts.Length > 0 && item.Identity != fresh.Identity)
                    throw new IOException("The recording changed. Sync and select it again.");
                item = fresh with { QueueItem = item.QueueItem, PlaylistItem = item.PlaylistItem };
                track = item;
                ShowTrack(item);
                if (item.Duration > 0) _ = LoadRange(item, ct);
            }
            catch (Exception ex)
            {
                if (!Current(ct)) return;
                Message.Text = Session.Message(ex);
            }
        }
        await LoadArtwork(item, ct);
    }

    async Task LoadArtwork(Track item, CancellationToken ct)
    {
        var library = scope;
        try
        {
            ImageSource? cover = null;
            if (Session.IsNav(item.Id))
            {
                if (item.Thumb.Length == 0) return;
                cover = await Session.DecodeCover(await vm.NavImage(item.Thumb, ct), ct, true);
            }
            else
            {
                if (!Store.IsLocal(item) && api != null && item.Thumb.Length > 0)
                {
                    try { cover = await Session.Thumbnail(api, item.Thumb, ct, albumCover: true); }
                    catch (Exception) when (vm.DownloadedIds.Contains(item.Id)) { /* Try the downloaded file. */ }
                }
                if (cover == null && Current(ct))
                {
                    var bytes = await Task.Run(() => vm.Store.InspectorCover(library, item.Id), ct);
                    if (bytes != null) cover = await Session.DecodeCover(bytes, ct, true);
                }
            }
            if (!Current(ct) || cover == null) return;
            Artwork.Fill = new ImageBrush(cover) { Stretch = Stretch.UniformToFill };
            Note.Visibility = Visibility.Collapsed;
        }
        catch (Exception) { /* Artwork is optional. Keep the music note in the sleeve. */ }
    }

    static void Rows(ItemsControl list, params (string Label, string? Value)[] rows)
    {
        list.ItemsSource = rows.Where(row => !string.IsNullOrWhiteSpace(row.Value))
            .Select(row => new KeyValuePair<string, string?>(row.Label.ToUpperInvariant(), row.Value)).ToArray();
    }

    void ShowTrack(Track item)
    {
        TrackTitle.Text = LyricsTitle.Text = item.Title;
        ArtistName.Text = LyricsArtist.Text = item.ArtistDisplay;
        AlbumName.Text = item.Album;
        ArtistLine.Visibility = Visible(item.ArtistDisplay.Length > 0);
        AlbumLine.Visibility = Visible(item.Album.Length > 0);
        ArtistCredit.Tag = MusicCredit.For(item, "performer");
        AlbumCredit.Tag = MusicCredit.For(item, "album");
        AutomationProperties.SetName(Artwork, "Cover of " + (item.Album.Length > 0 ? item.Album : item.Title));
        Rows(Facts, ("Year", item.Year > 0 ? item.Year.ToString() : null), ("Genre", item.Genre));
        FactsSection.Visibility = Visible(Facts.HasItems);
        Rows(Audio, ("Format", item.Format.ToUpperInvariant()),
            ("Bitrate", item.Bitrate > 0 ? $"{item.Bitrate} kbps" : null),
            ("Duration", item.Duration > 0 ? item.Length : null));
        AudioSection.Visibility = Visible(Audio.HasItems);
        ShowStatistics(item);
        FilePath.Text = string.Join(Environment.NewLine, item.Parts.Select(p => p.File).Where(f => f.Length > 0));
        PathRow.Visibility = Visible(FilePath.Text.Length > 0);
        var source = Store.IsLocal(item) ? "Local" : Session.IsNav(item.Id) ? "Navidrome" :
            vm.DownloadedIds.Contains(item.Id) ? "Plex · Downloaded" : "Plex";
        var size = item.Parts.Length > 0 && item.Parts.All(p => p.Size > 0) ? FileSize(item.Parts.Sum(p => p.Size)) : null;
        Rows(FileFacts, ("Size", size), ("Source", source), ("Server", ServerName(item)));
    }

    string? ServerName(Track item)
    {
        if (Store.IsLocal(item)) return null;
        try
        {
            if (Session.IsNav(item.Id))
            {
                var server = vm.NavServer;
                return item.Id.StartsWith(server.Prefix, StringComparison.Ordinal) ? new Uri(server.Address).Host : null;
            }
            var name = vm.Store.Get(scope.Key, "serverName");
            return string.IsNullOrWhiteSpace(name) ? api?.Origin.Host : name;
        }
        catch (Exception) { return null; } // Saved credentials may no longer be available.
    }

    static string FileSize(long bytes) => bytes switch
    {
        >= 1_000_000_000 => $"{bytes / 1e9:0.##} GB",
        >= 1_000_000 => $"{bytes / 1e6:0.##} MB",
        >= 1_000 => $"{bytes / 1e3:0.##} KB",
        _ => $"{bytes} B"
    };

    void ShowStatistics(Track item)
    {
        long? plays = item.PlayCount > 0 ? item.PlayCount : null;
        if (Store.IsLocal(item))
        {
            try { plays = vm.Store.LocalPlays(item.Id); }
            catch (Exception ex) { Message.Text = Session.Message(ex); }
        }
        Rows(Statistics, ("Plays", plays?.ToString("N0")), ("Added", item.DateAdded?.ToString("d")));
        StatsSection.Visibility = Visible(Statistics.HasItems);
    }

    async void OpenCredit(object sender, RoutedEventArgs e)
    {
        if (sender is not Hyperlink { Tag: MusicCredit credit }) return;
        e.Handled = true;
        try { await vm.OpenCredit(credit); }
        catch (Exception ex) { vm.Status = Session.Message(ex); }
    }

    void ToggleFavorite(object sender, RoutedEventArgs e)
    {
        if (track == null || track.Guid == "nav-radio") return;
        bool favorite = Favorite.IsChecked == true;
        try
        {
            vm.Store.SetFavorite(scope, track.Id, favorite);
            Favorite.ToolTip = favorite ? "Remove from favorites" : "Add to favorites";
            vm.Status = favorite ? "Added to favorites." : "Removed from favorites.";
        }
        catch (Exception ex)
        {
            Favorite.IsChecked = !favorite;
            Message.Text = Session.Message(ex);
        }
    }

    void AddToQueue(object sender, RoutedEventArgs e)
    {
        if (track == null) return;
        QueueTrack(track,false);
    }

    async void QueueTrack(Track item, bool next)
    {
        try
        {
            await vm.QueueTracks([item],next);
            vm.Status = next ? "Added to play next." : vm.OnAssistant || ReferenceEquals(vm.PlayingQueue, vm.Queue)
                ? "Added to queue." : "Added to the queue on this computer.";
        }
        catch(Exception ex){vm.Status=Session.Message(ex);}
    }

    void MoreActions(object sender, RoutedEventArgs e)
    {
        if (track is not { } item) return;
        var menu = new ContextMenu { PlacementTarget = More, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.SetResourceReference(BackgroundProperty, "Paper");
        menu.SetResourceReference(BorderBrushProperty, "Line");
        void Add(string title, Action action)
        {
            var option = new MenuItem { Header = title, Style = (Style)FindResource("PlayerMenuItem") };
            option.Click += (_, _) => { if (selection?.Id == item.Id) action(); };
            menu.Items.Add(option);
        }
        if (vm.OnAssistant || ReferenceEquals(vm.PlayingQueue, vm.Queue))
            Add("Play next", () => QueueTrack(item,true));
        if (AlbumCredit.Tag != null) Add("Open album", () => OpenCredit(AlbumCredit, new RoutedEventArgs()));
        if (item.Guid != "nav-radio") Add("Show lyrics", () => { LyricsTab.IsChecked = true; LyricsTab.Focus(); });
        if (api == vm.Api && scope == vm.Scope && vm.CanFixMatch(item))
        {
            var inspected = selection;
            Add("Fix match…", () =>
            {
                if (ReferenceEquals(selection, inspected) && api == vm.Api && scope == vm.Scope)
                    vm.FixMatch(item);
            });
        }
        if (vm.Selection() is [var selected] && ReferenceEquals(selected, selection))
        {
            if (Store.IsLocal(item)) Add("Add to local playlist…", () => vm.Action.Execute("Add to local playlist…"));
            else if (api != null && !Session.IsNav(item.Id))
            {
                Add("Add to playlist…", () => vm.Action.Execute("Add to playlist"));
                if (vm.Action.CanExecute("Edit…")) Add("Edit…", () => vm.Action.Execute("Edit…"));
            }
        }
        Add("Copy track title", () => Copy(item.Title, "Track title copied."));
        if (FilePath.Text.Length > 0) Add("Copy file path", () => CopyPath(sender, e));
        More.ContextMenu = menu;
        menu.IsOpen = true;
    }

    void CopyPath(object sender, RoutedEventArgs e) => Copy(FilePath.Text, "File path copied.");

    void Copy(string text, string confirmation)
    {
        try { Clipboard.SetText(text); vm.Status = confirmation; }
        catch (Exception ex) { vm.Status = Session.Message(ex); }
    }

    async Task LoadLyrics(Track item, CancellationToken ct)
    {
        LyricsTitle.Text = item.Title;
        LyricsArtist.Text = item.ArtistDisplay;
        if (item.Guid == "nav-radio")
        {
            LyricsMessage.Text = "Lyrics aren’t available for radio streams.";
            return;
        }
        LyricsMessage.Text = "Loading lyrics…";
        try
        {
            var server = Session.IsNav(item.Id) ? vm.NavServer : null;
            var text = await vm.Store.LyricsAsync(scope, item.Id, api, server, ct);
            if (!Current(ct)) return;
            LyricsText.Text = text;
            LyricsMessage.Text = string.IsNullOrWhiteSpace(text) ? "No lyrics available for this track." : "";
        }
        catch (Exception ex)
        {
            if (!Current(ct)) return;
            LyricsMessage.Text = "Couldn’t load lyrics. " + Session.Message(ex);
            lyricsRequested = false;
        }
    }

    bool queuePending;
    void QueueChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (!QueuePane.IsVisible || queuePending) return;
        queuePending = true;
        Dispatcher.InvokeAsync(() =>
        {
            queuePending = false;
            if (QueuePane.IsVisible) RefreshQueue();
        });
    }

    void RefreshQueue()
    {
        var source = vm.PlayingQueue;
        if (!ReferenceEquals(QueueRows.ItemsSource, source))
        {
            QueueRows.ItemsSource = source;
            QueueRows.Tag = null;
        }
        QueueMessage.Visibility = Visible(!QueueRows.HasItems);
        int index = vm.PlayingQueueIndex;
        if (QueueRows.Tag is int current && current == index) return;
        QueueRows.Tag = index;
        if ((uint)index >= QueueRows.Items.Count || QueueRows.IsKeyboardFocusWithin) return;
        QueueRows.SelectedIndex = index;
        QueueRows.ScrollIntoView(QueueRows.Items[index]);
    }

    void QueueClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(QueueRows, source) is ListBoxItem row)
            PlayRow(QueueRows.ItemContainerGenerator.IndexFromContainer(row));
    }

    void QueueKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (!e.IsRepeat) PlayRow(QueueRows.SelectedIndex);
    }

    async void PlayRow(int index)
    {
        if ((uint)index >= QueueRows.Items.Count) return;
        try { await vm.PlayExpanded(index, QueueRows.Items[index]); }
        catch (Exception ex) { vm.Status = Session.Message(ex); }
    }
}
