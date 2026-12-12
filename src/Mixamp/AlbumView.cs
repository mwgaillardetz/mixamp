using System.Windows.Media.Animation;

namespace Mixamp;

public partial class MainWindow
{
    async void PlayExpandedTrack(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if(ItemsControl.ContainerFromElement(PlayerRows,e.OriginalSource as DependencyObject) is not ListBoxItem row)return;
        try { await vm.PlayExpanded(PlayerRows.ItemContainerGenerator.IndexFromContainer(row),row.DataContext); }
        catch(Exception ex){vm.Status=Session.Message(ex);}
    }

    double detailsPaneWidth = 206;
    void ToggleDetails(object sender,RoutedEventArgs e)
    {
        DockedQueue.Visibility = Visibility.Collapsed;
        Inspector.Visibility=Inspector.IsVisible?Visibility.Collapsed:Visibility.Visible;
        RefreshDetails();
    }
    CancellationTokenSource? detailRequest;
    async void RefreshDetails()
    {
        var track = Inspector.IsVisible
            ? (Songs.IsVisible && vm.Selected is { Id.Length: > 0 } selected ? selected : vm.NowPlayingTrack)
            : null;
        if (ReferenceEquals(DetailContent.DataContext, track)) return;
        DetailContent.DataContext = track;
        detailRequest?.Cancel();
        DetailArt.Source=null;DetailRange.Text="";
        if(track==null || vm.Api is not {} api || Store.IsLocal(track) || Session.IsNav(track.Id))return;
        using var request=new CancellationTokenSource();
        detailRequest=request;
        try
        {
            var cue=await new Library(api,vm.Scope).PlaybackCue(vm.Store,track,request.Token);
            request.Token.ThrowIfCancellationRequested();
            DetailRange.Text=$"Playback range  {Cue.Format(cue.Start??0)} – {Cue.Format(cue.End??track.Duration)}";
            if(track.Thumb.Length>0)
            {
                var image=await Session.Thumbnail(api!,track.Thumb,request.Token);
                if(!request.IsCancellationRequested)DetailArt.Source=image;
            }
        }
        catch(OperationCanceledException) when(request.IsCancellationRequested) { }
        catch(Exception ex){if(!request.IsCancellationRequested)vm.Status=Session.Message(ex);}
        finally{if(detailRequest==request)detailRequest=null;}
    }

    async void ChangeSearchField(object sender,SelectionChangedEventArgs e)
    {
        if(vm==null || SearchField.SelectedItem is not ComboBoxItem choice)return;
        if (vm.SearchField == (string)choice.Tag) return;
        vm.SearchField=(string)choice.Tag;
        if(vm.Section=="Songs" && !string.IsNullOrWhiteSpace(vm.SearchText))await vm.Refresh();
    }
    void InitializeCoverRotation()
    {
        var rotation = new System.Windows.Media.RotateTransform();
        var animation = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(24)) { RepeatBehavior = RepeatBehavior.Forever };
        var clock = animation.CreateClock();
        rotation.ApplyAnimationClock(System.Windows.Media.RotateTransform.AngleProperty, clock);
        CoverArt.RenderTransform = AlbumArt.RenderTransform = rotation;
        void Update()
        {
            if (vm.Playing && SystemParameters.ClientAreaAnimation && (CoverArt.IsVisible || AlbumArt.IsVisible))
                clock.Controller!.Resume();
            else clock.Controller!.Pause();
        }
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.Playing)) Update(); };
        CoverArt.IsVisibleChanged += (_, _) => Update();
        AlbumArt.IsVisibleChanged += (_, _) => Update();
        Update();
    }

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
        bool available = id.Length > 0 && vm.PlayingCredit("album") is { Local:false };
        bool open = albumExpanded && available && Body.Visibility != Visibility.Collapsed;
        ExpandedArtistLink.Tag=vm.PlayingCredit("artist");
        ArtistLink.Tag=vm.PlayingCredit("performer");
        AlbumToggle.Tag=vm.PlayingCredit("album");
        CoverToggle.IsEnabled=available;
        ArtistLink.ToolTip="Open artist";AlbumToggle.ToolTip="Open album";
        AlbumLinkTitle.Text = id.Length>0 ? (string.IsNullOrWhiteSpace(vm.PlayingAlbumTitle) ? "Album" : vm.PlayingAlbumTitle) : vm.PlayingAlbumTitle;
        AlbumSeparator.Text = AlbumLinkTitle.Text.Length>0 && vm.Byline.Length > 0 ? "  ·  " : "";
        var label = (open ? "Collapse Now Playing for " : "Expand Now Playing for ") + vm.PlayingAlbumTitle;
        CoverToggle.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(AlbumToggle, "Open album "+vm.PlayingAlbumTitle);
        System.Windows.Automation.AutomationProperties.SetName(CoverToggle, label);
        AlbumPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        TransportKeys.VerticalAlignment = VolumePanel.VerticalAlignment = open ? VerticalAlignment.Top : VerticalAlignment.Center;
        RefreshPlayerList();
        var api=vm.Api;
        bool nav=Session.IsNav(id);
        if (!open || api==null && !nav)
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
            if(nav){
                var thumb=vm.Current?.Thumb;
                AlbumArtist.Text=vm.Current?.AlbumArtistDisplay ?? "";
                if(string.IsNullOrEmpty(thumb)){AlbumMessage.Text="No artwork for this album.";return;}
                var cover=await Session.DecodeCover(await vm.NavImage(thumb,request.Token),request.Token,true);
                request.Token.ThrowIfCancellationRequested();
                AlbumArt.Source=cover;AlbumArt.Visibility=Visibility.Visible;AlbumMessage.Text="";
                return;
            }
            var album = await new Library(api!, vm.Scope).ReadAlbumCover(id, request.Token);
            request.Token.ThrowIfCancellationRequested();
            AlbumName.Text = album.Title;
            AlbumArtist.Text = album.Artist;
            if (album.Thumb.Length == 0)
            {
                AlbumMessage.Text = "No artwork for this album.";
                return;
            }
            var image = await Session.Thumbnail(api!, album.Thumb, request.Token, albumCover: true);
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
                if (memberRequest != null || memberFailed || vm.Api == null && !Session.IsNav(key.PlayingAlbumId)) return;
                PlayerRows.ItemsSource = null;
                PlayerListMessage.Text = "Loading album tracks…";
                using var request = new CancellationTokenSource();
                memberRequest = request;
                try
                {
                    var songs = Session.IsNav(key.PlayingAlbumId) ? (await vm.NavServer.Tracks(key.PlayingAlbumId,false,request.Token)).Select(t=>new AlbumSong(t.Id,t.Title,t.Disc,t.Number,t.Length)).ToArray() : await vm.Library.ReadAlbumSongs(key.PlayingAlbumId, request.Token);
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
