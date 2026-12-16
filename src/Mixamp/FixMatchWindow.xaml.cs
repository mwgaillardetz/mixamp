using System.Windows.Automation;
using System.Windows.Input;

namespace Mixamp;

sealed partial class Session
{
    internal bool CanFixMatch(Track track) =>
        !initializing && !batchBusy && CanWrite && library != null &&
        track.Id.Length > 0 && !Store.IsLocal(track) && !IsNav(track.Id) && track.Id.All(char.IsAsciiDigit) &&
        (track.LibraryId.Length == 0 || track.LibraryId == Scope.Library);

    internal string[] MatchRoots => importRoots;

    internal void FixMatch(Track track)
    {
        if (!CanFixMatch(track)) return;
        bool ownsBatch = batchBusy = true;
        void ReleaseBatch()
        {
            if (!ownsBatch) return;
            ownsBatch = batchBusy = false;
            CommandManager.InvalidateRequerySuggested();
        }
        try { new FixMatchWindow(this, track, ReleaseBatch).ShowDialog(); }
        catch (Exception ex) { Status = Message(ex); }
        finally { ReleaseBatch(); }
    }
}

public partial class FixMatchWindow : Window
{
    enum Step { Opening, Releases, Songs, Include, Review, Finished }
    readonly Session vm;
    readonly Library library;
    readonly Plex api;
    readonly Scope scope;
    readonly Track original;
    readonly FixMatchSession match;
    readonly CancellationTokenSource lifetime = new();
    readonly List<(Track Track, CheckBox? Option)> candidates = [];
    MatchRelease[] releases = [];
    MatchSong[] songs = [];
    MatchPreview? preview;
    MoveCheck? watch;
    Step step;
    int releaseIndex = -1, songIndex = -1;
    Track[] previewTracks = [];
    bool busy, locked, external, checkingFiles, pending;

    internal FixMatchWindow(Session vm, Track original, Action releaseBatch)
    {
        this.vm = vm;
        this.original = original;
        library = vm.Library;
        scope = vm.Scope;
        api = vm.Api!;
        match = new(library, vm.Store);
        InitializeComponent();
        Owner = Application.Current.MainWindow;
        Resources.MergedDictionaries.Add(Owner.Resources);
        FontFamily = Owner.FontFamily;
        FontSize = Owner.FontSize;
        Width = Math.Min(Math.Max(720, FontSize * 52), SystemParameters.WorkArea.Width * .95);
        Height = Math.Min(760, SystemParameters.WorkArea.Height * .9);
        Context.Text = Describe(original);
        Loaded += async (_, _) => await Run("Reading the Plex track…", OpenTrack);
        Closing += (_, e) => { if (locked) e.Cancel = true; };
        Closed += (_, _) => lifetime.Cancel();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            if (!locked) Close();
        };
        Cancel.Click += (_, _) => Close();
        PlexSearch.Click += async (_, _) => await Search(false);
        ExternalSearch.Click += async (_, _) => await Search(true);
        foreach (var input in new[] { ArtistInput, TitleInput, AlbumInput })
            input.TextChanged += (_, _) =>
            {
                if (step != Step.Releases) return;
                releases = [];
                Results.Items.Clear();
                Hint.Text = "Search again to see releases for this text.";
                Status.Text = "";
                UpdateControls();
            };
        Results.SelectionChanged += (_, _) => UpdateControls();
        Results.IsKeyboardFocusWithinChanged += (_, _) =>
        {
            PlexSearch.IsDefault = !Results.IsKeyboardFocusWithin;
            Next.IsDefault = Results.IsKeyboardFocusWithin;
        };
        Consent.Click += (_, _) => UpdateControls();
        Back.Click += (_, _) =>
        {
            Status.Text = "";
            switch (step)
            {
                case Step.Songs: ShowReleases(); break;
                case Step.Include: ShowSongs(); break;
                case Step.Review: ShowCandidates(); break;
            }
        };
        // A double click on Preview must not also start a connection.
        Next.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if ((step is Step.Review or Step.Finished) && e.ClickCount > 1) e.Handled = true;
        };
        Next.Click += async (_, _) =>
        {
            switch (step)
            {
                case Step.Releases: await Run("Loading the track list…", LoadSongs); break;
                case Step.Songs: await Run("Checking Plex for other tracks on this release…", Choose); break;
                case Step.Include: await Run("Checking file access, tags and paths…", PreviewChanges); break;
                case Step.Review when Consent.IsChecked == true:
                    await Run("Updating metadata and organizing files…", Apply);
                    if (watch is { } saved && Active())
                    {
                        releaseBatch();
                        await WatchPlex(saved);
                    }
                    break;
                case Step.Review when preview?.Token == null:
                    await CheckFiles();
                    break;
                case Step.Finished when pending:
                    await Run("Checking Plex…", CheckPlex);
                    break;
            }
        };
    }

    bool Active() => !lifetime.IsCancellationRequested && vm.Api == api && vm.Scope == scope &&
                     vm.CanWrite && vm.Library == library;

    void CheckLibrary()
    {
        lifetime.Token.ThrowIfCancellationRequested();
        if (!Active()) throw new IOException("The Plex library changed. Reopen Fix match.");
    }

    async Task Run(string message, Func<Task> work)
    {
        if (busy) return;
        busy = true;
        locked = step == Step.Review;
        Status.Text = message;
        UpdateControls();
        try
        {
            CheckLibrary();
            await work();
        }
        catch (Exception ex)
        {
            if (lifetime.IsCancellationRequested) return;
            string reason = ex is OperationCanceledException ? "The operation was canceled or timed out." : Session.Message(ex);
            if (step == Step.Review && !checkingFiles)
            {
                if (ex is not OperationCanceledException) reason = ex.Message;
                if (ex is HttpRequestException or TimeoutException or OperationCanceledException)
                    reason += " Mixamp couldn’t verify whether the changes were saved.";
                Finish("Couldn’t complete the match", reason);
            }
            else if (step == Step.Opening)
                Finish("Couldn’t open the track", reason);
            else Status.Text = reason;
        }
        finally
        {
            locked = busy = false;
            if (!lifetime.IsCancellationRequested)
            {
                UpdateControls();
                FocusStep();
            }
        }
    }

    void UpdateControls()
    {
        Body.IsEnabled = !busy;
        Progress.IsIndeterminate = busy;
        Progress.Visibility = busy ? Visibility.Visible : Visibility.Hidden;
        Cancel.IsEnabled = !locked;
        NotifyPlex.IsEnabled = Consent.IsEnabled = Back.IsEnabled = !busy;
        Next.IsEnabled = !busy && (step switch
        {
            Step.Releases or Step.Songs => Results.SelectedIndex >= 0,
            Step.Include => candidates.Count > 0,
            Step.Review => preview != null && (preview.Token == null || Consent.IsChecked == true),
            Step.Finished => pending,
            _ => false
        });
    }

    void FocusStep()
    {
        if (step is Step.Releases or Step.Songs)
        {
            if (Results.SelectedItem is ListBoxItem selected)
            {
                Results.ScrollIntoView(selected);
                selected.Focus();
            }
            else if (step == Step.Releases) ArtistInput.Focus();
            else Back.Focus();
        }
        else if (step == Step.Finished) Cancel.Focus();
        else ReviewScroll.Focus();
    }

    void ShowStep(Step page, string heading, string hint, string action)
    {
        step = page;
        Heading.Text = heading;
        StepNumber.Text = page == Step.Finished ? "" : $"Step {(int)page} of 4";
        Hint.Text = hint;
        Status.Text = "";
        SearchPanel.Visibility = page == Step.Releases ? Visibility.Visible : Visibility.Collapsed;
        bool list = page is Step.Releases or Step.Songs;
        Results.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
        ReviewScroll.Visibility = list ? Visibility.Collapsed : Visibility.Visible;
        Results.Items.Clear();
        Details.Children.Clear();
        ReviewScroll.ScrollToTop();
        Consent.IsChecked = false;
        NotifyPlex.Visibility = Consent.Visibility = page == Step.Review && preview?.Token != null ? Visibility.Visible : Visibility.Collapsed;
        Back.Visibility = page is Step.Releases or Step.Finished ? Visibility.Collapsed : Visibility.Visible;
        Next.Visibility = action.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Next.Content = action;
        UpdateControls();
        if (!busy && !list) FocusStep();
    }

    static string Describe(Track track) => $"{track.Title}  ·  {track.ArtistDisplay}  ·  {track.Album}";
    string Edition
    {
        get
        {
            var release = releases[releaseIndex];
            return $"{release.Title}  ·  {release.Artist}" + (release.Year > 0 ? $"  ·  {release.Year}" : "");
        }
    }
    static string Slot(MatchSong song) => $"Disc {song.Disc}  ·  Track {song.Number}  ·  {song.Title}";
    static TextBlock Text(string value, bool strong = false) => new()
    {
        Text = value, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2),
        FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal
    };

    void AddResult(string title, string detail)
    {
        var content = new StackPanel();
        content.Children.Add(Text(title, true));
        content.Children.Add(Text(detail));
        var item = new ListBoxItem { Content = content };
        AutomationProperties.SetName(item, title + ". " + detail);
        Results.Items.Add(item);
    }

    async Task OpenTrack()
    {
        var track = await match.Open(original.Id, lifetime.Token);
        CheckLibrary();
        if (track.Id != original.Id || original.Parts.Length > 0 && track.Identity != original.Identity)
            throw new IOException("The recording changed. Sync Plex and select the track again.");
        Context.Text = Describe(track);
        ArtistInput.Text = match.Artist;
        TitleInput.Text = match.Title;
        ShowReleases();
        Status.Text = "Searching Plex…";
        await FindReleases(false);
    }

    Task Search(bool musicBrainz) => Run(musicBrainz ? "Searching MusicBrainz…" : "Searching Plex…",
        () => FindReleases(musicBrainz));

    async Task FindReleases(bool musicBrainz)
    {
        releases = await match.Search(ArtistInput.Text.Trim(), TitleInput.Text.Trim(), AlbumInput.Text.Trim(),
            musicBrainz, lifetime.Token);
        CheckLibrary();
        releaseIndex = -1;
        external = musicBrainz;
        ShowReleases();
    }

    void ShowReleases()
    {
        var source = external ? "MusicBrainz" : "Plex";
        ShowStep(Step.Releases, "Find the right release", releases.Length == 0
            ? $"No releases found in {source}. Try different search text."
            : $"{source}  ·  " + (releases.Length == 1 ? "1 release" : $"{releases.Length:N0} releases"), "Choose release");
        AutomationProperties.SetName(Results, "Releases from " + source);
        foreach (var release in releases)
            AddResult(release.Title + (release.Year > 0 ? $"  ·  {release.Year}" : ""),
                string.Join("  ·  ", new[] { release.Artist, release.Source, release.Detail }.Where(s => !string.IsNullOrWhiteSpace(s))));
        SelectResult(releaseIndex);
    }

    void SelectResult(int index)
    {
        if (index >= 0 && index < Results.Items.Count) Results.SelectedIndex = index;
        if (!busy) FocusStep();
    }

    async Task LoadSongs()
    {
        releaseIndex = Results.SelectedIndex;
        songs = await match.Songs(releases[releaseIndex].Key, lifetime.Token);
        CheckLibrary();
        songIndex = match.Suggested;
        ShowSongs();
    }

    void ShowSongs()
    {
        ShowStep(Step.Songs, "Choose the exact track", songs.Length > 0
            ? Edition : "No tracks found. Go back and choose another release.", "Choose track");
        AutomationProperties.SetName(Results, "Tracks on " + Edition);
        for (int i = 0; i < songs.Length; i++)
        {
            var song = songs[i];
            AddResult(Slot(song) + (i == match.Suggested ? "  ·  Suggested" : ""),
                song.Artist + (song.Duration > 0 ? "  ·  " + Cue.Format(song.Duration) : ""));
        }
        SelectResult(songIndex);
    }

    async Task Choose()
    {
        songIndex = Results.SelectedIndex;
        var choices = await match.Choose(songIndex, lifetime.Token);
        CheckLibrary();
        if (choices.Length == 0 || choices[0].Track.Id != original.Id)
            throw new IOException("Plex could not confirm this track. Reopen Fix match.");
        candidates.Clear();
        foreach (var choice in choices)
        {
            var t = choice.Track;
            if (candidates.Count == 0)
            {
                candidates.Add((t, null));
                continue;
            }
            var content = new StackPanel();
            string target = Slot(choice.Song) + "  ·  " + choice.Song.Artist;
            content.Children.Add(Text(target, true));
            content.Children.Add(Text("In Plex: " + Describe(t)));
            content.Children.Add(Text(t.FilePath));
            var option = new CheckBox { Content = content, IsChecked = false };
            AutomationProperties.SetName(option, $"{Describe(t)}. Match to {target}. {t.FilePath}");
            candidates.Add((t, option));
        }
        ShowCandidates();
    }

    void ShowCandidates()
    {
        preview = null;
        bool others = candidates.Count > 1;
        ShowStep(Step.Include, others ? "Fix other tracks too?" : "Check this match",
            Edition + (others ? "  ·  Select any other tracks to include." : "  ·  No other matches found in Plex."),
            "Preview changes");
        var first = candidates[0].Track;
        Details.Children.Add(Text("Selected track  ·  " + Slot(songs[songIndex]), true));
        Details.Children.Add(Text(Describe(first)));
        Details.Children.Add(Text(first.FilePath));
        foreach (var (_, option) in candidates.Skip(1))
        {
            option!.Margin = new Thickness(0, 15, 0, 4);
            Details.Children.Add(option);
        }
    }

    async Task PreviewChanges()
    {
        previewTracks = candidates.Where(c => c.Option == null || c.Option.IsChecked == true).Select(c => c.Track).ToArray();
        var ids = previewTracks.Select(t => t.Id).ToArray();
        var plan = await match.Preview(ids, lifetime.Token, vm.MatchRoots);
        CheckLibrary();
        ShowPreview(plan, ids);
    }

    async Task CheckFiles()
    {
        checkingFiles = true;
        try { await Run("Connecting to the music folder…", RecheckPreview); }
        finally { checkingFiles = false; }
    }

    async Task RecheckPreview()
    {
        await vm.EnsureFileAccess(previewTracks);
        CheckLibrary();
        Status.Text = "Checking tags and file destinations…";
        var ids = previewTracks.Select(t => t.Id).ToArray();
        var plan = await match.Preview(ids, lifetime.Token);
        CheckLibrary();
        ShowPreview(plan, ids);
    }

    void ShowPreview(MatchPreview plan, string[] ids)
    {
        if (plan.Items.Length != ids.Length || !ids.ToHashSet().SetEquals(plan.Items.Select(i => i.Track.Id)))
            throw new IOException("The track selection changed. Review the matches again.");
        preview = plan;
        string hint = plan.Token == null
            ? (plan.AccessHint ?? "Connect to your music folder to check the selected files.")
            : "Files checked. Mixamp will change only the tags and paths shown for the selected files.";
        ShowStep(Step.Review, "Review changes", hint, plan.Token == null ? plan.AccessAction ?? "Connect & check files…" : "Apply changes");
        if (plan.Token == null)
            Details.Children.Add(Text("If prompted, sign in or choose the folder that matches your Plex music folder. Checking won’t change your files."));
        var count = ids.Length == 1 ? "this track" : $"these {ids.Length:N0} tracks";
        string consent = $"I confirm the tag and file changes for {count}.";
        Consent.Content = Text(consent);
        AutomationProperties.SetName(Consent, consent);
        foreach (var item in plan.Items)
        {
            var t = item.Track;
            var header = Text(Slot(item.Song), true);
            header.Margin = new Thickness(0, 14, 0, 6);
            Details.Children.Add(header);
            var fields = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            foreach (double width in new[] { 1.0, 2, 2 })
                fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width, GridUnitType.Star) });
            void Row(bool heading, params string[] cells)
            {
                fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                for (int column = 0; column < cells.Length; column++)
                {
                    var cell = Text(cells[column], heading || column == 2 && cells[1] != cells[2]);
                    cell.Margin = new Thickness(0, 3, 10, 3);
                    Grid.SetRow(cell, fields.RowDefinitions.Count - 1);
                    Grid.SetColumn(cell, column);
                    fields.Children.Add(cell);
                }
            }
            Row(true, "Field", "In Plex", "New file tag");
            foreach (var (key, value) in item.Tags)
            {
                var (label, before) = key switch
                {
                    "TITLE" => ("Title", t.Title), "ARTIST" => ("Artist", t.ArtistDisplay),
                    "ALBUM" => ("Album", t.Album), "ALBUMARTIST" => ("Album artist", t.AlbumArtistDisplay),
                    "TRACKNUMBER" => ("Track", t.Number.ToString()), "DISCNUMBER" => ("Disc", t.Disc.ToString()),
                    "DATE" or "YEAR" => ("Year", t.Year.ToString()),
                    _ => (key, "Unknown")
                };
                Row(false, label, before, value);
            }
            Details.Children.Add(fields);
            if (t.FilePath == item.Destination)
                Details.Children.Add(Text("Path unchanged: " + t.FilePath));
            else
            {
                Details.Children.Add(Text("From: " + t.FilePath));
                Details.Children.Add(Text("To: " + item.Destination, true));
            }
        }
    }

    async Task Apply()
    {
        var writer = new FileWriter(vm.Store, scope, api);
        vm.BeginEditStatus(Status.Text);
        void Report(string message)
        {
            if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => Report(message)); return; }
            Status.Text = message;
            vm.ReportEdit(message);
        }
        Task Write(Track track, Dictionary<string, string> tags, string batch, ArtistRelocation? move, MatchDigests digests) =>
            Task.Run(() => writer.Write(track, tags, batch, move, Report, digests));
        var token = preview?.Token ?? throw new IOException("Check file access and preview these matches before applying.");
        var check = await match.Apply(token, Write, Active, Report, notifyPlex: NotifyPlex.IsChecked == true);
        if (!Active()) return;
        if (check.Watch && NotifyPlex.IsChecked == true && !check.Partial && !check.Confirmed)
        {
            watch = check;
            Finish("Files saved and verified", check.Message);
            return;
        }
        await ShowResult(check);
    }

    async Task WatchPlex(MoveCheck saved)
    {
        string summary = await RefreshResult(saved);
        if (!Active()) return;
        try
        {
            var check = await match.WatchPlex(lifetime.Token);
            if (!Active()) return;
            watch = null;
            await ShowResult(check);
        }
        catch (Exception ex)
        {
            if (!Active()) return;
            watch = null;
            pending = true;
            Finish("Files saved and verified", summary + "\nAutomatic check failed. " + Session.Message(ex));
        }
    }

    async Task CheckPlex()
    {
        var check = await match.CheckPlex(lifetime.Token);
        CheckLibrary();
        await ShowResult(check);
    }

    async Task<string> RefreshResult(MoveCheck check)
    {
        string result = check.Message;
        if (check.Updated.Count > 0)
        {
            try
            {
                CheckLibrary();
                if (busy) Status.Text = "Updating affected tracks…";
                await vm.RefreshFileIndex(api, check);
            }
            catch (Exception ex) { result += "\nCouldn’t update the track list. " + Session.Message(ex); }
        }
        return result;
    }

    async Task ShowResult(MoveCheck check)
    {
        string result = await RefreshResult(check);
        if (!Active()) return;
        pending = !check.Partial && !check.Confirmed;
        Finish(check.Partial ? "Some files saved" : pending ? "Files saved and verified" : "Match confirmed by Plex", result);
    }

    void Finish(string heading, string message)
    {
        if (step is Step.Review or Step.Finished) vm.ReportEdit(message);
        ShowStep(Step.Finished, heading, "", pending ? "Check Plex again" : "");
        if (watch != null)
        {
            Status.Text = "Checking Plex automatically…";
            Details.Children.Add(Text("Mixamp checks Plex while this window is open without starting another scan. You can close it at any time."));
        }
        else if (pending) Status.Text = "Awaiting Plex confirmation";
        Details.Children.Add(Text(message));
        if (pending) Details.Children.Add(Text("Checking Plex again won’t edit files or start a scan."));
        Cancel.Content = "Done";
    }
}
