using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Interop;
using System.Runtime.InteropServices;

namespace Mixamp;

public sealed class DownloadedMarker : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        values is [string id,IReadOnlySet<string> downloaded] && downloaded.Contains(id) ? Visibility.Visible : Visibility.Collapsed;
    public object[] ConvertBack(object value, Type[] types, object parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class PlayingMarker : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        values is [int index,int playing,true] && index==playing ||
        values is [string id,string current,true,var row,var speakerRow] &&
            (speakerRow is Mixamp.Core.Track ? ReferenceEquals(row,speakerRow) : id.Length>0 && id==current)
                ? Visibility.Visible : Visibility.Collapsed;
    public object[] ConvertBack(object value, Type[] types, object parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}

public partial class MainWindow : Window
{
    readonly Session vm;
    SelectionAccent clicktunesAccent = ThemeCatalog.ClicktunesAccents[0];
    string fontKey = "system";
    static readonly FontFamily Ubuntu = new(new Uri("pack://application:,,,/"), "./Fonts/Ubuntu/#Ubuntu");
    string theme = "";
    double normalHeight;

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyCaption();
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Mixamp"
        );
        var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
        bool smoke = args.FirstOrDefault() == "--smoke-demo" && args.Length == 2;
        bool appearanceSmoke = args.FirstOrDefault() == "--smoke-appearance" && args.Length == 2;
        bool probe = args.Length == 4 && args[0] == "--probe-media";
        bool benchmark = args.Length == 4 && args[0] == "--bench-demo";
        if (benchmark)
            dir = Path.Combine(Path.GetFullPath(args[1]), "demo-profile");
        if (smoke || appearanceSmoke || probe)
            dir = Directory.CreateTempSubdirectory("mixamp-smoke-").FullName;
        if (new Uri(dir).IsUnc)
            throw new IOException("Mixamp requires a local user profile for its databases.");
        if (!benchmark && !smoke && !probe && !Directory.Exists(dir))
        {
            // Preserve the previous preview's sign-in, catalog and saved cues on upgrade.
            var previous = Path.Combine(Path.GetDirectoryName(dir)!, "CrateDeck");
            if (Directory.Exists(previous))
                Directory.Move(previous, dir);
        }
        vm = new(new Store(dir,useCatalog:false), smoke ? new SmokePlayback() : new Playback());
        DataContext = vm;
        RememberWindowLayout();
        InitializeCoverRotation();
        vm.ReadListOffset = () => Songs.IsVisible ? FindChild<ScrollViewer>(Songs)?.VerticalOffset ?? 0 : 0;
        vm.RestoreListOffset = offset =>
        {
            Songs.UpdateLayout();
            FindChild<ScrollViewer>(Songs)?.ScrollToVerticalOffset(offset);
        };
        vm.SelectedIndex = () => Songs.SelectedIndex;
        vm.Selection = () => Songs.SelectedItems.Cast<Mixamp.Core.Track>().ToArray();
        vm.PlaylistsExpanded = () => PlaylistFolder.IsExpanded;
        vm.IsRowSelected = t => Songs.SelectedItems.Contains(t);
        Songs.AddHandler(ScrollViewer.ScrollChangedEvent,new ScrollChangedEventHandler(async (_,e)=>{
            if(e.VerticalChange==0 && e.ViewportHeightChange==0 && e.ExtentHeightChange==0)return;
            try { await vm.Viewport((int)e.VerticalOffset,(int)Math.Ceiling(e.VerticalOffset+e.ViewportHeight)); }
            catch(Exception ex){vm.Status=Session.Message(ex);}
        }));
        MenuItem Item(string cmd) =>
            new()
            {
                Header = cmd == "Toggle" ? "Play / Pause" : cmd,
                InputGestureText = cmd switch {
                    "Toggle" => "Space", "Next" => "Ctrl+Right", "Previous" => "Ctrl+Left", _ => ""
                },
                Command = vm.Action,
                CommandParameter = cmd,
            };
        MenuItem Menu(string name, params string[] cmds)
        {
            var m = new MenuItem { Header = name };
            Menus.Items.Add(m);
            foreach (var c in cmds)
                m.Items.Add(Item(c));
            return m;
        }
        var libraryMenu = Menu("_Library", "Plex connection…", "Downloads", "Download playlist", "Download selected tracks", "Remove downloaded playlist…", "Cancel", "Sync", "Import music…", "Local clip");
        libraryMenu.Items.Add(new Separator());
        var settings = new MenuItem { Header = "_Settings…", InputGestureText = "Ctrl+," };
        settings.Click += (_, _) => ShowSettings();
        libraryMenu.Items.Add(settings);
        var checkUpdates=new MenuItem { Header="Check for Updates…" };
        libraryMenu.Items.Add(checkUpdates);
        var editMenu = Menu(
            "_Edit",
            "Undo",
            "Redo",
            "Edit…",
            "Rename file",
            "Song Info",
            "New playlist",
            "Add to playlist",
            "Move up",
            "Remove from playlist",
            "Organize files by artist",
            "Delete tracks from server"
        );
        editMenu.SubmenuOpened += (_, _) =>
        {
            foreach (var item in editMenu.Items.OfType<MenuItem>().Take(2))
            {
                var action = (string)item.CommandParameter;
                var name = vm.Store.HistoryName(vm.Scope, action == "Redo");
                item.Header = name == null ? action : action + " " + name;
                item.IsEnabled = name != null;
                item.InputGestureText = action == "Redo" ? "Ctrl+Y" : "Ctrl+Z";
            }
        };
        var playbackMenu = Menu(
            "_Playback",
            "Toggle",
            "Previous",
            "Next",
            "Play",
            "Play full track once",
            "Play Next",
            "Add to Queue",
            "Remove from queue",
            "Library Shuffle",
            "Radio",
            "Artist radio",
            "Internet radio"
        );
        var castMenu=Menu("_Cast","Google Cast…","Resume on speaker","Pause on speaker","Previous on speaker","Next on speaker","Stop casting");
        castMenu.Header=new TextBlock { Text="\uEC15",FontFamily=new FontFamily("Segoe MDL2 Assets"),FontSize=16 };
        castMenu.ToolTip="Cast to a device";
        System.Windows.Automation.AutomationProperties.SetName(castMenu,"Cast to a device");
        AccessKeyManager.Register("C",castMenu);
        Menus.Items.Remove(castMenu);
        CastControls.Items.Add(castMenu);
        var repeat = new MenuItem { Header = "Repeat track", IsCheckable = true };
        repeat.Click += (s, e) => vm.Repeat = repeat.IsChecked;
        playbackMenu.Items.Add(repeat);
        ConfigureCastMenu(castMenu,repeat,Item);
        var viewMenu = Menu("_View");
        clicktunesAccent = ThemeCatalog.ResolveClicktunesAccent(vm.Store.Get("installation","clicktunesAccent"));
        fontKey = vm.Store.Get("installation","font") ?? "system";
        SetTextSize(TextSizePercent);
        FontWeight = vm.Store.Get("installation","boldText") == "on" ? FontWeights.Bold : FontWeights.Normal;
        ConfigureGlass();
        LibraryToolsScroll.SizeChanged += (_, _) => ArrangeLibraryTools();
        DeckLayout.SizeChanged += (_, _) => ArrangeDeckLayout();
        InitializeLetterIndex();
        ConfigureColumns();
        vm.RestoreSort(Songs.Columns.Select(ColumnKey));
        DisplayVisualizer(vm.Store.Get("installation", "visualizer") == "on");
        LimeMeterMode.Click += (_,_) => {
            int next=(VisualizerStyles.All.ToList().IndexOf(NowBars.MeterStyle)+1)%VisualizerStyles.All.Count;
            SetMeter(VisualizerStyles.All[next]);
        };
        DisplayMeter(VisualizerStyles.Read(vm.Store, "nowBars"));
        var strip = new MenuItem { Header = "Toggle player strip" };
        viewMenu.Items.Add(strip);
        strip.Click += (s, e) =>
        {
            if (Body.IsVisible)
            {
                normalHeight = ActualHeight;
                Body.Visibility = Visibility.Collapsed;
                RefreshAlbum();
                MinHeight = 170;
                Height = 170;
            }
            else
            {
                MinHeight = 260;
                Height = Math.Max(400, normalHeight);
                Body.Visibility = Visibility.Visible;
                RefreshAlbum();
            }
        };
        var dock = new MenuItem { Header = "Toggle queue panel" };
        viewMenu.Items.Add(dock);
        dock.Click += (s, e) => {
            Inspector.Visibility = Visibility.Collapsed;
            DockedQueue.Visibility = DockedQueue.IsVisible
                ? Visibility.Collapsed
                : Visibility.Visible;
        };
        LocalOptions.ContextMenu=new ContextMenu();
        foreach(var action in new[]{"Add local audio files…","New local playlist…","Add to local playlist…","Remove from local playlist","Delete local playlist…","Remove from Local library…"})
            LocalOptions.ContextMenu.Items.Add(Item(action));
        foreach(var group in new[]{PlexSource,LocalSource,NavSource}){
            group.IsExpanded=vm.Store.Get("installation",group.Name)!="closed";
            void Save(object sender,RoutedEventArgs e){
                if(e.OriginalSource==group)vm.Store.Set("installation",group.Name,group.IsExpanded?"open":"closed");
            }
            group.Expanded+=Save;group.Collapsed+=Save;
        }
        void UpdateSourceGroups(){
            PlexSource.Visibility=vm.Api!=null || vm.Store.Get("installation","lastScope")!=null?Visibility.Visible:Visibility.Collapsed;
            PlexSource.Header = vm.Api == null ? "Plex · Offline" :
                string.IsNullOrWhiteSpace(vm.LibraryName) ? "Plex" : $"Plex · {vm.LibraryName}";
            LocalSource.Visibility=vm.Store.HasLocalMusic || vm.SavedLocalPlaylists.Length>0?Visibility.Visible:Visibility.Collapsed;
        }
        UpdateSourceGroups();
        vm.PropertyChanged+=(_,e)=>{
            if(e.PropertyName is nameof(vm.Section) or nameof(vm.SavedLocalPlaylists) or nameof(vm.LibraryName) or nameof(vm.Caption))UpdateSourceGroups();
        };
        NavListsFolder.Expanded+=async (_,_)=>await PlaylistAction(vm.LoadNavPlaylists);
        const int minRail = 120, minDetails = 180, maxPane = 720;
        void ConstrainPanes()
        {
            if (Rail.Parent != Body) return; // Lime drawers have their own sizing.
            // Cap the rendered widths, not the user's preferred pixel widths. Shell is
            // measured after text zoom and stays within the window even if Body overflows.
            double available = Shell.ActualWidth - Body.Margin.Left - Body.Margin.Right - LibraryWidth.MinWidth;
            double reserved = Inspector.IsVisible ? minDetails : DockedQueue.IsVisible ? DockedQueue.Width : 0;
            double railLimit = Math.Clamp(Math.Floor(available - reserved), 0, maxPane);
            RailWidth.MinWidth = Math.Min(minRail, railLimit);
            RailWidth.MaxWidth = railLimit;
            double rail = Math.Clamp(RailWidth.Width.Value, RailWidth.MinWidth, railLimit);
            DetailsWidth.MaxWidth = Inspector.IsVisible
                ? Math.Clamp(Math.Floor(available - rail), minDetails, maxPane)
                : double.PositiveInfinity;
        }
        Shell.SizeChanged += (_, e) => { if (e.WidthChanged) ConstrainPanes(); };
        Rail.SizeChanged += (_, e) => { if (e.WidthChanged && Inspector.IsVisible) ConstrainPanes(); };
        DockedQueue.IsVisibleChanged += (_, _) => ConstrainPanes();
        void ConfigureSplitter(GridSplitter splitter, ColumnDefinition column, string setting, int minimum, double initial)
        {
            double preferred = int.TryParse(vm.Store.Get("installation", setting), out int saved)
                ? Math.Clamp(saved, minimum, maxPane) : initial;
            if (column == RailWidth)
                column.Width = new GridLength(preferred);
            else
                Inspector.IsVisibleChanged += (_, _) => {
                    column.MinWidth = Inspector.IsVisible ? minimum : 0;
                    column.Width = Inspector.IsVisible ? new GridLength(preferred) : GridLength.Auto;
                    ConstrainPanes();
                };
            void Save(bool reset = false)
            {
                if (!splitter.IsVisible || !column.Width.IsAbsolute) return;
                double requested = reset ? initial : Math.Clamp(Math.Round(column.Width.Value), minimum, maxPane);
                // A nudge against a temporary limit must not discard a wider saved size.
                if (!reset && preferred > column.MaxWidth && requested >= column.MaxWidth)
                    requested = preferred;
                column.Width = new GridLength(requested);
                if (requested == preferred) return;
                preferred = requested;
                vm.Store.Set("installation", setting, ((int)preferred).ToString());
            }
            splitter.DragCompleted += (_, e) => { if (!e.Canceled) Save(); };
            splitter.KeyUp += (_, e) => { if (e.Key is Key.Left or Key.Right) Save(); };
            splitter.KeyDown += (_, e) => {
                if (e.Key != Key.Enter || splitter.IsDragging) return;
                e.Handled = true;
                if (!e.IsRepeat) Save(reset: true);
            };
            splitter.PreviewMouseDoubleClick += (_, e) => {
                if (e.ChangedButton != MouseButton.Left) return;
                e.Handled = true;
                Save(reset: true);
            };
        }
        ConfigureSplitter(RailSplitter, RailWidth, "sidebarWidth", minRail, RailWidth.Width.Value);
        ConfigureSplitter(DetailsSplitter, DetailsWidth, "detailsWidth", minDetails, detailsPaneWidth);
        PlaylistLinks.SelectionChanged += async (_, _) =>
        {
            if (PlaylistLinks.SelectedItem is ListBoxItem { Tag: string id } && id != vm.CurrentPlaylistId)
                await PlaylistAction(() => vm.OpenPlaylist(id));
        };
        LocalPlaylistLinks.SelectionChanged += (_, _) =>
        {
            if (LocalPlaylistLinks.SelectedItem is LocalPlaylist list && list != vm.CurrentLocalPlaylist)
            {
                try { vm.OpenLocalPlaylist(list); }
                catch (Exception ex) { vm.Status = Session.Message(ex); }
            }
        };
        PlaylistFolder.ContextMenu = new ContextMenu();
        PlaylistFolder.ContextMenu.Items.Add(Item("New playlist"));
        PlaylistFolder.Expanded += async (_, _) => await PlaylistAction(vm.ReloadPlaylists);
        SizeChanged += (_, _) => { if(headPlayer==null)LimeShell.Height = Math.Clamp(ActualHeight*.48,160,444); };
        vm.PropertyChanged += (_,e) => {
            if(e.PropertyName is nameof(vm.Status) or nameof(vm.Playing) or nameof(vm.Current))RefreshLimeControls();
        };
        SizeChanged += (_, _) => AlbumPanel.Height = Math.Clamp(ActualHeight * .32 + 42, 104, 322);
        vm.TracksDeleted += () => {
            memberRequest?.Cancel();memberRequest=null;members=null;memberFailed=false;
            RefreshPlayerList();
        };
        vm.Queue.CollectionChanged += (_, _) => {
            if (AlbumPanel.IsVisible && QueueTab.IsChecked == true && !queueRefreshPending)
            {
                queueRefreshPending = true;
                Dispatcher.BeginInvoke(new Action(() => { queueRefreshPending = false; RefreshPlayerList(); }));
            }
        };
        Closed += (_, _) => { albumRequest?.Cancel(); memberRequest?.Cancel(); };
        Songs.IsVisibleChanged += (_, _) => RefreshDetails();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.SearchField))
                SearchField.SelectedItem = SearchField.Items.Cast<ComboBoxItem>().First(item => Equals(item.Tag, vm.SearchField));
            if(headPlayer!=null && limeNavOpen && e.PropertyName==nameof(vm.Section) && vm.Section!="Radio")
            {limeShelfOpen=true;LayoutLimeDrawers();}
            if(e.PropertyName is nameof(vm.Selected) or nameof(vm.PlayingTrackId))RefreshDetails();
            if (e.PropertyName == nameof(vm.Section) && vm.Section == "Local playlists") LocalPlaylistFolder.IsExpanded = true;
            if(e.PropertyName==nameof(vm.Section))ImportMusicButton.Visibility=SearchField.Visibility=vm.Section=="Songs"?Visibility.Visible:Visibility.Collapsed;
            if (e.PropertyName == nameof(vm.Now)) RefreshAlbum();
            if (e.PropertyName == nameof(vm.Section))
                PlaylistLinks.SelectedItem = PlaylistLinks.Items.Cast<ListBoxItem>().FirstOrDefault(item => Equals(item.Tag, vm.CurrentPlaylistId));
            if (e.PropertyName is nameof(vm.Section) or nameof(vm.Stations)) DisplayRadio();
            if (e.PropertyName is nameof(vm.Section) or nameof(vm.ArtistProfile)) DisplayArtist();
            if (e.PropertyName == nameof(vm.ArtistTracksVisible)) RestoreArtistView();
            if (e.PropertyName==nameof(vm.SearchText) && vm.Section=="Artist" && vm.SearchText.Length>0)
                ShowArtistTracks(true);
            if (e.PropertyName == nameof(vm.Section) && vm.IsStationQueue)
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                {
                    if (!vm.IsStationQueue || Songs.Items.Count == 0) return;
                    Songs.SelectedIndex = 0;
                    Songs.CurrentCell = new DataGridCellInfo(Songs.Items[0], Songs.Columns.First(c => c.Visibility == Visibility.Visible));
                    Songs.Focus();
                }));
            if (e.PropertyName is nameof(vm.DisplayRows) or nameof(vm.Section))
                Dispatcher.BeginInvoke(new Action(UpdateSongSort));
            if (e.PropertyName == nameof(vm.Playlists))
                DisplayPlaylists();
        };
        Songs.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (ItemsControl.ContainerFromElement(Songs,e.OriginalSource as DependencyObject) is DataGridRow row && !row.IsSelected)
                Songs.SelectedItem = row.Item;
        };
        Songs.PreviewMouseLeftButtonDown += BeginTrackGesture;
        Songs.PreviewMouseMove += DragTracks;
        Songs.PreviewMouseLeftButtonUp += FinishTrackClick;
        Songs.ContextMenu = new ContextMenu();
        foreach (
            var n in new[]
            {
                "Play",
                "Add to local playlist…",
                "Download selected tracks",
                "Remove downloads…",
                "Shuffle artist",
                "Sonically similar radio",
                "Edit…",
                "Add to playlist",
                "Play Next",
                "Add to Queue",
                "Song Info",
                "Play full track once",
                "Remove from queue",
                "Remove from playlist",
                "Rename file",
                "Organize files by artist",
                "Delete tracks from server",
            }
        )
            Songs.ContextMenu.Items.Add(Item(n));
        var fixMatch = new MenuItem { Header = "Fix match…", Visibility = Visibility.Collapsed };
        Songs.ContextMenu.Items.Insert(7, fixMatch);
        (Mixamp.Core.Track Song, Plex? Api, Scope Scope)? matchTarget = null;
        Songs.ContextMenu.Opened += (_, _) =>
        {
            matchTarget = vm.Selection() is [var song] && vm.CanFixMatch(song) ? (song, vm.Api, vm.Scope) : null;
            fixMatch.Visibility = matchTarget == null ? Visibility.Collapsed : Visibility.Visible;
        };
        fixMatch.Click += (_, _) =>
        {
            if (matchTarget is { } target && vm.Selection() is [var song] &&
                ReferenceEquals(song, target.Song) && vm.Api == target.Api && vm.Scope == target.Scope)
                vm.FixMatch(song);
        };
        Closed += (_,_) => { var head=headPlayer;headPlayer=null;head?.Close(); };
        try
        {
            FontSize = 12 * new Windows.UI.ViewManagement.UISettings().TextScaleFactor;
        }
        catch (Exception)
        {
            FontSize = SystemFonts.MessageFontSize;
        }
        Apply(vm.Store.Get("installation", "theme"));
        Closed += (s, e) => vm.Dispose();
        Closing += (_,_)=>vm.SaveLibrarySearch();
        bool StartupUpdates()=>vm.Store.Get("installation","startupUpdates")=="on";
        bool checkingUpdates=false;
        async Task CheckUpdates(bool manual)
        {
            if(checkingUpdates)return;
            checkingUpdates=true;
            checkUpdates.IsEnabled=false;
            bool installing=false;
            try
            {
                var result=await AppUpdates.Check();
                if(!IsLoaded || (!manual && !StartupUpdates()))return;
                var owner=Application.Current.Windows.OfType<Window>().FirstOrDefault(w=>w.IsActive) ?? this;
                if(result.Available)
                {
                    if(MessageBox.Show(owner,$"Mixamp {result.Latest} is available. Download the update, install it, and restart Mixamp?",
                        "Mixamp update",MessageBoxButton.YesNo,MessageBoxImage.Information)==MessageBoxResult.Yes)
                    {
                        installing=true;
                        vm.Status=$"Downloading and verifying Mixamp {result.Latest}…";
                        await WindowsUpdate.Prepare(result.Latest);
                        Close();
                    }
                }
                else if(manual)MessageBox.Show(owner,$"Mixamp {result.Installed} is up to date.","Check for Updates");
            }
            catch(Exception ex){if(manual || installing)vm.Status=(installing?"Update failed. ":"Could not check for updates. ")+Session.Message(ex);}
            finally{checkingUpdates=false;checkUpdates.IsEnabled=true;}
        }
        checkUpdates.Click+=async (_,_)=>await CheckUpdates(true);
        Loaded += async (s, e) =>
        {
            try
            {
                if (benchmark)
                {
                    await Bench(args[2], args[3]);
                    return;
                }
                if (smoke)
                {
                    await Smoke(args[1]);
                    return;
                }
                if (appearanceSmoke)
                {
                    return;
                }
                if (probe)
                {
                    await Probe(args[1], args[2], args[3]);
                    return;
                }
                if(StartupUpdates())_ = CheckUpdates(false);
                await vm.Resume();
                if(vm.HasNav && vm.Section!="Navidrome library")await vm.RefreshNavStations();
            }
            catch (Exception ex)
            {
                vm.Status = Session.Message(ex);
            }
        };
        if (appearanceSmoke)
        {
            EventHandler? rendered = null;
            rendered = async (_, _) =>
            {
                ContentRendered -= rendered;
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                await SmokeAppearance(args[1]);
            };
            ContentRendered += rendered;
        }
        SystemParameters.StaticPropertyChanged += (s, e) =>
        {
            if (e.PropertyName == "HighContrast")
                Apply(theme);
        };
    }

    async void OpenNavPlaylist(object sender,RoutedEventArgs e)
    {
        if(((Button)sender).DataContext is NavPlaylist list)await PlaylistAction(()=>vm.OpenNav("Navidrome playlists",list));
    }
    void ShowLocalOptions(object sender,RoutedEventArgs e)
    {
        LocalOptions.ContextMenu!.PlacementTarget=LocalOptions;
        LocalOptions.ContextMenu.Placement=PlacementMode.Bottom;
        LocalOptions.ContextMenu.IsOpen=true;
    }

    static string ColumnKey(DataGridColumn column) =>
        column.SortMemberPath==nameof(Mixamp.Core.Track.TrackArtistSortKey) ? nameof(Mixamp.Core.Track.ArtistDisplay) :
        column.SortMemberPath==nameof(Mixamp.Core.Track.AlbumArtistSortKey) ? nameof(Mixamp.Core.Track.Artist) :
        column.SortMemberPath==nameof(Mixamp.Core.Track.AddedAt) ? nameof(Mixamp.Core.Track.AddedAt) :
        column is DataGridBoundColumn { Binding: Binding binding } ? binding.Path.Path : column.SortMemberPath;

    void RememberWindowLayout()
    {
        if(vm.Store.Get("installation","windowBounds") is {} saved)
        {
            Rect bounds;
            try { bounds=Rect.Parse(saved); }
            catch(FormatException){bounds=Rect.Empty;}
            catch(InvalidOperationException){bounds=Rect.Empty;}
            if(!bounds.IsEmpty && double.IsFinite(bounds.Width) && double.IsFinite(bounds.Height) &&
                double.IsFinite(bounds.X) && double.IsFinite(bounds.Y))
            {
                double left=SystemParameters.VirtualScreenLeft,top=SystemParameters.VirtualScreenTop;
                Width=Math.Clamp(bounds.Width,MinWidth,Math.Max(MinWidth,SystemParameters.VirtualScreenWidth));
                Height=Math.Clamp(bounds.Height,MinHeight,Math.Max(MinHeight,SystemParameters.VirtualScreenHeight));
                WindowStartupLocation=WindowStartupLocation.Manual;
                Left=Math.Clamp(bounds.X,left,left+Math.Max(0,SystemParameters.VirtualScreenWidth-Width));
                Top=Math.Clamp(bounds.Y,top,top+Math.Max(0,SystemParameters.VirtualScreenHeight-Height));
            }
        }
        bool maximized=vm.Store.Get("installation","windowMaximized")=="yes";
        if(maximized)WindowState=WindowState.Maximized;
        StateChanged+=(_,_)=>{if(WindowState!=WindowState.Minimized)maximized=WindowState==WindowState.Maximized;};
        Closing+=(_,_)=>{
            var bounds=RestoreBounds;
            if(bounds.IsEmpty)return;
            if(Body.Visibility==Visibility.Collapsed && normalHeight>=260)bounds.Height=normalHeight;
            vm.Store.Set("installation","windowBounds",bounds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            vm.Store.Set("installation","windowMaximized",maximized?"yes":"no");
        };
    }

    DataGridColumnHeader? draggingColumn;

    void ConfigureColumns()
    {
        var menu = new ContextMenu();
        var settings = vm.Store.Get("installation", "songColumns");
        var visible = settings?.Split('|').ToHashSet();
        var lengthConverter=new DataGridLengthConverter();
        var order=vm.Store.Get("installation","songColumnOrder")?.Split('|') ?? [];
        int nextIndex=0;
        foreach(var key in order.Distinct())
            if(Songs.Columns.FirstOrDefault(c=>ColumnKey(c)==key) is {} ordered)ordered.DisplayIndex=nextIndex++;
        foreach (var column in Songs.Columns)
        {
            string key = ColumnKey(column);
            if(vm.Store.Get("installation","songColumnWidth/"+key) is {} width)
                column.Width=(DataGridLength)lengthConverter.ConvertFromInvariantString(width)!;
            if (visible != null)
                column.Visibility = visible.Contains(key) ? Visibility.Visible : Visibility.Collapsed;
            var toggle = new MenuItem { Header = column.Header, IsCheckable = true,
                IsChecked = column.Visibility == Visibility.Visible, StaysOpenOnClick = true };
            menu.Items.Add(toggle);
            toggle.Click += (_, _) =>
            {
                column.Visibility = toggle.IsChecked ? Visibility.Visible : Visibility.Collapsed;
                var shown = Songs.Columns.Where(c => c.Visibility == Visibility.Visible);
                vm.Store.Set("installation", "songColumns", string.Join("|", shown.Select(ColumnKey)));
                EnableToggles();
            };
        }
        void EnableToggles()
        {
            var items = menu.Items.Cast<MenuItem>();
            int count = items.Count(i => i.IsChecked);
            foreach (var item in items)
                item.IsEnabled = !item.IsChecked || count > 1;
        }
        EnableToggles();
        var headers = new Style(typeof(DataGridColumnHeader), (Style)FindResource(typeof(DataGridColumnHeader)));
        headers.Setters.Add(new Setter(ContextMenuProperty, menu));
        headers.Setters.Add(new Setter(ToolTipProperty,"Click to sort, drag to reorder, or drag the divider to resize. Drag back or press Esc to cancel a move."));
        headers.Setters.Add(new EventSetter(LoadedEvent,new RoutedEventHandler(UpdateHeaderGrips)));
        headers.Setters.Add(new EventSetter(SizeChangedEvent,new SizeChangedEventHandler(UpdateHeaderGrips)));
        DataGridColumnHeader? pressedHeader=null;
        double pressX=0;
        headers.Setters.Add(new EventSetter(PreviewMouseLeftButtonDownEvent,new MouseButtonEventHandler((sender,e)=>{
            pressedHeader=(DataGridColumnHeader)sender;
            pressX=e.GetPosition(pressedHeader).X;
        })));
        Songs.ColumnHeaderStyle = headers;
        Songs.CanUserReorderColumns=true;
        void SaveOrder()=>vm.Store.Set("installation","songColumnOrder",
            string.Join("|",Songs.Columns.OrderBy(c=>c.DisplayIndex).Select(ColumnKey)));

        // Keep WPF's floating header and native divider gestures. Offset its
        // insertion marker only where our earlier snap changes the target.
        Control? marker=null;
        var keep=new ToolTip {Content="Keep here",Placement=PlacementMode.Top,IsHitTestVisible=false};
        double furthest=0;
        Songs.ColumnReordering+=(_,e)=>{
            draggingColumn=pressedHeader;
            furthest=0;
            keep.PlacementTarget=draggingColumn;
            marker=e.DropLocationIndicator;
            PreviewDrop();
        };
        Songs.ColumnHeaderDragDelta+=(_,_)=>PreviewDrop();
        Songs.ColumnHeaderDragCompleted+=(_,e)=>{
            var column=draggingColumn?.Column;
            var target=e.Canceled ? null : PreviewDrop();
            keep.IsOpen=false;
            keep.PlacementTarget=null;
            marker=null;
            draggingColumn=pressedHeader=null;
            if(column==null || e.Canceled)return;
            // WPF finishes its own drop after this event, even if the pointer
            // left the header. Settle on the previewed slot, including no-op.
            int original=column.DisplayIndex, desired=target?.DisplayIndex ?? original;
            Dispatcher.InvokeAsync(()=>{
                if(column.DisplayIndex!=desired)column.DisplayIndex=desired;
                if(desired!=original)SaveOrder();
            });
        };
        DataGridColumn? PreviewDrop()
        {
            if(draggingColumn is not {Column:not null} header)return null;
            var point=Mouse.GetPosition(header);
            var (target,shift)=ColumnDrop(header,pressX,point,furthest);
            if(target!=null)furthest=Math.Max(furthest,Math.Abs(point.X-pressX));
            keep.IsOpen=target==null;
            if(marker!=null)
            {
                marker.Opacity=target==null ? 0 : 1;
                marker.RenderTransform=shift==0 ? Transform.Identity : new TranslateTransform(shift,0);
            }
            return target;
        }
        Closing+=(_,_)=>{
            foreach(var column in Songs.Columns)
                vm.Store.Set("installation","songColumnWidth/"+ColumnKey(column),lengthConverter.ConvertToInvariantString(column.Width)!);
        };
    }

    (DataGridColumn? Target,double Shift) ColumnDrop(DataGridColumnHeader header,double start,Point point,double furthest=0)
    {
        var column=header.Column;
        double x=point.X;
        // The return zone grows behind the pointer without delaying an initial swap.
        if(point.Y<0 || point.Y>=header.ActualHeight || Math.Abs(x-start)<Math.Clamp(furthest-3,10,25))return (null,0);
        int direction=Math.Sign(x-start);
        double edge=direction>0 ? column.ActualWidth : 0;
        double nativeEdge=x>=column.ActualWidth/2 ? column.ActualWidth : 0;
        DataGridColumn? target=null;
        for(int i=column.DisplayIndex+direction;i>=0 && i<Songs.Columns.Count;i+=direction)
        {
            var next=Songs.ColumnFromDisplayIndex(i);
            if(next.Visibility!=Visibility.Visible)continue;
            // Swap once after a short tug, then only when the pointer enters
            // another header. WPF itself switches at each header's midpoint.
            double into=(x-edge)*direction;
            if(target!=null && into<12)break;
            edge+=direction*next.ActualWidth;
            if(into>=next.ActualWidth/2)nativeEdge=edge;
            target=next;
        }
        return (target,target==null ? 0 : edge-nativeEdge);
    }

    static void UpdateHeaderGrips(object sender,RoutedEventArgs _)
    {
        // Native left grip resizes the previous visible column. Leave a
        // usable center for dragging and sorting even on Disc and #.
        var header=(DataGridColumnHeader)sender;
        double width=Math.Clamp((header.ActualWidth-24)/2,4,24);
        foreach(var name in new[]{"PART_LeftHeaderGripper","PART_RightHeaderGripper"})
            if(header.Template?.FindName(name,header) is Thumb grip)
                grip.Width=width;
    }

    async Task PlaylistAction(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { vm.Status = Session.Message(ex); }
    }

    void DisplayPlaylists()
    {
        PlaylistLinks.Items.Clear();
        foreach (var entry in vm.Playlists)
        {
            var item = new ListBoxItem { Content = entry.Name, ToolTip = entry.Name,
                Tag = entry.Id, Padding = new Thickness(6, 3, 2, 3), ContextMenu = new ContextMenu() };
            if (!entry.Smart) EnablePlaylistDrop(item,entry);
            item.ContextMenu.Items.Add(new MenuItem { Header = "New playlist",
                Command = vm.Action, CommandParameter = "New playlist" });
            var download = new MenuItem { Header = "Download playlist" };
            download.Click += async (_,_) => await PlaylistAction(() => vm.DownloadPlaylist(entry));
            item.ContextMenu.Items.Add(download);
            var remove = new MenuItem { Header = "Remove playlist" };
            remove.Click += async (_, _) => await PlaylistAction(() => vm.DeletePlaylist(entry));
            item.ContextMenu.Items.Add(remove);
            PlaylistLinks.Items.Add(item);
        }
        PlaylistLinks.SelectedItem = PlaylistLinks.Items.Cast<ListBoxItem>().FirstOrDefault(item => Equals(item.Tag, vm.CurrentPlaylistId));
    }

    static SolidColorBrush Paint(string hex) => new((Color)ColorConverter.ConvertFromString(hex));

    static SolidColorBrush MixPaint(string accent, string paper, double amount)
    {
        var a = Paint(accent).Color;
        var b = Paint(paper).Color;
        byte Mix(byte color, byte background) => (byte)Math.Round(color * amount + background * (1 - amount));
        return new(Color.FromRgb(Mix(a.R,b.R), Mix(a.G,b.G), Mix(a.B,b.B)));
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    void ApplyCaption()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0)
        {
            ApplyPlayerChrome(false);
            return;
        }
        static int ColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);
        // GlassTint is the deck's top color, including LimeWireframe's custom gradient.
        var chrome = ((SolidColorBrush)FindResource("GlassTint")).Color;
        var ink = ((SolidColorBrush)FindResource("Ink")).Color;
        int dark = !SystemParameters.HighContrast && chrome.R + chrome.G + chrome.B < 384 ? 1 : 0;
        DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));    // DWMWA_USE_IMMERSIVE_DARK_MODE
        ApplyGlass(handle);
        // An explicit caption color paints a solid strip over the extended DWM frame.
        int caption = glassActive || SystemParameters.HighContrast ? -1 : ColorRef(chrome);
        int title = SystemParameters.HighContrast ? -1 : ColorRef(ink);
        DwmSetWindowAttribute(handle, 35, ref caption, sizeof(int)); // DWMWA_CAPTION_COLOR
        DwmSetWindowAttribute(handle, 36, ref title, sizeof(int));   // DWMWA_TEXT_COLOR
    }

    Window? headPlayer;
    int limeView, shellIndex;
    bool limeNavOpen, limeShelfOpen;
    int bodyIndex;
    double previousBrowseWidth;
    void ScrollPlaylists(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        // The nested ListBox otherwise consumes wheel events even when it cannot scroll.
        e.Handled = true;
        NavigationScroll.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            { RoutedEvent = System.Windows.Input.Mouse.MouseWheelEvent, Source = NavigationScroll });
    }

    async void BrowseBackward(object sender, RoutedEventArgs e) => await PlaylistAction(() => vm.NavigateHistory(false));
    async void BrowseForwardClick(object sender, RoutedEventArgs e) => await PlaylistAction(() => vm.NavigateHistory(true));

    void ArrangeLibraryTools()
    {
        // Keep the title and search reachable when either splitter narrows the library.
        bool narrow = LibraryToolsScroll.ActualWidth < 670 + (FontSize - 12) * 20;
        Grid.SetColumn(TrackSearch, narrow ? 0 : 1);
        Grid.SetRow(TrackSearch, narrow ? 1 : 0);
        TrackSearch.Margin = new Thickness(0, narrow ? 6 : 0, 0, 0);
    }

    void ArrangeDeckLayout()
    {
        bool amp = theme == "Bitstream 98" && !SystemParameters.HighContrast;
        bool stacked = amp || DeckLayout.ActualWidth < (glassActive ? 650 : 610);
        double gap = glassActive ? 14 : 8;
        PlayerScreen.Margin = stacked ? new Thickness(0,0,0,!glassActive ? 4 : amp ? 6 : 8) : new Thickness(gap,0,gap,0);
        Grid.SetColumn(PlayerScreen, stacked ? 0 : 1);
        Grid.SetColumnSpan(PlayerScreen, stacked ? 3 : 1);
        Grid.SetRow(TransportCapsule, stacked ? 1 : 0);
        Grid.SetRow(VolumeCapsule, stacked ? 1 : 0);
    }

    readonly ColumnDefinition foldedRail=new(){Width=new GridLength(0)};
    void ToggleLimeNav(object sender,RoutedEventArgs e){limeNavOpen=!limeNavOpen;LayoutLimeDrawers();}
    void ToggleLimeShelf(object sender,RoutedEventArgs e){limeShelfOpen=!limeShelfOpen;LayoutLimeDrawers();}
    double gripStartX,gripStartWidth,gripScale;
    double WingWidth(Thumb grip)=>grip==BrowseGrip?BrowseWing.Width:LibraryWing.Width;
    double WingScale=>headPlayer!.Width/(236+(limeNavOpen?BrowseWing.Width:0)+(limeShelfOpen?LibraryWing.Width:0));
    void BeginWingResize(object sender,DragStartedEventArgs e){
        var grip=(Thumb)sender;
        gripStartX=grip.PointToScreen(Mouse.GetPosition(grip)).X;
        gripStartWidth=WingWidth(grip);
        gripScale=WingScale*VisualTreeHelper.GetDpi(grip).DpiScaleX;
    }
    void DragWingResize(object sender,DragDeltaEventArgs e){
        var grip=(Thumb)sender;
        double dx=grip.PointToScreen(Mouse.GetPosition(grip)).X-gripStartX;
        ResizeWing(grip,gripStartWidth+(grip==BrowseGrip?-dx:dx)/gripScale);
    }
    void ResizeWing(Thumb grip,double width){
        double other=grip==BrowseGrip?(limeShelfOpen?LibraryWing.Width:0):(limeNavOpen?BrowseWing.Width:0);
        double max=Math.Clamp(Math.Floor(SystemParameters.WorkArea.Width/WingScale-236-other),190,4096);
        (grip==BrowseGrip?BrowseWing:LibraryWing).Width=Math.Clamp(Math.Round(width),190,max);
        LayoutLimeDrawers();
    }
    void PersistWing(Thumb grip)=>vm.Store.Set("installation",grip==BrowseGrip?"browseWidth":"libraryWidth",((int)WingWidth(grip)).ToString());
    void SaveWingResize(object sender,DragCompletedEventArgs e)=>PersistWing((Thumb)sender);
    void WingResizeKey(object sender,KeyEventArgs e){
        if(e.Key is not (Key.Left or Key.Right))return;
        var grip=(Thumb)sender;
        ResizeWing(grip,WingWidth(grip)+((grip==BrowseGrip)==(e.Key==Key.Left)?16:-16));
        PersistWing(grip);e.Handled=true;
    }
    void LayoutLimeDrawers()
    {
        if(headPlayer is not {} head)return;
        var screen=SystemParameters.WorkArea;
        BrowseScreen.Width=BrowseWing.Width-93;BrowseStretch.Width=BrowseWing.Width-96;
        LibraryScreen.Width=LibraryWing.Width-91;LibraryStretch.Width=LibraryWing.Width-92;
        double width=236+(limeNavOpen?BrowseWing.Width:0)+(limeShelfOpen?LibraryWing.Width:0);
        double scale=Math.Min(283d/236,screen.Width/width);
        double left=limeNavOpen?BrowseWing.Width*scale:0;
        BrowseWing.Visibility=limeNavOpen?Visibility.Visible:Visibility.Collapsed;
        LibraryWing.Visibility=limeShelfOpen?Visibility.Visible:Visibility.Collapsed;
        if(limeNavOpen && RadioPane.Parent==LibraryRows){
            LibraryRows.Children.Remove(RadioPane);NavigationStack.Children.Add(RadioPane);
            RadioPane.MaxHeight=320;
        }
        if(!limeNavOpen && RadioPane.Parent==NavigationStack)RestoreRadioPane();
        Rail.Visibility=limeNavOpen?Visibility.Visible:Visibility.Collapsed;
        Body.Visibility=limeShelfOpen?Visibility.Visible:Visibility.Collapsed;
        head.Width=width*scale;
        head.Left=Math.Clamp(head.Left+previousBrowseWidth-left,screen.Left,Math.Max(screen.Left,screen.Right-head.Width));
        previousBrowseWidth=left;
    }
    void RestoreRadioPane(){
        NavigationStack.Children.Remove(RadioPane);
        LibraryRows.Children.Insert(0,RadioPane);
        RadioPane.ClearValue(MaxHeightProperty);
    }
    void DisplayLimeView()
    {
        LimeVisor.Visibility = limeView==0 ? Visibility.Visible : Visibility.Collapsed;
        LimeTracks.Visibility = limeView==1 ? Visibility.Visible : Visibility.Collapsed;
        LimeTone.Visibility = limeView==2 ? Visibility.Visible : Visibility.Collapsed;
        LimeMeterLabel.Text = limeView switch { 1=>"Queue", 2=>"EQ", _=>LimeBars.MeterStyle };
    }
    void NextLimeView(object sender,RoutedEventArgs e){limeView=(limeView+1)%3;DisplayLimeView();}
    void PreviousLimeView(object sender,RoutedEventArgs e){limeView=(limeView+2)%3;DisplayLimeView();}
    void MinimizeLime(object sender,RoutedEventArgs e)=>(headPlayer??this).WindowState=WindowState.Minimized;
    void CloseLime(object sender,RoutedEventArgs e)=>Close();
    void DragLimeHead(object sender,MouseButtonEventArgs e)
    {
        if (theme != "LimeWireframe" || SystemParameters.HighContrast || e.LeftButton != MouseButtonState.Pressed) return;
        var window = sender == PlayerDeck ? this : headPlayer;
        if (window == null) return;
        // A caption may be a Run inside a link, or artwork inside a button.
        for (var part = e.OriginalSource as DependencyObject; part != null && part != sender;)
        {
            if (part is Control or System.Windows.Documents.Hyperlink ||
                part == BrowseScreen || part == LibraryScreen || part == AlbumPanel) return;
            part = part is FrameworkContentElement text ? text.Parent : VisualTreeHelper.GetParent(part);
        }
        e.Handled = true;
        window.DragMove();
    }
    void OpenLimeHead()
    {
        if(headPlayer!=null || !IsVisible)return;
        limeNavOpen=limeShelfOpen=false;
        shellIndex=Shell.Children.IndexOf(LimeShell);
        Shell.Children.Remove(LimeShell);
        LimeShell.Height=double.NaN;
        bodyIndex=Shell.Children.IndexOf(Body);
        Shell.Children.Remove(Body);
        Body.Children.Remove(Rail);
        RailSplitter.Visibility=Visibility.Collapsed;
        Body.ColumnDefinitions.Remove(RailWidth);
        Body.ColumnDefinitions.Insert(0,foldedRail);
        if(int.TryParse(vm.Store.Get("installation","browseWidth"),out int left) && left is >=190 and <=4096)BrowseWing.Width=left;
        if(int.TryParse(vm.Store.Get("installation","libraryWidth"),out int right) && right is >=190 and <=4096)LibraryWing.Width=right;
        previousBrowseWidth=0;
        BrowseScreen.Child=Rail;
        LibraryScreen.Child=Body;
        Rail.Padding=new Thickness(2);
        Rail.Background=BrowseScreen.Background;
        Body.Background=LibraryScreen.Background;
        Body.ColumnDefinitions[1].MinWidth=0;
        LibraryToolsScroll.HorizontalScrollBarVisibility=ScrollBarVisibility.Auto;
        LibraryTools.Margin=new Thickness(2);
        var head = new Window {
            Title="Mixamp", Width=283,Height=485, WindowStyle=WindowStyle.None,
            AllowsTransparency=true,Background=Brushes.Transparent,ResizeMode=ResizeMode.NoResize,
            WindowStartupLocation=WindowStartupLocation.Manual,
            Left=Left+(ActualWidth-283)/2,Top=Top,DataContext=vm,Content=LimeShell
        };
        foreach(var palette in Resources.MergedDictionaries)head.Resources.MergedDictionaries.Add(palette);
        head.SetResourceReference(ForegroundProperty,"Ink");
        head.PreviewKeyDown+=PlaybackKey;
        headPlayer=head;
        LayoutLimeDrawers();
        head.Closed+=(_,_)=>{if(headPlayer==head){headPlayer=null;Close();}};
        head.Show();
        Hide();
        head.Activate();
    }
    void RestoreLimeLibrary()
    {
        if(headPlayer is not {} head)return;

        headPlayer=null;
        head.Content=null;
        BrowseScreen.Child=LibraryScreen.Child=null;
        BrowseWing.Visibility=LibraryWing.Visibility=Visibility.Collapsed;
        Body.ColumnDefinitions[1].MinWidth=220;
        Rail.Padding=new Thickness(8,12,8,12);
        Rail.SetResourceReference(Border.BackgroundProperty,"Side");
        LibraryToolsScroll.HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled;
        LibraryTools.Margin=new Thickness(12,10,12,10);
        Body.ColumnDefinitions.Remove(foldedRail);
        Body.ColumnDefinitions.Insert(0,RailWidth);
        Body.Children.Insert(0,Rail);
        RailSplitter.Visibility=Visibility.Visible;
        if(RadioPane.Parent==NavigationStack)RestoreRadioPane();
        Rail.Visibility=Body.Visibility=Visibility.Visible;
        Body.ClearValue(Panel.BackgroundProperty);
        Shell.Children.Insert(bodyIndex,Body);
        Shell.Children.Insert(shellIndex,LimeShell);
        LimeShell.Height=Math.Clamp(ActualHeight*.48,160,444);

        Show();
        head.Close();
        Activate();
    }

    bool updatingLime;
    void RefreshLimeControls()
    {
        if (LimeShell.Visibility != Visibility.Visible) return;
        updatingLime = true;
        var tone = ToneProfile.Choose(vm.EqMode, vm.Current?.Genre ?? "");
        LimeBass.Value = tone.Low;
        LimeMid.Value = tone.Mid;
        LimeTreble.Value = tone.High;
        LimeVisor.Background = vm.Playing || LimeBars.MeterStyle == VisualizerStyles.Off ? Brushes.Black : Brushes.Transparent;
        updatingLime = false;
    }

    void LimeGainChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (updatingLime || !IsLoaded || !LimeShell.IsVisible) return;
        vm.EqMode = ToneProfile.Custom(LimeBass.Value,LimeMid.Value,LimeTreble.Value);
    }

    async void PlayLimeQueue(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox list || ItemsControl.ContainerFromElement(list,e.OriginalSource as DependencyObject) is not ListBoxItem row) return;
        try { await vm.PlayExpanded(list.ItemContainerGenerator.IndexFromContainer(row),row.DataContext); }
        catch(Exception ex){vm.Status=Session.Message(ex);}
    }

    async void LimeStop(object sender, RoutedEventArgs e)
    {
        try { await vm.Run("Stop"); } catch(Exception ex){vm.Status=Session.Message(ex);}
    }

    DrawingBrush BrushedSilver(Brush face, double height)
    {
        // Give the grain a similar pitch on the narrow menu and the much taller player.
        var surface = new RectangleGeometry(new Rect(0,0,960,height));
        var layers = new DrawingGroup();
        layers.Children.Add(new GeometryDrawing(face, null, surface));
        layers.Children.Add(new GeometryDrawing((Brush)FindResource("ClicktunesGrain"), null, surface));
        var result = new DrawingBrush(layers);
        result.Freeze();
        return result;
    }

    void Apply(string? name)
    {
        var selected = ThemeCatalog.Resolve(name);
        theme = selected.Name;
        var p = selected.Palette;
        // The window tracks Windows text scaling. The user's app zoom is applied separately to Shell.
        double scale = FontSize / 12d;
        var deckTopColor=Paint(p.DeckTop).Color;
        var deckBottomColor=Paint(p.DeckBottom).Color;
        var lineColor=Paint(p.Line).Color;
        static Color Alpha(Color color,byte alpha)=>Color.FromArgb(alpha,color.R,color.G,color.B);
        var dict = new ResourceDictionary
        {
            ["HeadingSize"] = 22 * scale, ["PlayingSize"] = 17 * scale, ["SidebarSize"] = 14 * scale,
            ["RowSize"] = 13 * scale, ["SectionSize"] = 11 * scale, ["MetaSize"] = 12 * scale,
            ["Canvas"] = Paint(p.Canvas), ["Side"] = Paint(p.Side), ["Paper"] = Paint(p.Paper),
            ["Stripe"] = Paint(p.Stripe), ["Ink"] = Paint(p.Ink), ["Muted"] = Paint(p.Muted),
            ["Accent"] = Paint(p.Accent), ["Tint"] = Paint(p.Tint), ["Line"] = Paint(p.Line),
            ["Deck"] = new LinearGradientBrush(deckTopColor,deckBottomColor,90),
            ["GlassTint"] = theme == "LimeWireframe" ? Paint(p.Side) : new SolidColorBrush(deckTopColor),
            ["CapsuleFace"] = new LinearGradientBrush(Alpha(deckTopColor,220),Alpha(deckBottomColor,150),90),
            ["CapsuleRim"] = new LinearGradientBrush(Alpha(Color.FromRgb(255,255,255),210),Alpha(lineColor,150),90)
        };
        if (SystemParameters.HighContrast)
        {
            foreach (var k in new[] { "Deck", "Canvas", "Side", "Paper", "Stripe", "Tint" })
                dict[k] = SystemColors.WindowBrush;
            foreach (var k in new[] { "Ink", "Muted", "Line" })
                dict[k] = SystemColors.WindowTextBrush;
            dict["Accent"] = SystemColors.HighlightBrush;
            dict["CapsuleFace"] = SystemColors.WindowBrush;
            dict["CapsuleRim"] = SystemColors.WindowTextBrush;
        }
        bool clicktunes = (theme is ThemeCatalog.Clicktunes or ThemeCatalog.ClicktunesDark) && !SystemParameters.HighContrast;
        bool darkTunes = clicktunes && theme == ThemeCatalog.ClicktunesDark;
        bool silver = clicktunes && !darkTunes;
        bool ampTheme = theme=="Bitstream 98" && !SystemParameters.HighContrast;
        dict["SourceReady"] = SystemParameters.HighContrast ? dict["Ink"] : Paint("#6A9976");
        dict["SourceWarning"] = SystemParameters.HighContrast ? dict["Ink"] : Paint("#BC853E");
        dict["NavHover"] = clicktunes ? MixPaint(p.Tint,p.Side,.54) : dict["Tint"];
        string marker = clicktunesAccent.Name == "Graphite" ? (darkTunes ? "#89BAF2" : "#23538A") :
            darkTunes ? clicktunesAccent.Top : clicktunesAccent.Bottom;
        dict["PlayingAccent"] = silver ? MixPaint(marker,p.Ink,.5) : darkTunes ? Paint(marker) : dict["Accent"];
        LinearGradientBrush Gradient(string top,string bottom) => new(Paint(top).Color,Paint(bottom).Color,90);
        dict["PlayerDisplay"] = clicktunes ? FindResource("ClicktunesLcd") :
            dict[theme is "Bitstream 98" or "LimeWireframe" ? "Paper" : "Side"];
        if (clicktunes) dict["ClicktunesLcdText"] = Paint("#313329");
        // Keep the visualizer, seek bar and expanded queue legible on the light LCD.
        if (darkTunes)
        {
            var lcd = ThemeCatalog.Resolve(ThemeCatalog.Clicktunes).Palette;
            PlayerContent.Resources["Ink"] = Paint(lcd.Ink);
            PlayerContent.Resources["Muted"] = Paint(lcd.Muted);
            PlayerContent.Resources["Accent"] = Paint(lcd.Accent);
            PlayerContent.Resources["Paper"] = Paint(lcd.Paper);
        }
        else
            foreach (var key in new[] { "Ink", "Muted", "Accent", "Paper" })
                PlayerContent.Resources.Remove(key);
        dict["ColumnFace"] = dict["Side"];
        dict["ChromeText"] = dict[silver ? "Ink" : "Muted"];
        dict["FooterFace"] = darkTunes ? Gradient("#383D45","#282C32") : dict["Side"];
        dict["FrameFace"] = dict["Canvas"];
        dict["MenuFace"] = dict[SystemParameters.HighContrast ? "Side" : "GlassTint"];
        dict["ToolbarFace"] = darkTunes ? dict["Side"] : Brushes.Transparent;
        var frameLine = dict["Line"];
        if (clicktunes)
            dict["Line"] = MixPaint(p.Line,p.Paper,.72);
        dict["DeckLine"] = silver ? frameLine : dict["Line"];
        dict["SearchLine"] = silver ? dict["Line"] : frameLine;
        dict["DisplayRim"] = clicktunes ? FindResource("ClicktunesLcdRim") :
            dict[ampTheme ? "Canvas" : "Line"];
        if (silver)
        {
            dict["FrameFace"] = BrushedSilver((Brush)dict["Canvas"],640);
            dict["MenuFace"] = BrushedSilver((Brush)dict["GlassTint"],26);
            dict["FooterFace"] = BrushedSilver((Brush)dict["Deck"],28);
            dict["Deck"] = BrushedSilver((Brush)dict["Deck"],84);
            dict["ToolbarFace"] = BrushedSilver(Gradient(p.Side,p.DeckTop),70);
            dict["ColumnFace"] = FindResource("ClicktunesColumn");
        }
        dict["KeyFace"] = silver ? FindResource("ClicktunesKey") : dict["Paper"];
        dict["KeyHot"] = darkTunes ? Paint("#383F48") : dict["Tint"];
        dict["KeyRim"] = silver ? Paint("#A4A7AB") : dict["Line"];
        dict["ToolFace"] = Brushes.Transparent;
        dict["ToolRim"] = Brushes.Transparent;
        dict["ColumnSurface"] = dict["ColumnFace"];
        dict["KeyRadius"] = new CornerRadius(14);
        dict["KeyPadding"] = clicktunes ? new Thickness(9,4,9,4) : new Thickness(12,6,12,6);
        dict["LetterKeyRadius"] = new CornerRadius(12);
        dict["NavRadius"] = new CornerRadius(12);
        dict["TransportBevel"] = silver ? FindResource("ClicktunesDiscBevel") : Brushes.Transparent;
        dict["FaderFace"] = dict[silver ? "KeyFace" : "Accent"];
        dict["FaderRim"] = silver ? Paint("#55585C") : dict["Paper"];
        dict["FaderSize"] = silver ? 15d : 11d;
        dict["FaderHeight"] = silver ? 5d : 3d;
        dict["FaderFill"] = darkTunes ? Paint("#B8C3D1") : dict["Accent"];
        dict["FaderTrack"] = silver ? dict["Side"] : darkTunes ? Paint("#636C79") : dict["Muted"];
        dict["FooterText"] = dict[clicktunes ? "Ink" : "Muted"];
        dict["NavSelection"] = SystemParameters.HighContrast ? SystemColors.HighlightBrush :
            clicktunes ? Paint(clicktunesAccent.Top) : dict["Tint"];
        dict["NavSelectionText"] = SystemParameters.HighContrast ? SystemColors.HighlightTextBrush :
            clicktunes ? Paint(clicktunesAccent.Text) : dict["Ink"];
        dict["SelectedMarker"] = dict["NavSelectionText"];
        dict["QueueSelection"] = clicktunes ? dict["NavSelection"] : dict["Tint"];
        dict["QueueSelectionTitle"] = clicktunes ? dict["NavSelectionText"] : dict["PlayingAccent"];
        dict["QueueSelectionMeta"] = clicktunes ? dict["NavSelectionText"] : dict["Muted"];
        // Keep the hardware's pressed treatment separate from flat library selections.
        dict["SelectedChip"] = clicktunes ? Gradient(clicktunesAccent.Top,clicktunesAccent.Bottom) : dict["Ink"];
        dict["SelectedChipText"] = clicktunes ? Paint(clicktunesAccent.Text) : dict["Paper"];
        dict["FilterRadius"] = new CornerRadius(16);
        dict["FilterSelection"] = clicktunes ? dict["NavSelection"] : dict["SelectedChip"];
        dict["FilterSelectionText"] = clicktunes ? dict["NavSelectionText"] : dict["SelectedChipText"];
        dict["PlayerChoice"] = clicktunes ? dict["SelectedChip"] : dict["NavSelection"];
        dict["PlayerChoiceText"] = clicktunes ? dict["SelectedChipText"] : dict["NavSelectionText"];
        dict["PlayerChoiceMeta"] = clicktunes || SystemParameters.HighContrast ? dict["PlayerChoiceText"] : dict["Muted"];
        dict["PlayerChoiceMarker"] = clicktunes || SystemParameters.HighContrast ? dict["PlayerChoiceText"] : dict["Accent"];
        Songs.Resources[SystemColors.HighlightBrushKey] = dict["NavSelection"];
        Songs.Resources[SystemColors.InactiveSelectionHighlightBrushKey] = dict["NavSelection"];
        Application.Current.Resources["ScrollThickness"] = SystemParameters.HighContrast ? SystemParameters.VerticalScrollBarWidth : 8d;
        Application.Current.Resources["ScrollThumbTemplate"] = FindResource(silver && !SystemParameters.HighContrast ? "ClicktunesScrollThumb" : "PlainScrollThumb");
        Application.Current.Resources["ScrollRail"] = SystemParameters.HighContrast ? SystemColors.ControlBrush :
            silver ? FindResource("ClicktunesRail") : Brushes.Transparent;
        Application.Current.Resources["ScrollGrip"] = SystemParameters.HighContrast ? SystemColors.ControlTextBrush : dict["Muted"];
        Application.Current.Resources["ScrollHighlight"] = SystemParameters.HighContrast ? SystemColors.HighlightBrush : dict["Accent"];
        Songs.Resources[SystemColors.HighlightTextBrushKey] = dict["NavSelectionText"];
        Songs.Resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = dict["NavSelectionText"];
        Resources.MergedDictionaries.Clear();
        Resources.MergedDictionaries.Add(dict);
        bool amp = ampTheme;
        DownloadPlaylistButton.Content = amp ? FindResource("PlaylistDownloadGlyph") : "Download playlist";
        // Windows uses the standard library layout for LimeWireframe, including saved traditional preferences.
        DetailsButton.Visibility = Visibility.Visible;
        if (theme == "LimeWireframe" && !SystemParameters.HighContrast)
            dict["Deck"]=new LinearGradientBrush(Paint(p.Side).Color,Paint(p.Canvas).Color,90);
        LimeShell.Visibility = Visibility.Collapsed;
        TransportKeys.Visibility = VolumePanel.Visibility = SeekBar.Visibility = Visibility.Visible;
        NowBars.Visibility = NowBars.MeterStyle == VisualizerStyles.Off ? Visibility.Collapsed : Visibility.Visible;
        ApplyFont();
        ArrangeLibraryTools();
        Songs.RowHeight = Math.Ceiling((amp ? 22 : 26) * scale);
        Songs.SetResourceReference(ForegroundProperty, amp ? "Accent" : "Ink");
        if (amp && SeekBar.Parent == SeekRow)
        {
            SeekRow.Children.Remove(SeekBar);
            DeckLayout.Children.Add(SeekBar);
            Grid.SetRow(SeekBar, 1);
        }
        else if (!amp && SeekBar.Parent == DeckLayout)
        {
            DeckLayout.Children.Remove(SeekBar);
            Grid.SetRow(SeekBar,0);
            SeekRow.Children.Add(SeekBar);
        }
        PlayerScreen.BorderThickness = new Thickness(amp || clicktunes ? 2 : 1);
        PlayerScreen.BorderBrush = (Brush)dict["DisplayRim"];
        TrackDisplay.SetResourceReference(TextBlock.ForegroundProperty, clicktunes ? "ClicktunesLcdText" : amp ? "Accent" : "Ink");
        TrackCredits.SetResourceReference(TextBlock.ForegroundProperty, clicktunes ? "ClicktunesLcdText" : "Muted");
        TimeDisplay.SetResourceReference(TextBlock.ForegroundProperty, clicktunes ? "ClicktunesLcdText" : "Accent");
        SpectrumColumn.Width = new GridLength(amp && NowBars.MeterStyle == VisualizerStyles.Off ? 0 : 1, GridUnitType.Star);
        Grid.SetRowSpan(RecordLine, amp ? 1 : 2);
        NowBars.Height = amp ? 26 : 36;
        TrackCredits.SetResourceReference(TextBlock.FontSizeProperty, amp ? "SectionSize" : "MetaSize");
        ApplyCaption();
        vm.Store.Set("installation", "theme", theme);
    }

    // Reapply when Windows changes the backdrop without changing the theme.
    void ApplyPlayerChrome(bool glass)
    {
        bool amp = theme == "Bitstream 98" && !SystemParameters.HighContrast;
        bool glassAmp = amp && glass;
        bool clicktunes = (theme is ThemeCatalog.Clicktunes or ThemeCatalog.ClicktunesDark) && !SystemParameters.HighContrast;
        bool darkTunes = clicktunes && theme == ThemeCatalog.ClicktunesDark;
        bool silver = clicktunes && !darkTunes;
        // Replace the menu/deck divider with padding so the controls stay put.
        var padding = glassAmp ? new Thickness(12,7,12,8) : amp ? new Thickness(8,4,8,6) : new Thickness(12,9,12,9);
        PlayerDeck.BorderThickness = new Thickness(0,SystemParameters.HighContrast ? 1 : 0,0,1);
        if (!SystemParameters.HighContrast) padding.Top += 1;
        PlayerDeck.Padding = padding;
        SeekBar.Margin = glassAmp ? new Thickness(12,0,12,0) : amp ? new Thickness(14,0,18,0) : new Thickness(0);
        TimeDisplay.FontSize = amp ? 32 : 18;
        var clockLine = amp ? RecordLine : MeterLine;
        int clockIndex = amp && !glassAmp ? 1 : 0;
        if (clockLine.Children.IndexOf(TimeDisplay) != clockIndex)
        {
            ((DockPanel)TimeDisplay.Parent).Children.Remove(TimeDisplay);
            clockLine.Children.Insert(clockIndex, TimeDisplay);
        }
        DockPanel.SetDock(TimeDisplay, Dock.Left);
        double coverSize = amp && !glassAmp ? 28 : 40;
        CoverToggle.Margin = new Thickness(0,0,glassAmp ? 9 : 6,0);
        CoverArt.Width = CoverArt.Height = coverSize;
        CoverToggle.Width = coverSize;
        CoverToggle.Height = coverSize;
        CoverArt.Clip = new EllipseGeometry(new Point(coverSize/2, coverSize/2), coverSize/2, coverSize/2);
        if (glassAmp) TrackDisplay.SetResourceReference(TextBlock.FontSizeProperty, "RowSize");
        else if (amp) TrackDisplay.ClearValue(FontSizeProperty);
        else TrackDisplay.SetResourceReference(TextBlock.FontSizeProperty, "PlayingSize");
        TrackDisplay.FontWeight = glassAmp ? FontWeights.Bold : FontWeights.SemiBold;
        TimeDisplay.Margin = new Thickness(0,0,glassAmp ? 8 : amp ? 12 : 0,0);
        foreach (var button in TransportKeys.Children.OfType<Button>())
        {
            bool play = Equals(button.CommandParameter,"Toggle");
            var key = glassAmp ? (play ? "GlassAmpPlayKey" : "GlassAmpKey") :
                amp ? "MetalKey" : play ? "PlayKey" : "TransportKey";
            button.Style = (Style)FindResource(key);
            if (clicktunes) button.SetResourceReference(Control.BackgroundProperty,darkTunes ? "ClicktunesDarkKey" : "ClicktunesDisc");
            else button.ClearValue(Control.BackgroundProperty);
            if (silver) button.SetResourceReference(Control.BorderBrushProperty,"ClicktunesDiscRim");
            else button.ClearValue(Control.BorderBrushProperty);
            var icon = (System.Windows.Shapes.Path)button.Content;
            if (glassAmp) icon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, play ? "Accent" : "Ink");
            else if (amp) icon.Fill = Paint("#212331");
            else if (play && SystemParameters.HighContrast) icon.Fill = SystemColors.HighlightTextBrush;
            else icon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, play && !clicktunes ? "Paper" : "Ink");
        }
        VolumeBar.Style = (Style)FindResource(glassAmp ? "GlassAmpVolume" : amp ? "MetalFader" : "PlayerFader");
        SeekBar.Style = (Style)FindResource(glassAmp ? "GlassAmpSeek" : "SeekFader");
        ArrangeDeckLayout();
    }

    void ApplyFont()
    {
        bool classic = theme == "Bitstream 98" && !SystemParameters.HighContrast;
        FontFamily = fontKey switch {
            "ubuntu" => Ubuntu,
            "barlow" => new FontFamily(new Uri("pack://application:,,,/"), "./Fonts/Library/#Barlow"),
            "atkinson" => new FontFamily(new Uri("pack://application:,,,/"), "./Fonts/Library/#Atkinson Hyperlegible Next"),
            "theme" => new FontFamily(theme == "Phosphor FM" ? "Consolas" : classic || theme is ThemeCatalog.Clicktunes or ThemeCatalog.ClicktunesDark ? "Tahoma" : "Segoe UI"),
            _ => new FontFamily("Segoe UI")
        };
        Menus.FontFamily = FontFamily;
        TrackDisplay.FontFamily = classic && fontKey=="theme" ? new FontFamily("Consolas") : FontFamily;
        TimeDisplay.FontFamily = new FontFamily(new Uri("pack://application:,,,/"),
            classic ? "./Fonts/#Mixamp Meter" : "./Fonts/#IBM Plex Mono");
    }

    void DoubleClick(object s, MouseButtonEventArgs e)
    {
        if(e.OriginalSource is System.Windows.Documents.Inline)return;
        if (
            ItemsControl.ContainerFromElement(Songs, e.OriginalSource as DependencyObject)
            is DataGridRow
        )
            vm.Action.Execute("Play");
    }

    async void RetryBrowse(object sender,RoutedEventArgs e) => await PlaylistAction(vm.RetryBrowse);

    object? songSortSource;
    void UpdateSongSort()
    {
        if (!ReferenceEquals(songSortSource, Songs.ItemsSource))
        {
            songSortSource = Songs.ItemsSource;
            if (Songs.Items.SortDescriptions.Count > 0) Songs.Items.SortDescriptions.Clear();
            foreach (var column in Songs.Columns) column.SortDirection = null;
        }
        if (vm.Section is not ("Songs" or "Playlists")) return;
        foreach (var column in Songs.Columns)
            column.SortDirection = ColumnKey(column) == vm.SortColumn
                ? vm.Descending ? System.ComponentModel.ListSortDirection.Descending : System.ComponentModel.ListSortDirection.Ascending
                : null;
    }

    async void SortGrid(object s, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        try
        {
            UpdateSongSort();
            if (vm.Section is not ("Songs" or "Playlists"))
            {
                var direction=e.Column.SortDirection==System.ComponentModel.ListSortDirection.Ascending
                    ? System.ComponentModel.ListSortDirection.Descending : System.ComponentModel.ListSortDirection.Ascending;
                var field = ColumnKey(e.Column) == "Length" ? "Duration"
                    : string.IsNullOrEmpty(e.Column.SortMemberPath) ? ColumnKey(e.Column) : e.Column.SortMemberPath;
                using(Songs.Items.DeferRefresh())
                {
                    var sorts=Songs.Items.SortDescriptions;
                    sorts.Clear();
                    sorts.Add(new(field,direction));
                    if(field is nameof(Mixamp.Core.Track.AlbumArtistSortKey) or nameof(Mixamp.Core.Track.TrackArtistSortKey))
                        foreach(var tie in new[]{"Album","Disc","Number","Title","Id"})
                            sorts.Add(new(tie,System.ComponentModel.ListSortDirection.Ascending));
                }
                foreach(var column in Songs.Columns)column.SortDirection=column==e.Column?direction:null;
                return;
            }
            await vm.Sort(ColumnKey(e.Column));
            UpdateSongSort();
        }
        catch (Exception ex)
        {
            vm.Status = Session.Message(ex);
        }
    }

    void PlaybackKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || Keyboard.Modifiers != ModifierKeys.None ||
            e.OriginalSource is TextBoxBase or PasswordBox || e.Handled) return;
        e.Handled = true;
        if (!e.IsRepeat) vm.Action.Execute("Toggle");
    }

    void Keys(object s, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if(key==Key.Escape && draggingColumn is {} header)
        {
            e.Handled=true;
            header.ReleaseMouseCapture();
            return;
        }
        if (Menus.IsKeyboardFocusWithin || CastControls.IsKeyboardFocusWithin) return;
        if (key == Key.Space) { PlaybackKey(s,e); return; }
        if (key == Key.Enter && (InspectorView.IsKeyboardFocusWithin || Rail.IsKeyboardFocusWithin ||
            ArtistPane.IsKeyboardFocusWithin || ArtistTracksToggle.IsKeyboardFocused ||
            Keyboard.FocusedElement is System.Windows.Documents.Hyperlink ||
            AlbumToggle.IsKeyboardFocused || CoverToggle.IsKeyboardFocused || AlbumPanel.IsKeyboardFocusWithin)) return;
        if (Keyboard.Modifiers == ModifierKeys.Alt && key is Key.Left or Key.Right)
        {
            e.Handled = true;
            if (!e.IsRepeat) { if (key == Key.Left) BrowseBackward(s, e); else BrowseForwardClick(s, e); }
            return;
        }
        if ((key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None ||
            key == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt) &&
            (vm.IsStationQueue || vm.Section == "Radio" && radioOption != null))
        {
            e.Handled = true;
            if (vm.IsStationQueue) vm.Action.Execute("Radio"); else BackToRadio(s, e);
            return;
        }
        if (key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control && Menus.IsEnabled)
        {
            e.Handled = true;
            if (!e.IsRepeat) ShowSettings();
            return;
        }
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            var search = vm.Section == "Radio" ? RadioSearch : Search;
            search.Focus();
            search.SelectAll();
            e.Handled = true;
            return;
        }
        if (e.OriginalSource is TextBoxBase)
            return;
        string? cmd = key switch
        {
            Key.D1 when Keyboard.Modifiers == ModifierKeys.Control => "Songs",
            Key.D2 when Keyboard.Modifiers == ModifierKeys.Control => "Radio",
            Key.D3 when Keyboard.Modifiers == ModifierKeys.Control => "Up Next",
            Key.Left when Keyboard.Modifiers == ModifierKeys.Control => "Previous",
            Key.Right when Keyboard.Modifiers == ModifierKeys.Control => "Next",
            Key.MediaPreviousTrack => "Previous",
            Key.MediaNextTrack => "Next",
            Key.MediaPlayPause => "Toggle",
            Key.Z when Keyboard.Modifiers == ModifierKeys.Control => "Undo",
            Key.Y when Keyboard.Modifiers == ModifierKeys.Control => "Redo",
            Key.Z when Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) => "Redo",
            Key.I when Keyboard.Modifiers == ModifierKeys.Control => "Song Info",
            Key.Delete when Songs.IsKeyboardFocusWithin && vm.Section == "Playlists" => "Remove from playlist",
            Key.Delete when Songs.IsKeyboardFocusWithin && vm.Section == "Local playlists" => "Remove from local playlist",
            Key.Delete when Songs.IsKeyboardFocusWithin && vm.Section == "Navidrome playlists" => null,
            Key.Delete when Songs.IsKeyboardFocusWithin => "Delete tracks from server",
            Key.Enter when Songs.IsKeyboardFocusWithin => "Play",
            _ => null,
        };
        if (cmd != null)
        {
            e.Handled = true;
            if (!e.IsRepeat) vm.Action.Execute(cmd);
        }
    }

    void ClipPane(object sender, SizeChangedEventArgs e) => UpdatePaneClip((Border)sender);

    void RoundDisplay(object sender, SizeChangedEventArgs e)
    {
        PlayerScreen.CornerRadius = new CornerRadius(PlayerScreen.Expanded ? 22 : e.NewSize.Height / 2);
    }

    static void UpdatePaneClip(Border pane)
    {
        double radius=pane.CornerRadius.TopLeft;
        pane.Clip=new RectangleGeometry(new Rect(pane.RenderSize),radius,radius);
    }

    void DismissEdit(object sender, RoutedEventArgs e) => vm.DismissEdit();

    void SeekRelease(object s, MouseButtonEventArgs e) => vm.Seek((long)((Slider)s).Value);

    void SeekKeys(object s, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown)
            vm.Seek((long)((Slider)s).Value);
    }
}
