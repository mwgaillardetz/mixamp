namespace Mixamp;

sealed partial class Session
{
    sealed record BrowsePage(string Section, string Playlist = "", string Download = "", string Search = "", string Field = "");
    readonly List<BrowsePage> backPages = [], forwardPages = [];
    BrowsePage currentPage = new("Songs");
    bool restoringPage;
    public bool CanGoBack => !restoringPage && backPages.Count > 0;
    public bool CanGoForward => !restoringPage && forwardPages.Count > 0;
    string PageName(BrowsePage page) => page.Section == "Playlists"
        ? Playlists.FirstOrDefault(p => p.Id == page.Playlist)?.Name ?? "playlist" : page.Section;
    public string BackHint => backPages.Count == 0 ? "Back (Alt+Left)" : $"Back to {PageName(backPages[^1])} (Alt+Left)";
    public string ForwardHint => forwardPages.Count == 0 ? "Forward (Alt+Right)" : $"Forward to {PageName(forwardPages[^1])} (Alt+Right)";

    void SavePageSearch() => currentPage = currentPage with { Search = SearchText, Field = SearchField };

    void RememberPage()
    {
        var next = new BrowsePage(Section, Section == "Playlists" ? playlistId : "",
            Section == "Downloads" ? downloadedPlaylist : "");
        if (restoringPage || (next.Section, next.Playlist, next.Download) ==
            (currentPage.Section, currentPage.Playlist, currentPage.Download)) return;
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
        SavePageSearch();
        var previous = currentPage;
        var target = from[^1];
        restoringPage = true;
        NavigationChanged();
        try
        {
            if (target.Section == "Playlists") await OpenPlaylist(target.Playlist);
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
        }
        finally { restoringPage = false; NavigationChanged(); }
    }
}
