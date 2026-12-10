using System.Windows.Media.Imaging;

namespace Mixamp;

public partial class MainWindow
{
    sealed record PopularRow(int Rank,Track Track);
    CancellationTokenSource? releaseImages;
    readonly SemaphoreSlim imageSlots=new(4);

    void DisplayArtist()
    {
        releaseImages?.Cancel();
        releaseImages?.Dispose();
        releaseImages=null;
        ArtistPane.Visibility=ArtistTracksToggle.Visibility=Visibility.Collapsed;
        PopularList.ItemsSource=ReleaseCards.ItemsSource=null;
        if(vm.Section!="Artist" || vm.ArtistProfile is not {} profile)return;
        releaseImages=new();
        var byId=profile.Tracks.ToDictionary(t=>t.Id);
        PopularList.ItemsSource=profile.Popular.Select((id,index)=>new PopularRow(index+1,byId[id])).ToArray();
        PopularEmpty.Text=vm.IsLocalArtist ? "Play this artist’s tracks to see your most played here." : "No popularity data for this artist yet.";
        PopularEmpty.Visibility=profile.Popular.Length==0 ? Visibility.Visible : Visibility.Collapsed;
        PopularReleases.Content=profile.Popular.Length==0 ? "Recent releases" : "Popular releases";
        RestoreArtistView();
        ArtistPane.ScrollToTop();
        ArtistTracksToggle.Visibility=Visibility.Visible;
    }

    void RestoreArtistView()
    {
        foreach (RadioButton chip in DiscFilters.Children)
            chip.IsChecked = !vm.ReleasesExpanded && Equals(chip.Tag, vm.ReleaseFilter);
        DrawArtistReleases();
        ShowArtistTracks(vm.ArtistTracksVisible);
    }

    void ShowArtistTracks(bool all)
    {
        ArtistPane.Visibility=all ? Visibility.Collapsed : Visibility.Visible;
        Songs.Visibility=all ? Visibility.Visible : Visibility.Collapsed;
        ArtistTracksToggle.Content=all ? "Artist overview" : "All tracks";
    }

    void ToggleArtistTracks(object sender,RoutedEventArgs e)
    {
        bool all=ArtistPane.Visibility==Visibility.Visible;
        if(!all)vm.SearchText="";
        vm.SetArtistView(vm.ReleaseFilter, vm.ReleasesExpanded, all);
        ShowArtistTracks(all);
    }
    void ChangeReleaseFilter(object sender,RoutedEventArgs e)
    {
        vm.SetArtistView((string)((RadioButton)sender).Tag, false, false);
        DrawArtistReleases();
    }
    void ToggleReleaseCount(object sender,RoutedEventArgs e)
    {
        vm.SetArtistView("all", !vm.ReleasesExpanded, false);
        RestoreArtistView();
    }
    void DrawArtistReleases()
    {
        if(vm.ArtistProfile is not {} profile)return;
        var matches=profile.Releases;
        if(vm.ReleaseFilter!="all")
            matches=matches.Where(r=>vm.ReleaseFilter=="short" ? r.Kind is "Single" or "EP" : r.Kind==vm.ReleaseFilter)
                .OrderByDescending(r=>r.Year).ThenBy(r=>r.Title,StringComparer.CurrentCultureIgnoreCase).ToArray();
        var visible=vm.ReleaseFilter=="all" && !vm.ReleasesExpanded ? matches.Take(4).ToArray() : matches;
        ReleaseCards.ItemsSource=visible;
        ShowReleases.Content=vm.ReleasesExpanded ? "Show less" : "Show all";
        ShowReleases.Visibility=vm.ReleasesExpanded || visible.Length<profile.Releases.Length ? Visibility.Visible : Visibility.Collapsed;
        ReleaseEmpty.Visibility=matches.Length==0 ? Visibility.Visible : Visibility.Collapsed;
    }

    async void PlayPopularTrack(object sender,RoutedEventArgs e)
    {
        if(((Button)sender).DataContext is PopularRow row)await PlaylistAction(()=>vm.PlayPopular(row.Track));
    }
    async void OpenRelease(object sender,RoutedEventArgs e)
    {
        if(((Button)sender).DataContext is ArtistRelease r)await PlaylistAction(()=>vm.OpenCredit(new("Album",r.Id,r.Title,vm.IsLocalArtist)));
    }
    async void LoadReleaseCover(object sender,RoutedEventArgs e)
    {
        var image=(Image)sender;
        if(image.DataContext is not ArtistRelease {Cover.Length:>0} release || releaseImages==null)return;
        var ct=releaseImages.Token;
        var api=vm.Api;
        bool local=vm.IsLocalArtist;
        try
        {
            await imageSlots.WaitAsync(ct);
            try
            {
                if(!image.IsLoaded)return;
                var bytes=Session.IsNav(release.Id)?await vm.NavImage(release.Cover,ct):local ? await Task.Run(()=>vm.Store.LocalCover(release.Cover),ct) : await api!.Thumbnail(release.Cover,ct,true);
                if(bytes==null || ct.IsCancellationRequested || !ReferenceEquals(image.DataContext,release))return;
                using var stream=new MemoryStream(bytes);
                var cover=new BitmapImage();
                cover.BeginInit();cover.DecodePixelWidth=280;cover.CacheOption=BitmapCacheOption.OnLoad;
                cover.StreamSource=stream;cover.EndInit();cover.Freeze();image.Source=cover;
            }
            finally {imageSlots.Release();}
        }
        catch(Exception ex) when(ex is IOException or HttpRequestException or FormatException or OperationCanceledException or NotSupportedException) { }
    }
}
