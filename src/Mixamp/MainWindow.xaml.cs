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
        values is [string id,string current,true] && id.Length>0 && id==current ? Visibility.Visible : Visibility.Collapsed;
    public object[] ConvertBack(object value, Type[] types, object parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}

public partial class MainWindow : Window
{
    readonly Session vm;
    readonly MenuItem themeMenu = new() { Header = "Themes", FontWeight = FontWeights.Bold };
    SelectionAccent clicktunesAccent = ThemeCatalog.ClicktunesAccents[0];
    readonly MenuItem fontMenu = new() { Header = "Font" };
    string fontKey = "ubuntu";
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
        vm = new(new Store(dir,useCatalog:false), new Playback());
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
        Menu("_Library", "Plex connection…", "Downloads", "Download playlist", "Download selected tracks", "Remove downloaded playlist…", "Cancel", "Sync", "Import music…", "Local clip");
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
        var viewMenu = Menu("_View");
        var settingsMenu = Menu("_Settings");
        var eqMenu = new MenuItem { Header = "Equalizer" };
        foreach (var mode in ToneProfile.Modes)
        {
            var option = new MenuItem { Header = mode, IsCheckable = true, IsChecked = vm.EqMode == mode };
            eqMenu.Items.Add(option);
            option.Click += (_, _) =>
            {
                vm.EqMode = mode;
                foreach (MenuItem entry in eqMenu.Items) entry.IsChecked = entry == option;
            };
        }
        var custom = new MenuItem { Header = "Custom…", IsChecked = vm.EqMode.StartsWith("Custom|") };
        eqMenu.Items.Add(custom);
        custom.Click += (_, _) =>
        {
            var original = vm.EqMode;
            var preset = ToneProfile.Choose(original.StartsWith("Custom|") ? original :
                vm.Store.Get("installation", "customEq") ?? "Flat", "");
            var panel = new StackPanel { Margin = new Thickness(16) };
            double[] values = [preset.Low,preset.Mid,preset.High];
            string[] names = ["Bass · 120 Hz","Midrange · 1 kHz","Treble · 6.5 kHz"];
            string Mode() => ToneProfile.Custom(values[0],values[1],values[2]);
            for (int i=0;i<values.Length;i++)
            {
                int band=i;
                var label=new TextBlock();
                void Label() => label.Text = $"{names[band]}    {values[band]:+0.0;-0.0;0} dB";
                Label();panel.Children.Add(label);
                var slider = new Slider { Minimum=-6,Maximum=6,TickFrequency=.5,IsSnapToTickEnabled=true,
                    Value=values[i],Margin=new Thickness(0,4,0,10) };
                slider.ValueChanged += (_,_)=>{values[band]=slider.Value;Label();vm.PreviewEq(Mode());};
                panel.Children.Add(slider);
            }
            var save=new Button { Content="Apply", IsDefault=true };
            panel.Children.Add(save);
            var window=Dialogs.Window("Custom equalizer",panel);
            save.Click+=(_,_)=>window.DialogResult=true;
            vm.PreviewEq(Mode());
            if(window.ShowDialog()==true){vm.EqMode=Mode();vm.Store.Set("installation","customEq",Mode());}
            else vm.PreviewEq(original);
            foreach(MenuItem entry in eqMenu.Items)
                entry.IsChecked=entry==custom ? vm.EqMode.StartsWith("Custom|") : Equals(entry.Header,vm.EqMode);
        };
        settingsMenu.Items.Add(themeMenu);
        clicktunesAccent = ThemeCatalog.ResolveClicktunesAccent(vm.Store.Get("installation","clicktunesAccent"));
        settingsMenu.Items.Add(fontMenu);
        fontKey = vm.Store.Get("installation","font") ?? "ubuntu";
        foreach (var (key, label) in new[]{("ubuntu","Ubuntu"),("barlow","Barlow"),("atkinson","Atkinson Hyperlegible Next"),("theme","Theme font")})
        {
            var item = new MenuItem { Header=label, Tag=key, IsCheckable=true, IsChecked=key==fontKey };
            fontMenu.Items.Add(item);
            item.Click += (_,_) => {
                fontKey=key;
                vm.Store.Set("installation","font",key);
                foreach (MenuItem option in fontMenu.Items) option.IsChecked=option==item;
                ApplyFont();
            };
        }
        var sizeMenu = new MenuItem { Header = "Text size" };
        settingsMenu.Items.Add(sizeMenu);
        var sizes = new[] { 85, 100, 115, 130 };
        if (!int.TryParse(vm.Store.Get("installation","textSize"),out int percent) || !sizes.Contains(percent))
            percent = 100;
        void SetTextSize(int size) => Shell.LayoutTransform = new ScaleTransform(size/100.0,size/100.0);
        SetTextSize(percent);
        foreach (int size in sizes)
        {
            var item = new MenuItem { Header = $"{size}%", IsCheckable = true, IsChecked = size == percent };
            sizeMenu.Items.Add(item);
            item.Click += (_,_) => {
                SetTextSize(size);
                vm.Store.Set("installation","textSize",size.ToString());
                foreach (MenuItem option in sizeMenu.Items) option.IsChecked = option == item;
            };
        }
        var bold = new MenuItem { Header="Bold text", IsCheckable=true, IsChecked=vm.Store.Get("installation","boldText")=="on" };
        settingsMenu.Items.Add(bold);
        FontWeight=bold.IsChecked ? FontWeights.Bold : FontWeights.Normal;
        bold.Click += (_,_) => {
            FontWeight=bold.IsChecked ? FontWeights.Bold : FontWeights.Normal;
            vm.Store.Set("installation","boldText",bold.IsChecked?"on":"off");
        };
        ConfigureGlass(settingsMenu);
        foreach (var entry in ThemeCatalog.All)
        {
            var option = new MenuItem { Header = entry.Name, FontWeight = FontWeights.Normal,
                IsCheckable = entry.Name is not (ThemeCatalog.Clicktunes or ThemeCatalog.ClicktunesDark),
                ToolTip = entry.Description, Padding = new Thickness(9,3,8,3) };
            themeMenu.Items.Add(option);
            if (entry.Name is not (ThemeCatalog.Clicktunes or ThemeCatalog.ClicktunesDark))
            {
                option.Click += (_, _) => Apply(entry.Name);
                continue;
            }
            foreach (var accent in ThemeCatalog.ClicktunesAccents)
            {
                var color = new MenuItem { Header = accent.Name, IsCheckable = true };
                option.Items.Add(color);
                color.Click += (_, _) => {
                    clicktunesAccent = accent;
                    vm.Store.Set("installation","clicktunesAccent",accent.Name);
                    Apply(entry.Name);
                };
            }
        }
        InitializeLetterIndex();
        ConfigureColumns();
        vm.RestoreSort(Songs.Columns.Select(ColumnKey));
        var visualizer = new MenuItem { Header = "Visualizer", IsCheckable = true,
            IsChecked = vm.Store.Get("installation", "visualizer") == "on" };
        settingsMenu.Items.Add(visualizer);
        void DisplayVisualizer() => VisualizerPanel.Visibility =
            visualizer.IsChecked ? Visibility.Visible : Visibility.Collapsed;
        DisplayVisualizer();
        visualizer.Click += (_, _) =>
        {
            DisplayVisualizer();
            vm.Store.Set("installation", "visualizer", visualizer.IsChecked ? "on" : "off");
        };
        var meterMenu = new MenuItem { Header = "Now Playing visualizer" };
        settingsMenu.Items.Add(meterMenu);
        void DisplayMeter(string style)
        {
            NowBars.MeterStyle = LimeBars.MeterStyle = style;
            LimeBars.Visibility = style == VisualizerStyles.Off ? Visibility.Collapsed : Visibility.Visible;
            DisplayLimeView();
            RefreshLimeControls();
            NowBars.Visibility = style == VisualizerStyles.Off || LimeShell.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            SpectrumColumn.Width = new GridLength(style == VisualizerStyles.Off && theme == "Bitstream 98" && !SystemParameters.HighContrast ? 0 : 1, GridUnitType.Star);
            foreach (MenuItem item in meterMenu.Items) item.IsChecked = Equals(item.Header, style);
            NowBars.InvalidateVisual();
        }
        LimeMeterMode.Click += (_,_) => {
            int next=(VisualizerStyles.All.ToList().IndexOf(NowBars.MeterStyle)+1)%VisualizerStyles.All.Count;
            ((MenuItem)meterMenu.Items[next]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        };
        foreach (var style in VisualizerStyles.All)
        {
            var option = new MenuItem { Header = style, IsCheckable = true };
            meterMenu.Items.Add(option);
            option.Click += (_, _) => {
                DisplayMeter(style);
                vm.Store.Set("installation", "nowPlayingVisualizer", style);
            };
        }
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
        foreach (var n in new[] { "Songs", "Radio", "Downloads" })
        {
            var b = new Button
            {
                Content = n=="Songs"?"Library":n,
                Style = (Style)FindResource("Navigation"),
                FontWeight = n == vm.Section ? FontWeights.SemiBold : FontWeights.Normal,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Command = vm.Action,
                CommandParameter = n,
            };
            Sources.Children.Add(b);
        }
        foreach(var group in new[]{PlexSource,LocalSource,NavSource}){
            group.IsExpanded=vm.Store.Get("installation",group.Name)!="closed";
            void Save(object sender,RoutedEventArgs e){
                if(e.OriginalSource==group)vm.Store.Set("installation",group.Name,group.IsExpanded?"open":"closed");
            }
            group.Expanded+=Save;group.Collapsed+=Save;
        }
        void UpdateSourceGroups(){
            PlexSource.Visibility=vm.Api!=null || vm.Store.Get("installation","lastScope")!=null?Visibility.Visible:Visibility.Collapsed;
            PlexSource.Header=vm.Api==null?"Plex · Offline":"Plex";
            LocalSource.Visibility=vm.Store.HasLocalMusic || vm.SavedLocalPlaylists.Length>0?Visibility.Visible:Visibility.Collapsed;
        }
        UpdateSourceGroups();
        vm.PropertyChanged+=(_,e)=>{
            if(e.PropertyName is nameof(vm.Section) or nameof(vm.SavedLocalPlaylists))UpdateSourceGroups();
        };
        NavListsFolder.Expanded+=async (_,_)=>await PlaylistAction(vm.LoadNavPlaylists);
        if (int.TryParse(vm.Store.Get("installation", "sidebarWidth"), out int savedWidth))
            RailWidth.Width = new GridLength(Math.Clamp(savedWidth, 120, 460));
        void SaveSidebarWidth() => vm.Store.Set("installation", "sidebarWidth", ((int)RailWidth.ActualWidth).ToString());
        RailSplitter.DragCompleted += (_, _) => SaveSidebarWidth();
        RailSplitter.KeyUp += (_, _) => SaveSidebarWidth();
        if (int.TryParse(vm.Store.Get("installation", "detailsWidth"), out int savedDetails))
            detailsPaneWidth = Math.Clamp(savedDetails, 180, 460);
        Inspector.IsVisibleChanged += (_, _) => {
            DetailsWidth.MinWidth = Inspector.IsVisible ? 180 : 0;
            DetailsWidth.MaxWidth = Inspector.IsVisible ? 460 : double.PositiveInfinity;
            DetailsWidth.Width = Inspector.IsVisible ? new GridLength(detailsPaneWidth) : GridLength.Auto;
        };
        void SaveDetailsWidth() {
            detailsPaneWidth = Math.Clamp(DetailsWidth.ActualWidth, 180, 460);
            vm.Store.Set("installation", "detailsWidth", ((int)detailsPaneWidth).ToString());
        }
        DetailsSplitter.DragCompleted += (_, _) => SaveDetailsWidth();
        DetailsSplitter.KeyUp += (_, _) => SaveDetailsWidth();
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
                foreach (Button link in Sources.Children)
                    link.FontWeight = Equals(link.CommandParameter, vm.Section) ? FontWeights.SemiBold : FontWeights.Normal;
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
        Closed += (_,_) => { var head=headPlayer;headPlayer=null;head?.Close(); };
        Apply(vm.Store.Get("installation", "theme"));
        try
        {
            FontSize = 12 * new Windows.UI.ViewManagement.UISettings().TextScaleFactor;
        }
        catch (Exception)
        {
            FontSize = SystemFonts.MessageFontSize;
        }
        Closed += (s, e) => vm.Dispose();
        Closing += (_,_)=>vm.SaveLibrarySearch();
        settingsMenu.Items.Add(new Separator());
        settingsMenu.Items.Add(eqMenu);
        var generatedLength=new MenuItem { Header="Generated playlist and radio _length" };
        settingsMenu.Items.Add(generatedLength);
        foreach(int count in new[] { 25, 50, 75, 100 })
        {
            var choice=new MenuItem { Header=$"{count} tracks", Tag=count, IsCheckable=true,
                IsChecked=vm.Store.GeneratedTrackCount==count };
            choice.Click+=(_,_)=>{
                vm.Store.GeneratedTrackCount=count;
                foreach(MenuItem item in generatedLength.Items)
                    item.IsChecked=(int)item.Tag==count;
            };
            generatedLength.Items.Add(choice);
        }
        settingsMenu.Items.Add(new Separator());
        settingsMenu.Items.Add(Item("File access settings…"));
        settingsMenu.Items.Add(Item("Choose import folder…"));
        settingsMenu.Items.Add(new Separator());
        var checkUpdates=new MenuItem { Header="Check for Updates…" };
        var updatePreferences=new MenuItem { Header="Update preferences…" };
        settingsMenu.Items.Add(checkUpdates);
        settingsMenu.Items.Add(updatePreferences);
        bool StartupUpdates()=>vm.Store.Get("installation","startupUpdates")=="on";
        updatePreferences.Click+=(_,_)=>{
            var panel=new StackPanel { Margin=new Thickness(16) };
            var startup=new RadioButton { Content="Check on startup",IsChecked=StartupUpdates(),Margin=new Thickness(0,0,0,8) };
            var manual=new RadioButton { Content="Check manually only",IsChecked=startup.IsChecked!=true };
            panel.Children.Add(startup);panel.Children.Add(manual);
            startup.Checked+=(_,_)=>vm.Store.Set("installation","startupUpdates","on");
            manual.Checked+=(_,_)=>vm.Store.Set("installation","startupUpdates","off");
            var dialog=Dialogs.Window("Update preferences",panel,320);
            var done=new Button { Content="Done",IsDefault=true,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,12,0,0) };
            done.Click+=(_,_)=>dialog.Close();panel.Children.Add(done);
            dialog.ShowDialog();
        };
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
        headers.Setters.Add(new Setter(ToolTipProperty,"Click to sort; drag to resize; Shift-drag to reorder."));
        headers.Setters.Add(new EventSetter(PreviewMouseLeftButtonDownEvent,new MouseButtonEventHandler(BeginColumnPress)));
        Songs.ColumnHeaderStyle = headers;
        Songs.PreviewMouseMove+=ResizePressedColumn;
        Songs.PreviewMouseLeftButtonUp+=(_,e)=>{
            columnPress=null;
            if(resizingHeader){resizingHeader=false;Songs.ReleaseMouseCapture();e.Handled=true;}
        };
        Songs.LostMouseCapture+=(_,e)=>{if(e.OriginalSource==Songs){resizingHeader=false;columnPress=null;}};
        Closing+=(_,_)=>{
            foreach(var column in Songs.Columns)
                vm.Store.Set("installation","songColumnWidth/"+ColumnKey(column),lengthConverter.ConvertToInvariantString(column.Width)!);
            vm.Store.Set("installation","songColumnOrder",string.Join("|",Songs.Columns.OrderBy(c=>c.DisplayIndex).Select(ColumnKey)));
        };
    }

    (DataGridColumn Column,double X,double Width)? columnPress;
    bool resizingHeader;

    void BeginColumnPress(object sender,MouseButtonEventArgs e)
    {
        columnPress=null;
        var header=(DataGridColumnHeader)sender;
        if(Keyboard.Modifiers!=ModifierKeys.None || header.Column is not { CanUserResize:true } column)return;
        // The native edge thumbs keep their resize and double-click-to-fit behavior.
        for(var part=e.OriginalSource as DependencyObject;part!=null && part!=header;)
        {
            if(part is Thumb)return;
            part=part is FrameworkContentElement text?text.Parent:VisualTreeHelper.GetParent(part);
        }
        columnPress=(column,e.GetPosition(Songs).X,column.ActualWidth);
    }

    void ResizePressedColumn(object sender,MouseEventArgs e)
    {
        if(columnPress is not {} press || e.LeftButton!=MouseButtonState.Pressed)return;
        double dx=e.GetPosition(Songs).X-press.X;
        if(!resizingHeader)
        {
            if(Math.Abs(dx)<SystemParameters.MinimumHorizontalDragDistance)return;
            if(!Songs.CaptureMouse())return;
            resizingHeader=true;
            foreach(var column in Songs.Columns.Where(c=>c.DisplayIndex<press.Column.DisplayIndex && c.Visibility==Visibility.Visible))
                column.Width=new DataGridLength(column.ActualWidth);
        }
        press.Column.Width=new DataGridLength(Math.Clamp(press.Width+dx,press.Column.MinWidth,press.Column.MaxWidth));
        e.Handled=true;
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

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    void ApplyCaption()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0) return;
        static int ColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);
        var side = ((SolidColorBrush)FindResource("Side")).Color;
        var ink = ((SolidColorBrush)FindResource("Ink")).Color;
        int dark = !SystemParameters.HighContrast && side.R + side.G + side.B < 384 ? 1 : 0;
        ApplyGlass(handle);
        var chrome = theme == ThemeCatalog.Clicktunes ? Paint(ThemeCatalog.Resolve(theme).Palette.DeckTop).Color : side;
        int caption = SystemParameters.HighContrast ? -1 : ColorRef(chrome);
        int title = SystemParameters.HighContrast ? -1 : ColorRef(ink);
        DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));    // DWMWA_USE_IMMERSIVE_DARK_MODE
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
        if(e.OriginalSource is Image && headPlayer!=null)headPlayer.DragMove();
        else if(e.OriginalSource is Canvas && headPlayer!=null)headPlayer.DragMove();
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
        Rail.Padding=new Thickness(10,15,10,15);
        Rail.SetResourceReference(Border.BackgroundProperty,"Side");
        LibraryToolsScroll.HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled;
        LibraryTools.Margin=new Thickness(14,13,14,13);
        Body.ColumnDefinitions.Remove(foldedRail);
        Body.ColumnDefinitions.Insert(0,RailWidth);
        Body.Children.Insert(0,Rail);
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
        if (ItemsControl.ContainerFromElement(LimeQueue,e.OriginalSource as DependencyObject) is not ListBoxItem row) return;
        try { await vm.PlayExpanded(LimeQueue.ItemContainerGenerator.IndexFromContainer(row),row.DataContext); }
        catch(Exception ex){vm.Status=Session.Message(ex);}
    }

    async void LimeStop(object sender, RoutedEventArgs e)
    {
        try { await vm.Run("Stop"); } catch(Exception ex){vm.Status=Session.Message(ex);}
    }

    static DrawingBrush BrushedSilver(Brush face)
    {
        // Paint the four-unit grain over the metal gradient at the scale of the player deck.
        var grain = new DrawingGroup();
        grain.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromArgb(12,255,255,255)), null,
            new RectangleGeometry(new Rect(0,0,1,1))));
        grain.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromArgb(8,0,0,0)), null,
            new RectangleGeometry(new Rect(0,3,1,1))));
        var tile = new DrawingBrush(grain) { TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0,0,1,4) };
        var surface = new RectangleGeometry(new Rect(0,0,1,64));
        var layers = new DrawingGroup();
        layers.Children.Add(new GeometryDrawing(face, null, surface));
        layers.Children.Add(new GeometryDrawing(tile, null, surface));
        var result = new DrawingBrush(layers);
        result.Freeze();
        return result;
    }

    void Apply(string? name)
    {
        var selected = ThemeCatalog.Resolve(name);
        theme = selected.Name;
        foreach (MenuItem item in themeMenu.Items)
        {
            item.IsChecked = Equals(item.Header, theme);
            foreach (MenuItem color in item.Items)
                color.IsChecked = Equals(color.Header, clicktunesAccent.Name) &&
                    (item.Header is string colorTheme && Equals(colorTheme, theme));
        }
        var p = selected.Palette;
        var dict = new ResourceDictionary
        {
            ["Canvas"] = Paint(p.Canvas), ["Side"] = Paint(p.Side), ["Paper"] = Paint(p.Paper),
            ["Stripe"] = Paint(p.Stripe), ["Ink"] = Paint(p.Ink), ["Muted"] = Paint(p.Muted),
            ["Accent"] = Paint(p.Accent), ["Tint"] = Paint(p.Tint), ["Line"] = Paint(p.Line),
            ["Deck"] = new LinearGradientBrush(Paint(p.DeckTop).Color, Paint(p.DeckBottom).Color, 90)
        };
        if (SystemParameters.HighContrast)
        {
            foreach (var k in new[] { "Deck", "Canvas", "Side", "Paper", "Stripe", "Tint" })
                dict[k] = SystemColors.WindowBrush;
            foreach (var k in new[] { "Ink", "Muted", "Line" })
                dict[k] = SystemColors.WindowTextBrush;
            dict["Accent"] = SystemColors.HighlightBrush;
        }
        bool clicktunes = (theme is ThemeCatalog.Clicktunes or ThemeCatalog.ClicktunesDark) && !SystemParameters.HighContrast;
        bool darkTunes = clicktunes && theme == ThemeCatalog.ClicktunesDark;
        dict["PlayingAccent"]=clicktunes
            ? Paint(clicktunesAccent.Name=="Graphite" ? (darkTunes?"#89BAF2":"#23538A") : darkTunes?clicktunesAccent.Top:clicktunesAccent.Bottom)
            : dict["Accent"];
        LinearGradientBrush Gradient(string top,string bottom) => new(Paint(top).Color,Paint(bottom).Color,90);
        dict["PlayerDisplay"] = clicktunes ? FindResource(darkTunes ? "ClicktunesDarkLcd" : "ClicktunesLcd") :
            dict[theme is "Bitstream 98" or "LimeWireframe" ? "Paper" : "Side"];
        if (clicktunes) dict["ClicktunesLcdText"] = Paint(darkTunes ? "#E1E8CA" : "#313329");
        dict["ColumnFace"] = clicktunes ? Gradient(darkTunes ? "#343A42" : "#E1E1E1",darkTunes ? "#292E35" : "#B4B4B4") : dict["Side"];
        dict["FooterFace"] = clicktunes ? Gradient(darkTunes ? "#383D45" : "#C8C8C8",darkTunes ? "#282C32" : "#AAAAAA") : dict["Side"];
        if (clicktunes && !darkTunes)
        {
            dict["Deck"] = BrushedSilver((Brush)dict["Deck"]);
            dict["FooterFace"] = BrushedSilver((Brush)dict["FooterFace"]);
        }
        dict["FooterText"] = dict[clicktunes ? "Ink" : "Muted"];
        dict["NavSelection"] = clicktunes ? Gradient(clicktunesAccent.Top,clicktunesAccent.Bottom) : dict["Tint"];
        dict["NavSelectionText"] = clicktunes ? Paint(clicktunesAccent.Text) : dict["Ink"];
        dict["SelectedChip"] = clicktunes ? dict["NavSelection"] : dict["Ink"];
        dict["SelectedChipText"] = clicktunes ? dict["NavSelectionText"] : dict["Paper"];
        dict["PlayerChoice"] = clicktunes ? dict["NavSelection"] : dict["Tint"];
        dict["PlayerChoiceText"] = clicktunes ? dict["NavSelectionText"] : dict["Ink"];
        dict["PlayerChoiceMeta"] = clicktunes ? dict["NavSelectionText"] : dict["Muted"];
        dict["PlayerChoiceMarker"] = clicktunes ? dict["NavSelectionText"] : dict["Accent"];
        Songs.Resources[SystemColors.HighlightBrushKey] = dict["NavSelection"];
        Songs.Resources[SystemColors.InactiveSelectionHighlightBrushKey] = dict["NavSelection"];
        Application.Current.Resources["ScrollRail"] = dict["Side"];
        Application.Current.Resources["ScrollGrip"] = dict["Muted"];
        Application.Current.Resources["ScrollHighlight"] = dict["Accent"];
        Songs.Resources[SystemColors.HighlightTextBrushKey] = dict["NavSelectionText"];
        Songs.Resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = dict["NavSelectionText"];
        Resources.MergedDictionaries.Clear();
        Resources.MergedDictionaries.Add(dict);
        bool amp = theme == "Bitstream 98" && !SystemParameters.HighContrast;
        // Windows uses the standard library layout for LimeWireframe, including saved traditional preferences.
        DetailsButton.Visibility = Visibility.Visible;
        if (theme == "LimeWireframe" && !SystemParameters.HighContrast)
            dict["Deck"]=new LinearGradientBrush(Paint(p.Side).Color,Paint(p.Canvas).Color,90);
        LimeShell.Visibility = Visibility.Collapsed;
        TransportKeys.Visibility = VolumePanel.Visibility = SeekBar.Visibility = Visibility.Visible;
        NowBars.Visibility = NowBars.MeterStyle == VisualizerStyles.Off ? Visibility.Collapsed : Visibility.Visible;
        ClassicTitle.Visibility = amp ? Visibility.Visible : Visibility.Collapsed;
        SidebarBrand.Visibility = amp ? Visibility.Collapsed : Visibility.Visible;
        ApplyFont();
        Songs.RowHeight = amp ? 22 : 24;
        Songs.SetResourceReference(ForegroundProperty, amp ? "Accent" : "Ink");
        Grid.SetColumn(PlayerScreen, amp ? 0 : 1);
        Grid.SetColumnSpan(PlayerScreen, amp ? 3 : 1);
        Grid.SetRow(TransportKeys, amp ? 1 : 0);
        Grid.SetRow(VolumePanel, amp ? 1 : 0);
        PlayerScreen.Margin = amp ? new Thickness(0,0,0,4) : new Thickness(18,0,18,0);
        if (amp && SeekBar.Parent == SeekRow)
        {
            SeekRow.Children.Remove(SeekBar);
            DeckLayout.Children.Add(SeekBar);
            Grid.SetRow(SeekBar, 1);
            SeekBar.Margin = new Thickness(14,0,18,0);
        }
        else if (!amp && SeekBar.Parent == DeckLayout)
        {
            DeckLayout.Children.Remove(SeekBar);
            Grid.SetRow(SeekBar,0);
            SeekRow.Children.Add(SeekBar);
            SeekBar.Margin = new Thickness(0);
        }
        bool silverScreen = clicktunes && !darkTunes;
        PlayerScreen.CornerRadius = new CornerRadius(amp ? 0 : silverScreen ? 18 : darkTunes ? 6 : 12);
        PlayerScreen.BorderThickness = new Thickness(amp || silverScreen ? 2 : 1);
        PlayerScreen.SetResourceReference(Border.BorderBrushProperty, silverScreen ? "ClicktunesLcdRim" : amp ? "Canvas" : "Line");
        PlayerDeck.Padding = amp ? new Thickness(8,4,8,6) : new Thickness(12,9,12,9);
        TrackDisplay.SetResourceReference(TextBlock.ForegroundProperty, clicktunes ? "ClicktunesLcdText" : amp ? "Accent" : "Ink");
        TimeDisplay.SetResourceReference(TextBlock.ForegroundProperty, clicktunes ? "ClicktunesLcdText" : "Accent");
        TimeDisplay.FontSize = amp ? 32 : 18;
        var clockLine = amp ? RecordLine : MeterLine;
        if (TimeDisplay.Parent != clockLine)
        {
            ((DockPanel)TimeDisplay.Parent).Children.Remove(TimeDisplay);
            clockLine.Children.Insert(amp ? 1 : 0, TimeDisplay);
        }
        DockPanel.SetDock(TimeDisplay, Dock.Left);
        SpectrumColumn.Width = new GridLength(amp && NowBars.MeterStyle == VisualizerStyles.Off ? 0 : 1, GridUnitType.Star);
        Grid.SetRowSpan(RecordLine, amp ? 1 : 2);
        NowBars.Height = amp ? 26 : 36;
        double coverSize = amp ? 28 : 40;
        CoverArt.Width = CoverArt.Height = coverSize;
        CoverToggle.Width = coverSize;
        CoverToggle.Height = coverSize;
        CoverArt.Clip = new EllipseGeometry(new Point(coverSize/2, coverSize/2), coverSize/2, coverSize/2);
        if (amp) TrackDisplay.ClearValue(FontSizeProperty);
        else TrackDisplay.FontSize = FontSize * 1.3;
        TrackCredits.FontSize = amp ? 11 : 14;
        TimeDisplay.Margin = amp ? new Thickness(0,0,12,0) : new Thickness(0);
        foreach (Button button in TransportKeys.Children)
        {
            bool play = Equals(button.CommandParameter,"Toggle");
            button.Style = (Style)FindResource(amp ? "MetalKey" : play ? "PlayKey" : "TransportKey");
            if (clicktunes) button.SetResourceReference(Control.BackgroundProperty,darkTunes ? "ClicktunesDarkKey" : "ClicktunesKey");
            else button.ClearValue(Control.BackgroundProperty);
            var icon = (System.Windows.Shapes.Path)button.Content;
            if (amp) icon.Fill = Paint("#212331");
            else if (play && SystemParameters.HighContrast) icon.Fill = SystemColors.HighlightTextBrush;
            else icon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, play && !clicktunes ? "Paper" : "Ink");
        }
        VolumeBar.Style = (Style)FindResource(amp ? "MetalFader" : "PlayerFader");
        ApplyCaption();
        vm.Store.Set("installation", "theme", theme);
    }

    void ApplyFont()
    {
        bool classic = theme == "Bitstream 98" && !SystemParameters.HighContrast;
        FontFamily = fontKey switch {
            "barlow" => new FontFamily(new Uri("pack://application:,,,/"), "./Fonts/Library/#Barlow"),
            "atkinson" => new FontFamily(new Uri("pack://application:,,,/"), "./Fonts/Library/#Atkinson Hyperlegible Next"),
            "theme" => new FontFamily(theme == "Phosphor FM" ? "Consolas" : classic || theme is ThemeCatalog.Clicktunes or ThemeCatalog.ClicktunesDark ? "Tahoma" : "Segoe UI"),
            _ => Ubuntu
        };
        Menus.FontFamily = FontFamily;
        TrackDisplay.FontFamily = classic && fontKey=="theme" ? new FontFamily("Consolas") : FontFamily;
        TimeDisplay.FontFamily = classic ? new FontFamily(new Uri("pack://application:,,,/"), "./Fonts/#Mixamp Meter") : FontFamily;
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

    void Keys(object s, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if((ArtistPane.IsKeyboardFocusWithin || ArtistTracksToggle.IsKeyboardFocused) && key is Key.Space or Key.Enter)return;
        if (Keyboard.FocusedElement is System.Windows.Documents.Hyperlink && key is Key.Enter or Key.Space)return;
        if (Menus.IsKeyboardFocusWithin || CastControls.IsKeyboardFocusWithin || ((AlbumToggle.IsKeyboardFocused || CoverToggle.IsKeyboardFocused || AlbumPanel.IsKeyboardFocusWithin) && key is Key.Space or Key.Enter)) return;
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
            Key.Space when Keyboard.Modifiers == ModifierKeys.None => "Toggle",
            _ => null,
        };
        if (cmd != null)
        {
            e.Handled = true;
            if (!e.IsRepeat) vm.Action.Execute(cmd);
        }
    }

    void ClipPane(object sender, SizeChangedEventArgs e)
    {
        var pane=(Border)sender;
        double radius=pane.CornerRadius.TopLeft;
        pane.Clip=new RectangleGeometry(new Rect(e.NewSize),radius,radius);
    }

    void DismissEdit(object sender, RoutedEventArgs e) => vm.DismissEdit();

    void SeekRelease(object s, MouseButtonEventArgs e) => vm.Seek((long)((Slider)s).Value);

    void SeekKeys(object s, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown)
            vm.Seek((long)((Slider)s).Value);
    }
}
