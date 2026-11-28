namespace Mixamp;

public partial class MainWindow
{
    bool albumExpanded;
    (Plex? Api, string Id) shownAlbum;
    CancellationTokenSource? albumRequest;

    void ToggleAlbum(object sender, RoutedEventArgs e)
    {
        albumExpanded = !albumExpanded;
        RefreshAlbum();
    }

    async void RefreshAlbum()
    {
        var id = vm.PlayingAlbumId;
        bool available = id.Length > 0;
        bool open = albumExpanded && available && Body.Visibility != Visibility.Collapsed;
        AlbumToggle.IsEnabled = AlbumToggle.Focusable = CoverToggle.IsEnabled = available;
        AlbumLinkTitle.Text = available ? (string.IsNullOrWhiteSpace(vm.PlayingAlbumTitle) ? "Album" : vm.PlayingAlbumTitle) : "";
        AlbumSeparator.Text = available && vm.Byline.Length > 0 ? "  ·  " : "";
        var label = (open ? "Collapse Now Playing for " : "Expand Now Playing for ") + vm.PlayingAlbumTitle;
        AlbumToggle.ToolTip = CoverToggle.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(AlbumToggle, label);
        System.Windows.Automation.AutomationProperties.SetName(CoverToggle, label);
        AlbumPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        TransportKeys.VerticalAlignment = VolumePanel.VerticalAlignment = open ? VerticalAlignment.Top : VerticalAlignment.Center;
        RefreshPlayerList();
        if (!open || vm.Api is not {} api)
        {
            albumRequest?.Cancel();
            if (!albumExpanded || shownAlbum.Api != vm.Api)
            {
                shownAlbum = default;
                AlbumArt.Source = null;
            }
            return;
        }
        if (shownAlbum == (api, id) && albumRequest?.IsCancellationRequested != true) return;

        albumRequest?.Cancel();
        using var request = new CancellationTokenSource();
        albumRequest = request;
        shownAlbum = (api, id);
        AlbumArt.Source = null;
        AlbumArt.Visibility = Visibility.Collapsed;
        AlbumName.Text = vm.PlayingAlbumTitle;
        AlbumArtist.Text = "";
        AlbumMessage.Text = "Loading artwork…";
        try
        {
            var album = await new Library(api, vm.Scope).ReadAlbumCover(id, request.Token);
            request.Token.ThrowIfCancellationRequested();
            AlbumName.Text = album.Title;
            AlbumArtist.Text = album.Artist;
            if (album.Thumb.Length == 0)
            {
                AlbumMessage.Text = "No artwork for this album.";
                return;
            }
            var image = await Session.Thumbnail(api, album.Thumb, request.Token, albumCover: true);
            request.Token.ThrowIfCancellationRequested();
            AlbumArt.Source = image;
            System.Windows.Automation.AutomationProperties.SetName(AlbumArt, "Cover of " + album.Title);
            AlbumArt.Visibility = Visibility.Visible;
            AlbumMessage.Text = "";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!request.IsCancellationRequested) AlbumMessage.Text = "Couldn’t load the artwork. Close and reopen to retry.";
        }
        finally
        {
            if (albumRequest == request)
            {
                albumRequest = null;
                if (request.IsCancellationRequested) shownAlbum = default;
            }
        }
    }

    bool queueRefreshPending;
    (Plex? Api, string Id) memberAlbum;
    CancellationTokenSource? memberRequest;
    AlbumSong[]? members;
    bool memberFailed;

    void ChoosePlayerList(object sender, RoutedEventArgs e)
    {
        memberFailed = false;
        RefreshPlayerList();
    }

    async void RefreshPlayerList()
    {
        bool open = AlbumPanel.Visibility == Visibility.Visible;
        bool showQueue = QueueTab.IsChecked == true;
        var key = (vm.Api, vm.PlayingAlbumId);
        if (!open || memberAlbum != key || showQueue)
        {
            memberRequest?.Cancel();
            memberRequest = null;
            if (!open || memberAlbum != key) { memberAlbum = key; members = null; memberFailed = false; }
        }
        if (!open) { PlayerRows.ItemsSource = null; return; }
        System.Windows.Automation.AutomationProperties.SetName(PlayerRows, showQueue ? "Queue" : "Album tracks");
        int index;
        if (showQueue)
        {
            PlayerRows.ItemsSource = vm.PlayingQueue;
            PlayerListMessage.Text = PlayerRows.Items.Count == 0 ? "Queue is empty." : "";
            index = vm.PlayingQueueIndex;
        }
        else
        {
            if (members == null)
            {
                if (memberRequest != null || memberFailed || vm.Api is not {} api) return;
                PlayerRows.ItemsSource = null;
                PlayerListMessage.Text = "Loading album tracks…";
                using var request = new CancellationTokenSource();
                memberRequest = request;
                try
                {
                    var songs = await new Library(api, vm.Scope).ReadAlbumSongs(key.PlayingAlbumId, request.Token);
                    if (memberRequest != request) return;
                    members = songs;
                }
                catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
                catch (Exception)
                {
                    if (memberRequest == request)
                    {
                        memberFailed = true;
                        PlayerListMessage.Text = "Couldn’t load the album tracks. Select Album to retry.";
                    }
                    return;
                }
                finally { if (memberRequest == request) memberRequest = null; }
            }
            PlayerRows.ItemsSource = members;
            PlayerListMessage.Text = members.Length == 0 ? "No tracks on this album." : "";
            var id = vm.PlayingTrackId;
            index = PlayerRows.SelectedItem is AlbumSong song && song.Id == id ? PlayerRows.SelectedIndex :
                Array.FindIndex(members, item => item.Id == id);
        }
        if (PlayerRows.SelectedIndex != index)
        {
            PlayerRows.SelectedIndex = index;
            if (index >= 0 && index < PlayerRows.Items.Count) PlayerRows.ScrollIntoView(PlayerRows.Items[index]);
        }
    }
}
