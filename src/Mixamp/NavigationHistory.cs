namespace Mixamp;

sealed partial class Session
{
    sealed record BrowsePage(string Section, string Playlist = "", string Download = "", string Search = "", string Field = "", MusicCredit? Credit = null, LocalPlaylist? Local = null, string ReleaseFilter = "all", bool Expanded = false, bool AllTracks = false, double ScrollOffset = 0, NavPlaylist? Nav = null);
    readonly List<BrowsePage> backPages = [], forwardPages = [];
    BrowsePage currentPage = new("Songs");
    bool restoringPage;
    public bool CanGoBack => !restoringPage && backPages.Count > 0;
    public bool CanGoForward => !restoringPage && forwardPages.Count > 0;
    string PageName(BrowsePage page) => page.Credit?.Name ?? page.Local?.Name ?? page.Nav?.Name ?? (page.Section == "Playlists"
        ? Playlists.FirstOrDefault(p => p.Id == page.Playlist)?.Name ?? "playlist" : page.Section);
    public string BackHint => backPages.Count == 0 ? "Back (Alt+Left)" : $"Back to {PageName(backPages[^1])} (Alt+Left)";
    public string ForwardHint => forwardPages.Count == 0 ? "Forward (Alt+Right)" : $"Forward to {PageName(forwardPages[^1])} (Alt+Right)";

    internal Func<double> ReadListOffset { get; set; } = () => 0;
    internal Action<double>? RestoreListOffset { get; set; }

    void SavePageState() => currentPage = currentPage with { Search = SearchText, Field = SearchField, ScrollOffset = ReadListOffset() };

    internal string ReleaseFilter => currentPage.ReleaseFilter;
    internal bool ReleasesExpanded => currentPage.Expanded;
    internal bool ArtistTracksVisible => currentPage.AllTracks || SearchText.Length > 0;

    internal void SetArtistView(string filter, bool expanded, bool allTracks)
    {
        if (!restoringPage && Section == "Artist")
            currentPage = currentPage with { ReleaseFilter = filter, Expanded = expanded, AllTracks = allTracks };
    }

    void RememberPage()
    {
        var next = new BrowsePage(Section, Section == "Playlists" ? playlistId : "",
            Section == "Downloads" ? downloadedPlaylist : "",
            Credit: Section is "Artist" or "Album" ? creditPage : null, Local: Section=="Local playlists" ? localPlaylist : null, Nav: Section==NavLists?navPlaylist:null);
        if (restoringPage || next == (currentPage with { Search="", Field="", ReleaseFilter="all", Expanded=false, AllTracks=false, ScrollOffset=0 })) return;
        backPages.Add(currentPage);
        if (backPages.Count > 100) backPages.RemoveAt(0);
        forwardPages.Clear();
        currentPage = next;
        NavigationChanged();
    }

    void NavigationChanged()
    {
        Changed(nameof(CanGoBack));
        Changed(nameof(CanGoForward));
        Changed(nameof(BackHint)); Changed(nameof(ForwardHint));
    }

    void ClearNavigationHistory()
    {
        backPages.Clear(); forwardPages.Clear();
        currentPage = new(Section);
        NavigationChanged();
    }

    public async Task NavigateHistory(bool forward)
    {
        var from = forward ? forwardPages : backPages;
        var to = forward ? backPages : forwardPages;
        if (restoringPage || from.Count == 0) return;
        SavePageState();
        var previous = currentPage;
        var target = from[^1];
        restoringPage = true;
        NavigationChanged();
        try
        {
            if (target.Credit!=null) await OpenCredit(target.Credit);
            else if(target.Section is NavLists or NavSongs or NavRadio)await OpenNav(target.Section,target.Nav);
            else if (target.Section is "Local library" or "Local playlists") OpenLocal(target.Section,target.Local==null ? null : Store.LocalPlaylists().FirstOrDefault(p=>p.Id==target.Local.Id));
            else if (target.Section == "Playlists") await OpenPlaylist(target.Playlist);
            else if (target.Section == "Downloads") { downloadedPlaylist = target.Download; OpenDownloads(false); }
            else await Run(target.Section);
            SearchField = target.Field;
            Changed(nameof(SearchField));
            searchText = target.Search;
            Changed(nameof(SearchText));
            if (Section == "Playlists") await PlaylistRows();
            else if (Section == "Songs") await Refresh();
            else FilterQueue();
            from.RemoveAt(from.Count - 1);
            to.Add(previous);
            currentPage = target;
            if (Section == "Artist") Changed(nameof(ArtistTracksVisible));
            if (target.ScrollOffset > 0) RestoreListOffset?.Invoke(target.ScrollOffset);
        }
        finally { restoringPage = false; NavigationChanged(); }
    }
}
