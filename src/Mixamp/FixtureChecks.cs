using System.Windows.Media;

namespace Mixamp;

public partial class MainWindow
{
    async Task Bench(string phase, string report)
    {
        var process = System.Diagnostics.Process.GetCurrentProcess();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var raw = new List<object>();
        try
        {
            if (phase == "seed")
            {
                await vm.ConnectFixture();
                raw.Add(new { syncMs = clock.Elapsed.TotalMilliseconds });
            }
            else
            {
                await vm.Resume();
                await Dispatcher.InvokeAsync(
                    () => { },
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle
                );
                if (Songs.Items.Count == 0)
                    throw new IOException("Seed the disposable benchmark profile first.");
                Songs.SelectedIndex = 0;
                if (!Search.Focus() || Songs.SelectedItem == null)
                    throw new IOException("Library did not accept focus and selection.");
                raw.Add(new { launchMs = (DateTime.Now - process.StartTime).TotalMilliseconds });
                if (phase == "launch")
                {
                    Songs.ScrollIntoView(Songs.Items[^1]);
                    Songs.UpdateLayout();
                    var panel = FindChild<System.Windows.Controls.Primitives.DataGridRowsPresenter>(Songs);
                    if (Songs.ItemContainerGenerator.ContainerFromIndex(Songs.Items.Count - 1) == null)
                        throw new IOException("The last library track could not be displayed.");
                    raw.Add(new { tracks = Songs.Items.Count, realizedRows = panel?.Children.Count });
                }
                if (phase == "query")
                {
                    for (int i = 0; i < 120; i++)
                    {
                        string term = (i % 6) switch
                        {
                            0 => "Night Ferry " + (i + 1),
                            1 => "池田",
                            2 => "Room Tapes",
                            3 => "Session Band",
                            4 => "missing" + i,
                            _ => "Blue Lantern",
                        };
                        var visible = new TaskCompletionSource(
                            TaskCreationOptions.RunContinuationsAsynchronously
                        );
                        void RowsChanged(
                            object? sender,
                            System.ComponentModel.PropertyChangedEventArgs e
                        )
                        {
                            if (e.PropertyName == "Rows")
                                visible.TrySetResult();
                        }
                        vm.PropertyChanged += RowsChanged;
                        clock.Restart();
                        try
                        {
                            Search.Text = term;
                            await visible.Task.WaitAsync(TimeSpan.FromSeconds(10));
                            await Dispatcher.InvokeAsync(
                                () => Songs.UpdateLayout(),
                                System.Windows.Threading.DispatcherPriority.ApplicationIdle
                            );
                            raw.Add(
                                new
                                {
                                    term,
                                    visibleMs = clock.Elapsed.TotalMilliseconds,
                                    rows = Songs.Items.Count,
                                }
                            );
                        }
                        finally
                        {
                            vm.PropertyChanged -= RowsChanged;
                        }
                    }
                }
                if (phase.StartsWith("scroll-", StringComparison.Ordinal))
                {
                    Apply(phase == "scroll-amp" ? "Bitstream 98" : "Silver Halide");
                    var syncing = vm.ConnectFixture();
                    while (vm.Status != "Syncing music library…" && !syncing.IsCompleted)
                        await Task.Delay(20);
                    await Task.Delay(250);
                    Songs.ApplyTemplate();
                    Songs.UpdateLayout();
                    var viewer = FindChild<ScrollViewer>(Songs)
                        ?? throw new IOException("Could not locate library scroll viewer.");
                    var frames = new List<double>();
                    double last = 0;
                    int maxRows = 0;
                    clock.Restart();
                    void Frame(object? sender, EventArgs e)
                    {
                        double elapsed = clock.Elapsed.TotalMilliseconds;
                        if (last > 0)
                            frames.Add(elapsed - last);
                        last = elapsed;
                        viewer.ScrollToVerticalOffset(
                            (elapsed / 18) % Math.Max(1, viewer.ScrollableHeight)
                        );
                        if (frames.Count % 30 == 0)
                            maxRows = Math.Max(
                                maxRows,
                                FindChild<System.Windows.Controls.Primitives.DataGridRowsPresenter>(Songs)?.Children.Count ?? 0
                            );
                    }
                    CompositionTarget.Rendering += Frame;
                    try
                    {
                        await Task.Delay(30000);
                    }
                    finally
                    {
                        CompositionTarget.Rendering -= Frame;
                    }
                    raw.Add(
                        new
                        {
                            frames,
                            maxRows,
                            stillSyncing = !syncing.IsCompleted,
                        }
                    );
                    await syncing;
                }
                if (phase == "idle")
                {
                    await Task.Delay(5000);
                    process.Refresh();
                    var cpu = process.TotalProcessorTime;
                    clock.Restart();
                    for (int i = 0; i < 60; i++)
                    {
                        await Task.Delay(1000);
                        process.Refresh();
                        raw.Add(
                            new
                            {
                                elapsedMs = clock.Elapsed.TotalMilliseconds,
                                cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds,
                                workingSetBytes = process.WorkingSet64,
                                privateAllocatedBytes = process.PrivateMemorySize64,
                            }
                        );
                    }
                }
            }
            File.WriteAllText(
                report,
                System.Text.Json.JsonSerializer.Serialize(
                    new
                    {
                        phase,
                        os = Environment.OSVersion.VersionString,
                        cores = Environment.ProcessorCount,
                        raw,
                    }
                )
            );
            Application.Current.Shutdown(0);
        }
        catch (Exception ex)
        {
            File.WriteAllText(report, Session.Message(ex));
            Application.Current.Shutdown(1);
        }
    }

    async Task Probe(string route, string file, string report)
    {
        // A separately launched fixture probe owns the only active media player in this process.
        using var engine = new Playback();
        using var api = new Plex(
            new Uri("http://127.0.0.1:32491"),
            "fixture-probe",
            "fixture-only"
        );
        var times = new List<long>();
        int ends = 0;
        string? error = null;
        try
        {
            if ((await api.Call("/identity")).Str("machineIdentifier") != "mixamp-demo")
                throw new IOException("Expected the loopback fixture.");
            var t = await api.Fresh("1");
            if (route is not ("http" or "local" or "direct-check"))
                throw new ArgumentException("Use http or local.");
            var completed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            engine.Ended += () =>
            {
                ends++;
                completed.TrySetResult();
            };
            engine.Failed += m => completed.TrySetException(new IOException(m));
            var scope = new Scope("demo", "mixamp-demo", "1");
            vm.Store.SaveCue(scope, t, route == "direct-check" ? new Cue() : new Cue(42000, 248000));
            await engine.Start(
                t,
                vm.Store.ReadCue(scope, t),
                api,
                route == "local" ? new Uri(Path.GetFullPath(file)) : null,
                default
            );
            var timeout = Task.Delay(TimeSpan.FromSeconds(route == "direct-check" ? 10 : 235));
            while (!completed.Task.IsCompleted)
            {
                if (timeout.IsCompleted)
                    throw new TimeoutException("Media completion timed out.");
                times.Add(engine.Position);
                if (route == "direct-check" && engine.Playing && engine.Position >= 750) break;
                await Task.Delay(100);
            }
            if (route != "direct-check" || completed.Task.IsCompleted) await completed.Task;
            await Task.Delay(300);
            if (route != "direct-check" && ends != 1)
                throw new IOException("Unexpected completion count.");
        }
        catch (Exception ex)
        {
            error = Session.Message(ex);
        }
        File.WriteAllText(
            report,
            System.Text.Json.JsonSerializer.Serialize(
                new
                {
                    route,
                    playbackRoute = engine.Route,
                    ends,
                    error,
                    positionSamplesMs = times,
                }
            )
        );
        Application.Current.Shutdown(error == null ? 0 : 1);
    }

    async Task CheckMenuTheme(MenuItem menu)
    {
        menu.IsSubmenuOpen = true;
        try
        {
            await Dispatcher.InvokeAsync(() => {}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            var popup = menu.Template.FindName("PART_Popup",menu) as System.Windows.Controls.Primitives.Popup;
            var first = (MenuItem)menu.Items[0];
            if (popup?.Child is not Border border || !popup.IsOpen ||
                !Equals(border.Background,FindResource("Paper")) || !Equals(first.Foreground,FindResource("Ink")))
                throw new IOException($"The open menu did not follow {theme}: {menu.Header}, popup={popup?.IsOpen}, child={popup?.Child?.GetType().Name}, background={Equals((popup?.Child as Border)?.Background,FindResource("Paper"))}, foreground={Equals(first.Foreground,FindResource("Ink"))}");
        }
        finally { menu.IsSubmenuOpen = false; }
    }

    async Task SmokeAppearance(string destination)
    {
        try
        {
            Directory.CreateDirectory(destination);
            var appearance = Menus.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "_Settings"));
            string MenuState(MenuItem item)
            {
                var source = System.Windows.PresentationSource.FromVisual(item);
                var popup = item.Template.FindName("PART_Popup", item) as System.Windows.Controls.Primitives.Popup;
                return $"{item.Header}: loaded={item.IsLoaded}, visible={item.IsVisible}, source={source?.GetType().Name ?? "null"}, open={item.IsSubmenuOpen}, role={item.Role}, popup={popup?.IsOpen.ToString() ?? "null"}, arrow={(item.Template.FindName("arrow", item) as System.Windows.Shapes.Path)?.Visibility.ToString() ?? "null"}";
            }
            void Expand(MenuItem item)
            {
                var peer = new System.Windows.Automation.Peers.MenuItemAutomationPeer(item);
                ((System.Windows.Automation.Provider.IExpandCollapseProvider)peer.GetPattern(
                    System.Windows.Automation.Peers.PatternInterface.ExpandCollapse)!).Expand();
            }
            bool activated = Activate();
            bool capture = System.Windows.Input.Mouse.Capture(Menus, System.Windows.Input.CaptureMode.SubTree);
            string preflight = $"activate={activated}, IsActive={IsActive}, loaded={IsLoaded}, menusEnabled={Menus.IsEnabled}, menusVisible={Menus.IsVisible}, source={System.Windows.PresentationSource.FromVisual(Menus)?.GetType().Name ?? "null"}, capture={capture}, captured={System.Windows.Input.Mouse.Captured?.GetType().Name ?? "null"}";
            if (!capture)
                throw new IOException("Appearance smoke could not capture menu input: " + preflight);
            async Task Invoke(MenuItem item)
            {
                var peer = new System.Windows.Automation.Peers.MenuItemAutomationPeer(item);
                ((System.Windows.Automation.Provider.IInvokeProvider)peer.GetPattern(
                    System.Windows.Automation.Peers.PatternInterface.Invoke)!).Invoke();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            Expand(appearance);
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (!appearance.IsSubmenuOpen)
                throw new IOException($"Settings did not open after automation expansion; {preflight}; {MenuState(appearance)}");
            Expand(themeMenu);
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            foreach (var option in themeMenu.Items.Cast<MenuItem>())
            {
                if (!appearance.IsSubmenuOpen) Expand(appearance);
                if (!themeMenu.IsSubmenuOpen) Expand(themeMenu);
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                if (option.Items.Count > 0 && (option.IsCheckable || option.Role != MenuItemRole.SubmenuHeader))
                    throw new IOException("Clicktunes must open as a submenu, not a checkable leaf.");
                if (option.Items.Count == 0)
                {
                    await Invoke(option);
                }
                else
                {
                    Expand(option);
                    await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    if (!appearance.IsSubmenuOpen || !themeMenu.IsSubmenuOpen)
                        throw new IOException($"Menu ancestor closed while opening {option.Header}; {preflight}; {MenuState(appearance)}; {MenuState(themeMenu)}; captured={System.Windows.Input.Mouse.Captured?.GetType().Name ?? "null"}");
                    var popup = option.Template.FindName("PART_Popup", option) as System.Windows.Controls.Primitives.Popup;
                    if (!option.IsSubmenuOpen || popup?.IsOpen != true ||
                        option.Template.FindName("arrow", option) is not System.Windows.Shapes.Path { Visibility: Visibility.Visible } ||
                        option.Items.Cast<MenuItem>().Any(m => m.Role != MenuItemRole.SubmenuItem))
                        throw new IOException($"Clicktunes color choices were not reachable in its submenu. {preflight}; captured={System.Windows.Input.Mouse.Captured?.GetType().Name ?? "null"}; {MenuState(appearance)}; {MenuState(themeMenu)}; {MenuState(option)}; children={string.Join(",", option.Items.Cast<MenuItem>().Select(m => $"{m.Header}:{m.Role}/loaded={m.IsLoaded}/visible={m.IsVisible}/source={System.Windows.PresentationSource.FromVisual(m)?.GetType().Name ?? "null"}"))}.");
                    if (option.Header.Equals(ThemeCatalog.Clicktunes))
                    {
                        var popupContent = (FrameworkElement)popup!.Child;
                        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                            (int)Math.Ceiling(popupContent.ActualWidth), (int)Math.Ceiling(popupContent.ActualHeight),
                            96, 96, PixelFormats.Pbgra32);
                        bitmap.Render(popupContent);
                        var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                        using var output = File.Create(Path.Combine(destination, "appearance-clicktunes-menu.png"));
                        png.Save(output);
                    }
                    foreach (var color in option.Items.Cast<MenuItem>())
                    {
                        if (!appearance.IsSubmenuOpen) Expand(appearance);
                        if (!themeMenu.IsSubmenuOpen) Expand(themeMenu);
                        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                        Expand(option);
                        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                        await Invoke(color);
                        if (theme != (string)option.Header || !color.IsChecked ||
                            option.Items.Cast<MenuItem>().Count(m => m.IsChecked) != 1 || !option.IsChecked ||
                            themeMenu.Items.Cast<MenuItem>().Count(m => m.IsChecked) != 1 ||
                            vm.Store.Get("installation", "clicktunesAccent") != (string)color.Header)
                            throw new IOException($"Clicktunes color selection failed: theme={theme}, leaf={color.Header}, checked={color.IsChecked}, checkedLeaves={option.Items.Cast<MenuItem>().Count(m => m.IsChecked)}, parent={option.IsChecked}, parents={themeMenu.Items.Cast<MenuItem>().Count(m => m.IsChecked)}, saved={vm.Store.Get("installation", "clicktunesAccent")}.");
                    }
                    option.IsSubmenuOpen = false;
                }
                if (theme != (string)option.Header || !option.IsChecked ||
                    themeMenu.Items.Cast<MenuItem>().Count(m => m.IsChecked) != 1 ||
                    vm.Store.Get("installation", "theme") != theme)
                    throw new IOException($"Theme selection was not exclusive and persisted: selected={theme}, item={option.Header}, checked={option.IsChecked}, parents={themeMenu.Items.Cast<MenuItem>().Count(m => m.IsChecked)}, stored={vm.Store.Get("installation", "theme")}.");
            }
            var clicktunes = themeMenu.Items.Cast<MenuItem>().Single(m => Equals(m.Header, ThemeCatalog.Clicktunes));
            if (!appearance.IsSubmenuOpen) Expand(appearance);
            if (!themeMenu.IsSubmenuOpen) Expand(themeMenu);
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            await Invoke(themeMenu.Items.Cast<MenuItem>().Single(m => Equals(m.Header, "Silver Halide")));
            if (clicktunes.Items.Cast<MenuItem>().Any(m => m.IsChecked))
                throw new IOException("Inactive Clicktunes accent remained checked.");
            var restoredAccent = clicktunes.Items.Cast<MenuItem>().First();
            if (!appearance.IsSubmenuOpen) Expand(appearance);
            if (!themeMenu.IsSubmenuOpen) Expand(themeMenu);
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Expand(clicktunes);
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            await Invoke(restoredAccent);
            if (!clicktunes.IsChecked || clicktunes.Items.Cast<MenuItem>().Count(m => m.IsChecked) != 1 ||
                themeMenu.Items.Cast<MenuItem>().Count(m => m.IsChecked) != 1 ||
                vm.Store.Get("installation", "theme") != ThemeCatalog.Clicktunes ||
                vm.Store.Get("installation", "clicktunesAccent") != (string)restoredAccent.Header)
                throw new IOException("Returning to Clicktunes did not restore its selected accent.");
            themeMenu.IsSubmenuOpen = false;
            appearance.IsSubmenuOpen = false;
            System.Windows.Input.Mouse.Capture(null);
            CoverToggle.IsEnabled = true;
            CoverArt.Source = new System.Windows.Media.DrawingImage(new System.Windows.Media.DrawingGroup
            {
                Children = { new System.Windows.Media.GeometryDrawing(Brushes.CornflowerBlue, null,
                    new System.Windows.Media.EllipseGeometry(new Point(20, 20), 20, 20)) }
            });
            CoverArt.RenderTransform = new RotateTransform(27);
            CoverArt.Visibility = Visibility.Visible;
            TrackDisplay.Text = "A very long deterministic title to exercise the Now Playing layout";
            TrackCredits.Inlines.Clear();
            TrackCredits.Inlines.Add(new System.Windows.Documents.Run("A long artist byline · Album title · FLAC"));
            var geometry = new List<object>();
            foreach (var sample in new[]
            {
                (System: 1d, App: 1d, Width: 1100d),
                (System: 2d, App: 1d, Width: 640d),
                (System: 2d, App: 1d, Width: 1100d),
                (System: 1d, App: 1.3, Width: 820d),
                (System: 2d, App: 1.3, Width: 640d),
            })
            {
                foreach (var sampleTheme in new[] { ThemeCatalog.Clicktunes, ThemeCatalog.ClicktunesDark, "Bitstream 98", "Groovamp" })
                {
                    FontSize = 12 * sample.System;
                    Apply(sampleTheme);
                    Shell.LayoutTransform = new ScaleTransform(sample.App, sample.App);
                    Width = sample.Width;
                    UpdateLayout();
                    await Dispatcher.InvokeAsync(() => UpdateLayout(), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    foreach (double angle in new[] { 0d, 27d, 90d })
                    {
                        CoverArt.RenderTransform = new RotateTransform(angle);
                        UpdateLayout();
                        var clip = (EllipseGeometry)CoverArt.Clip;
                        var transform = CoverArt.TransformToVisual(PlayerContent);
                        var center = transform.Transform(clip.Center);
                        var edgeX = transform.Transform(new Point(clip.Center.X + clip.RadiusX, clip.Center.Y));
                        var edgeY = transform.Transform(new Point(clip.Center.X, clip.Center.Y + clip.RadiusY));
                        double radius = Math.Max((edgeX - center).Length, (edgeY - center).Length);
                        var art = new Rect(center.X - radius, center.Y - radius, radius * 2, radius * 2);
                        var title = TrackDisplay.TransformToVisual(PlayerContent).TransformBounds(
                            new Rect(0, 0, TrackDisplay.ActualWidth, TrackDisplay.ActualHeight));
                        var credits = TrackCredits.TransformToVisual(PlayerContent).TransformBounds(
                            new Rect(0, 0, TrackCredits.ActualWidth, TrackCredits.ActualHeight));
                        if (art.IntersectsWith(title) || art.IntersectsWith(credits))
                            throw new IOException($"Rotating artwork overlaps title/byline at system {sample.System:P0}, app {sample.App:P0}, {sample.Width}px, angle {angle}°: art={art}, title={title}, credits={credits}.");
                        geometry.Add(new
                        {
                            theme = sampleTheme, systemScale = sample.System, appScale = sample.App,
                            width = sample.Width, angle, art = art.ToString(),
                            title = title.ToString(), credits = credits.ToString()
                        });
                        if (angle == 27 &&
                            ((sampleTheme == ThemeCatalog.Clicktunes && sample.System == 1 && sample.App == 1 && sample.Width == 1100) ||
                             (sampleTheme == ThemeCatalog.ClicktunesDark && sample.System == 2 && sample.App == 1.3 && sample.Width == 640) ||
                             (sampleTheme == "Groovamp" && sample.System == 2 && sample.App == 1 && sample.Width == 1100)))
                        {
                            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                                (int)ActualWidth, (int)ActualHeight, 96, 96, PixelFormats.Pbgra32);
                            bitmap.Render(this);
                            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                            using var output = File.Create(Path.Combine(destination,
                                $"appearance-{sampleTheme.Replace(" ", "-")}-{(int)sample.Width}-{sample.App:P0}.png"));
                            encoder.Save(output);
                        }
                    }
                }
            }
            File.WriteAllText(Path.Combine(destination, "appearance-smoke.json"),
                System.Text.Json.JsonSerializer.Serialize(new { passed = true, geometry }));
            Application.Current.Shutdown(0);
        }
        catch (Exception ex)
        {
            System.Windows.Input.Mouse.Capture(null);
            File.WriteAllText(Path.Combine(destination, "failure.txt"), ex.ToString());
            Application.Current.Shutdown(1);
        }
    }

    async Task Smoke(string destination)
    {
        try
        {
            Directory.CreateDirectory(destination);
            CheckUpdateLayouts();
            var firstSetup = vm.ConnectFixture();
            if (!vm.IsInitializing || vm.Action.CanExecute("Songs"))
                throw new IOException("First setup must disable library commands until ready.");
            await firstSetup;
            if (vm.IsInitializing || !vm.IsLibraryInteractive)
                throw new IOException("Completed setup did not enable the library.");
            var reopening = vm.Resume();
            if (vm.IsInitializing) throw new IOException("A cached restart should not lock library browsing.");
            for (int attempt = 0; attempt < 8 && Songs.Items.Count > 0; attempt++)
            {
                Songs.SelectedIndex = attempt % 2 == 0 ? 0 : Songs.Items.Count - 1;
                Songs.ScrollIntoView(Songs.SelectedItem);
                await Dispatcher.InvokeAsync(() => {}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            await reopening;
            Songs.SelectedIndex = 0;
            Songs.ScrollIntoView(Songs.SelectedItem);
            if (System.Windows.Controls.VirtualizingPanel.GetVirtualizationMode(Songs) != System.Windows.Controls.VirtualizationMode.Standard)
                throw new IOException("Track rows must not recycle while paged data is replaced.");
            if (!ReferenceEquals(Songs.FindResource(SystemColors.HighlightBrushKey), Songs.FindResource(SystemColors.InactiveSelectionHighlightBrushKey)))
                throw new IOException("The track selection highlight must remain visible while focus is elsewhere.");
            if (Songs.Items.Count == 0)
                throw new IOException("No demo rows realized.");
            Songs.UpdateLayout();
            foreach (var weight in new[] { FontWeights.Normal, FontWeights.Bold })
            {
                FontWeight = weight;
                UpdateLayout();
                var titles = VisualChildren<TextBlock>(Songs).Where(t =>
                    System.Windows.Data.BindingOperations.GetBinding(t, TextBlock.TextProperty)?.Path.Path == nameof(Track.Title)).ToArray();
                if (titles.Length == 0 || titles.Any(t => t.FontWeight != weight))
                    throw new IOException("Track titles must inherit the same weight as the other columns.");
            }
            FontWeight = FontWeights.Normal;
            await CheckLetterNavigation();
            Songs.SelectedIndex = 0;
            Songs.ScrollIntoView(Songs.SelectedItem);
            Songs.UpdateLayout();
            await CheckArtistNavigation();
            NavigationScroll.Height = 100;
            UpdateLayout();
            PlaylistLinks.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, -120)
                { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseWheelEvent });
            UpdateLayout();
            if (NavigationScroll.VerticalOffset <= 0)
                throw new IOException("Mouse wheel over playlists did not scroll navigation.");
            PlaylistLinks.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, 120)
                { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseWheelEvent });
            UpdateLayout();
            if (NavigationScroll.VerticalOffset != 0)
                throw new IOException("Mouse wheel over playlists did not scroll back up.");
            NavigationScroll.Height = double.NaN;
            ToggleDetails(this, new RoutedEventArgs());
            UpdateLayout();
            double originalDetailsWidth = DetailsWidth.ActualWidth;
            DetailsSplitter.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                System.Windows.PresentationSource.FromVisual(this), 0, System.Windows.Input.Key.Left)
                { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent });
            UpdateLayout();
            if (!DetailsSplitter.IsVisible || DetailsWidth.ActualWidth <= originalDetailsWidth)
                throw new IOException("Track details splitter did not resize the pane.");
            DetailsSplitter.RaiseEvent(new System.Windows.Controls.Primitives.DragCompletedEventArgs(0, 0, false));
            double resizedDetailsWidth = DetailsWidth.ActualWidth;
            ToggleDetails(this, new RoutedEventArgs());
            UpdateLayout();
            if (DetailsSplitter.IsVisible || DetailsWidth.ActualWidth != 0)
                throw new IOException("Closing track details left an empty column.");
            ToggleDetails(this, new RoutedEventArgs());
            UpdateLayout();
            if (Math.Abs(DetailsWidth.ActualWidth - resizedDetailsWidth) > 1)
                throw new IOException("Track details did not retain its resized width.");
            ToggleDetails(this, new RoutedEventArgs());
            if(vm.SortColumn!=nameof(Track.Artist) || vm.Descending ||
                Songs.Columns.Single(c=>ColumnKey(c)==nameof(Track.ArtistDisplay)).Visibility!=Visibility.Collapsed)
                throw new IOException("Songs should open with album artist sorted A–Z.");
            foreach(var name in new[]{"Ubuntu","Barlow","Atkinson Hyperlegible Next"})
            {
                fontMenu.Items.Cast<MenuItem>().Single(m=>Equals(m.Header,name)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                if(!new Typeface(FontFamily,FontStyles.Normal,FontWeights.Normal,FontStretches.Normal).TryGetGlyphTypeface(out var face)
                    || !face.FamilyNames.Values.Contains(name))
                    throw new IOException("The bundled font did not load: "+name);
            }
            await vm.Run("Radio");
            if (ImportMusicButton.IsVisible || !RadioPane.IsVisible || Songs.IsVisible || !StationList.Children.OfType<Button>().Any(b => Equals(b.Content, "Artist Mix Builder")))
                throw new IOException("Radio navigation did not open the station browser.");
            await OpenRadioChoices(vm.Stations.Single(s => s.Kind == "artist"));
            RadioChoicesList.SelectedIndex = 0;
            AddSeed.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!PlayStation.IsEnabled || mixSeeds.Count != 1) throw new IOException("Artist selection failed.");
            BackToRadio(this, new RoutedEventArgs());
            await vm.Run("Songs");
            Songs.UpdateLayout();
            var header = FindChild<System.Windows.Controls.Primitives.DataGridColumnHeader>(Songs);
            var picker = header?.ContextMenu ?? throw new IOException("Column picker is missing.");
            var path = Songs.Columns.Single(c => c.SortMemberPath == nameof(Track.FilePath));
            var toggle = picker.Items.Cast<MenuItem>().Single(m => Equals(m.Header, path.Header));
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            if (path.Visibility != Visibility.Visible)
                throw new IOException("File path column did not appear.");
            await vm.Sort(nameof(Track.FilePath));
            if (!vm.Rows.Where(t=>t.Id!="").Select(t => t.FilePath).SequenceEqual(vm.Rows.Where(t=>t.Id!="").Select(t => t.FilePath)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)))
                throw new IOException("Library file path ordering failed.");
            toggle.IsChecked = false;
            toggle.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await vm.Sort(nameof(Track.Title));
            var libraryMenu = Menus.Items.OfType<MenuItem>().Single(m => Equals(m.Header,"_Library"));
            var settings = Menus.Items.OfType<MenuItem>().Single(m => Equals(m.Header,"_Settings"));
            var settingsItems = settings.Items.OfType<MenuItem>().ToArray();
            foreach (var command in new[] { "File access settings…", "Choose import folder…" })
            {
                if (settingsItems.Single(m => Equals(m.CommandParameter, command)).Command != vm.Action ||
                    libraryMenu.Items.OfType<MenuItem>().Any(m => Equals(m.CommandParameter, command)))
                    throw new IOException($"{command} must use the library command from Settings only.");
            }
            var equalizer = settingsItems.Single(m => Equals(m.Header, "Equalizer"));
            if (!equalizer.Items.OfType<MenuItem>().Select(m => (string)m.Header)
                    .SequenceEqual(ToneProfile.Modes.Append("Custom…")))
                throw new IOException("Settings did not expose all equalizer presets and the custom editor.");
            var visualizer = settings.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Visualizer"));
            foreach (bool enabled in new[] { true, false })
            {
                visualizer.IsChecked = enabled;
                visualizer.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                UpdateLayout();
                if (Levels.IsVisible != enabled)
                    throw new IOException("Visualizer visibility did not follow the Settings menu.");
            }
            Songs.SelectedIndex = 0;
            Songs.Focus();
            await vm.Run("Add to Queue");
            var selected = Songs.SelectedItem;
            glassOption.IsChecked=true;
            glassOption.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            if(vm.Store.Get("installation","glass")!="on")throw new IOException("Glass appearance preference was not saved.");
            glassOption.IsChecked=false;
            glassOption.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            vm.Store.Set("installation", "limeStyle", "traditional");
            foreach (MenuItem option in themeMenu.Items)
            {
                var name = (string)option.Header;
                if (name is ThemeCatalog.Clicktunes or ThemeCatalog.ClicktunesDark)
                {
                    var colors = option.Items.Cast<MenuItem>().ToArray();
                    if (!colors.Select(m => (string)m.Header).SequenceEqual(ThemeCatalog.ClicktunesAccents.Select(a => a.Name)) || colors.Any(m => m.HasItems))
                        throw new IOException("Clicktunes should list its colors directly.");
                    if (option.IsCheckable || option.Role != MenuItemRole.SubmenuHeader)
                        throw new IOException("Clicktunes must open as a submenu, not a checkable leaf.");
                    var color = colors.Single(m => Equals(m.Header, clicktunesAccent.Name));
                    color.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    if (!color.IsChecked || colors.Count(m => m.IsChecked) != 1 || !option.IsChecked)
                        throw new IOException("Clicktunes accent selection must be exclusive while retaining its active-theme check.");
                }
                else option.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                if (theme != name || !option.IsChecked || themeMenu.Items.OfType<MenuItem>().Count(m => m.IsChecked) != 1 ||
                    vm.Store.Get("installation", "theme") != name)
                    throw new IOException("Theme menu failed to apply and save " + name);
                UpdateLayout();
                await Dispatcher.InvokeAsync(
                    () => { },
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle
                );
                if (name == "LimeWireframe" &&
                    (!IsVisible || headPlayer != null || LimeShell.IsVisible || !PlayerDeck.IsVisible || !DetailsButton.IsVisible))
                    throw new IOException("LimeWireframe must use the standard library layout and details controls.");
                if (!ReferenceEquals(selected, Songs.SelectedItem))
                    throw new IOException("Theme lost the selected track.");
                if(Math.Abs(SpectrumColumn.ActualWidth-PlayerContent.ActualWidth/2)>1 ||
                    TrackDisplay.TranslatePoint(new Point(TrackDisplay.ActualWidth,0),PlayerContent).X >
                    SpectrumColumn.Offset+1)
                    throw new IOException("Now Playing text overlaps the spectrum.");
                await CheckMenuTheme(libraryMenu);
                await CheckMenuTheme((MenuItem)CastControls.Items[0]);
                var visual = (FrameworkElement)Content;
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                    (int)visual.ActualWidth,
                    (int)visual.ActualHeight,
                    96,
                    96,
                    PixelFormats.Pbgra32
                );
                bitmap.Render(visual);
                var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                using var stream = File.Create(Path.Combine(destination, name + ".png"));
                png.Save(stream);
            }
            fontMenu.Items.Cast<MenuItem>().Single(m => Equals(m.Tag,"ubuntu")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Apply("Bitstream 98");
            foreach (var family in new[] { Songs.FontFamily, libraryMenu.FontFamily, TrackDisplay.FontFamily })
            {
                if (!new Typeface(family,FontStyles.Normal,FontWeights.Normal,FontStretches.Normal)
                    .TryGetGlyphTypeface(out var glyphs) || !glyphs.FamilyNames.Values.Contains("Ubuntu"))
                    throw new IOException("The Ubuntu option did not load the bundled font.");
            }
            fontMenu.Items.Cast<MenuItem>().Single(m => Equals(m.Tag,"theme")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            if (FontFamily.Source != (SystemParameters.HighContrast ? "Segoe UI" : "Tahoma") ||
                vm.Store.Get("installation","font") != "theme")
                throw new IOException("Selecting Theme font did not restore the theme font.");
            var lengthChoices = settings.Items.OfType<MenuItem>()
                .Single(m => Equals(m.Header,"Generated playlist and radio _length")).Items.Cast<MenuItem>().ToArray();
            int savedLength=vm.Store.GeneratedTrackCount;
            if (!lengthChoices.Select(m => (int)m.Tag).SequenceEqual(new[] {25,50,75,100}) ||
                !Equals(lengthChoices.Single(m => m.IsChecked).Tag,savedLength))
                throw new IOException("Generated length choices do not reflect the saved preference.");
            try
            {
                foreach (var item in lengthChoices)
                {
                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    if (vm.Store.GeneratedTrackCount!=(int)item.Tag || lengthChoices.Single(m => m.IsChecked)!=item)
                        throw new IOException("Choosing a generated length did not save and select it.");
                }
            }
            finally { lengthChoices.Single(m => Equals(m.Tag,savedLength)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); }
            var selectedTrack = (Mixamp.Core.Track)selected;
            await ExerciseEditor(selectedTrack);
            var scroll = VisualChildren<System.Windows.Controls.Primitives.ScrollBar>(Songs)
                .First(bar => bar.IsVisible && bar.Orientation == Orientation.Vertical);
            if (scroll.Template.FindName("grip",scroll) is not System.Windows.Controls.Primitives.Thumb)
                throw new IOException("The grid did not use the theme scrollbar.");
            await vm.Run("Radio");
            await vm.PlayRadio(vm.Stations.First(s => s.Kind == "station"), []);
            UpdateLayout();
            if (ImportMusicButton.IsVisible || !QueueBack.IsVisible || !Songs.IsVisible || Songs.Items.Count == 0 || !ReferenceEquals(vm.Rows,vm.Queue))
                throw new IOException("Starting a station did not open the live queue.");
            var originalQueue = vm.Queue.ToArray();
            var originalTrack = vm.Current;
            var originalIndex = vm.PlayingQueueIndex;
            await CheckTrackHeaderSorting();
            if(!ReferenceEquals(vm.Current,originalTrack) || vm.PlayingQueueIndex!=originalIndex ||
               !vm.Queue.SequenceEqual(originalQueue))
                throw new IOException("Sorting the radio view changed playback or queue order.");
            var wasPlaying = vm.Playing;
            var originalShuffle = vm.IsShuffleEnabled;
            var shuffleButton = VisualChildren<System.Windows.Controls.Primitives.ToggleButton>(LibraryTools)
                .Single(button => Equals(button.CommandParameter, "Shuffle"));
            foreach (var enabled in new[] { !originalShuffle, originalShuffle })
            {
                shuffleButton.Command.Execute(shuffleButton.CommandParameter);
                await Dispatcher.InvokeAsync(() => {}, System.Windows.Threading.DispatcherPriority.DataBind);
                if (shuffleButton.IsChecked != enabled || vm.IsShuffleEnabled != enabled || vm.Playing != wasPlaying ||
                    !ReferenceEquals(vm.Current, originalTrack) || vm.PlayingQueueIndex != originalIndex ||
                    !vm.Queue.SequenceEqual(originalQueue))
                    throw new IOException("Toggling shuffle changed playback or the live queue.");
            }
            vm.SearchText="Session";
            using(var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                while(Songs.Items.Filter==null)await Task.Delay(20,timeout.Token);
            Songs.SelectedIndex=0;
            var chosen=(Track)Songs.SelectedItem;
            await vm.Run("Play");
            if(vm.PlayingQueueIndex!=Array.FindIndex(originalQueue,t=>ReferenceEquals(t,chosen)))
                throw new IOException("Playing a filtered, sorted radio row selected the wrong queue entry.");
            await vm.Run("Radio");
            if (!RadioPane.IsVisible || QueueBack.IsVisible || vm.Queue.Count == 0)
                throw new IOException("Returning to stations lost the queue.");
            await CheckPlaylistNavigation();
            Application.Current.Shutdown(0);
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(destination, "failure.txt"), ex.ToString());
            Application.Current.Shutdown(1);
        }
    }

    static T? FindChild<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
                return match;
            if (FindChild<T>(child) is { } nested)
                return nested;
        }
        return null;
    }

    static void CheckUpdateLayouts()
    {
        var folder=Directory.CreateTempSubdirectory("mixamp-update-layout-");
        try
        {
            var root=folder.FullName;
            var registered=root+Path.DirectorySeparatorChar;
            var payload=Path.Combine(root,"app")+Path.DirectorySeparatorChar;
            File.WriteAllBytes(Path.Combine(root,"Mixamp.exe"),[]);
            if(WindowsUpdate.ResolveLayout(payload,registered)!=(root,true) ||
               WindowsUpdate.ResolveLayout(registered,registered)!=(root,true) ||
               WindowsUpdate.ResolveLayout(payload,null)!=(root,false))
                throw new IOException("Incorrect Windows update package selection.");
            try { WindowsUpdate.ResolveLayout(registered,null); }
            catch(IOException) { return; }
            throw new IOException("An unregistered standalone build must not replace its parent directory.");
        }
        finally { folder.Delete(true); }
    }

    async Task CheckLetterNavigation()
    {
        LetterToggle.IsChecked=true;
        LetterToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        async Task Jump(string column,string letter)
        {
            var button=LetterButtons.Children.OfType<Button>().Single(b=>Equals(b.Content,letter));
            await Dispatcher.InvokeAsync(()=>{}, System.Windows.Threading.DispatcherPriority.Loaded);
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Songs.SelectedIndex=-1;
            if(!button.IsEnabled)throw new IOException($"Cannot request {letter} while loading {column}.");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while(letterRefreshQueued || letterRequest!=null)await Task.Delay(20,timeout.Token);
            UpdateLayout();
            if(!button.IsVisible || !button.IsEnabled || button.ActualWidth<1 ||
               !letterOffsets.TryGetValue(letter,out var target))
                throw new IOException($"{column} index missing {letter}: {string.Join(",",letterOffsets.Keys)}; {vm.Status}");
            while(Songs.SelectedIndex!=target && !timeout.IsCancellationRequested)await Task.Delay(20);
            await Dispatcher.InvokeAsync(()=>{}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            UpdateLayout();
            if(Songs.SelectedIndex!=target || Songs.SelectedItem is not Track track ||
               !TrackLetters.Key(track,column).StartsWith(letter,StringComparison.OrdinalIgnoreCase) ||
               Songs.ItemContainerGenerator.ContainerFromIndex(target) is not DataGridRow { IsVisible:true })
                throw new IOException($"{column} jump to {letter} expected row {target}, selected {Songs.SelectedIndex}; {vm.Status}");
        }
        await Jump("Artist","S");
        await CheckSortIndicator("Artist",System.ComponentModel.ListSortDirection.Ascending);
        await vm.Sort("Title");
        await Jump("Title","S");
        await CheckSortIndicator("Title",System.ComponentModel.ListSortDirection.Ascending);
        await Jump("Title","A");
        LetterToggle.IsChecked=false;
        LetterToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await vm.Sort("Title");
        await CheckSortIndicator("Title",System.ComponentModel.ListSortDirection.Descending);
        await vm.Sort("Artist");
    }

    async Task CheckTrackHeaderSorting()
    {
        await Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Songs.UpdateLayout();
        var titles=Songs.Items.Cast<Track>().Select(t=>t.Title).OrderBy(t=>t).ToArray();
        foreach(var descending in new[]{false,true})
        {
            var header=VisualChildren<System.Windows.Controls.Primitives.DataGridColumnHeader>(Songs)
                .Single(h=>Equals(h.Content,"Title"));
            if(!header.Column.CanUserSort || !Songs.CanUserSortColumns)
                throw new IOException($"Title header sorting disabled in {vm.Section}.");
            var rows=vm.Rows;
            // Raising Click alone skips DataGridColumnHeader.OnClick's built-in sorting.
            header.GetType().GetMethod("OnClick",System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!.Invoke(header,null);
            await Dispatcher.InvokeAsync(()=>{}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while(vm.Section=="Playlists" && ReferenceEquals(rows,vm.Rows))await Task.Delay(20,timeout.Token);
            await CheckSortIndicator("Title",descending ? System.ComponentModel.ListSortDirection.Descending :
                System.ComponentModel.ListSortDirection.Ascending);
            if(!Songs.Items.Cast<Track>().Select(t=>t.Title).SequenceEqual(descending ? titles.Reverse() : titles))
                throw new IOException($"Title sorting failed in {vm.Section}.");
        }
    }

    async Task CheckSortIndicator(string column, System.ComponentModel.ListSortDirection direction)
    {
        await Dispatcher.InvokeAsync(()=>{}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Songs.UpdateLayout();
        if(VisualChildren<FrameworkElement>(Songs).Any(child=>
            child.Name=="SortIndicator" && child.Visibility==Visibility.Hidden))
            throw new IOException("Inactive sort indicators must not take space from narrow headers.");
        var marked=VisualChildren<System.Windows.Controls.Primitives.DataGridColumnHeader>(Songs)
            .Where(header=>VisualChildren<FrameworkElement>(header).Any(child=>
                child.Name=="SortIndicator" && child.IsVisible && child.ActualWidth>0 && child.ActualHeight>0))
            .ToArray();
        if(marked.Length!=1 || ColumnKey(marked[0].Column)!=column || marked[0].SortDirection!=direction)
            throw new IOException($"Expected one visible sort indicator on {column} ({direction}); found {string.Join(", ",marked.Select(h=>$"{h.Content} {h.SortDirection}"))}.");
    }

    async Task ExerciseEditor(Mixamp.Core.Track track)
    {
        Exception? failure = null;
        var dispatch = Dispatcher.InvokeAsync(
            async () =>
            {
                var editor = Application.Current.Windows.OfType<Editor>().Single();
                try
                {
                    var tabs = FindChild<TabControl>(editor)!;
                    tabs.SelectedIndex = 1;
                    editor.UpdateLayout();
                    foreach (var control in VisualChildren<CheckBox>(editor))
                        control.IsChecked = true;
                    foreach (var box in VisualChildren<TextBox>(editor))
                        box.Text =
                            System.Windows.Automation.AutomationProperties.GetName(box)
                            == "Start time"
                                ? "0:42"
                                : "4:08";
                    var save = VisualChildren<Button>(editor)
                        .Single(b => b.Content as string == "Save changes");
                    save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (vm.Store.ReadCue(vm.Scope, track) != new Cue(42000, 248000))
                        throw new IOException("Song Info did not save the range.");
                    tabs.SelectedIndex = 0;
                    editor.UpdateLayout();
                    var title = VisualChildren<TextBox>(editor)
                        .Single(b =>
                            System.Windows.Automation.AutomationProperties.GetName(b) == "Title"
                        );
                    title.Text = "Demo · verified title";
                    save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(70));
                    while (!save.IsEnabled)
                        await Task.Delay(50, timeout.Token);
                    if ((await vm.Api!.Fresh(track.Id)).Title != title.Text)
                        throw new IOException("Song Info did not verify the new title.");
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    editor.Close();
                }
            },
            System.Windows.Threading.DispatcherPriority.ApplicationIdle
        );
        await vm.Run("Song Info");
        await (await dispatch.Task);
        if (failure != null)
            throw failure;
    }

    async Task CheckArtistNavigation()
    {
        var track = await vm.Api!.Fresh("1");
        await vm.OpenCredit(MusicCredit.For(track, "artist")!);
        if (!ArtistPane.IsVisible || PopularList.Items.Count != 5 || ReleaseCards.Items.Count == 0)
            throw new IOException("Artist page did not show popular tracks and releases.");
        var chip = DiscFilters.Children.OfType<RadioButton>().Single(c => Equals(c.Tag, "short"));
        chip.IsChecked = true;
        chip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var ep = ReleaseCards.Items.OfType<ArtistRelease>().Single();
        if (ep.Kind != "EP") throw new IOException("Singles and EPs did not filter the discography.");
        await vm.OpenCredit(new("Album", ep.Id, ep.Title, false));
        if (vm.Section != "Album" || vm.Rows.Count == 0 || !Songs.IsVisible)
            throw new IOException("Opening a release did not show its tracks.");
        await vm.NavigateHistory(false);
        if (!ArtistPane.IsVisible || chip.IsChecked != true || ReleaseCards.Items.Count != 1)
            throw new IOException("Back did not restore the selected discography filter.");
        await vm.Run("Songs");
        Songs.SelectedIndex = 0;
        Songs.ScrollIntoView(Songs.SelectedItem);
    }

    async Task CheckPlaylistNavigation()
    {
        var track = await vm.Api!.Fresh("1");
        string playlist = (await vm.Library.AddToPlaylist(null, "Delete key regression", track))
            .Items("Metadata").Single().Str("ratingKey");
        await vm.Library.AddToPlaylist(playlist, "", await vm.Api.Fresh("2"));
        await vm.Library.AddToPlaylist(playlist, "", track);
        await vm.Run("Songs");
        await vm.OpenPlaylist(playlist);
        await CheckTrackHeaderSorting();
        await vm.Run("Up Next");
        bool wasPlaying = vm.Playing;
        await vm.NavigateHistory(false);
        if (vm.Section != "Playlists" || vm.Rows.Count != 3 || !vm.CanGoForward || vm.Playing != wasPlaying)
            throw new IOException("Back did not restore the playlist independently of playback.");
        await vm.NavigateHistory(false);
        if (vm.Section != "Songs") throw new IOException("Back did not restore Songs.");
        await vm.NavigateHistory(true);
        if (vm.Section != "Playlists" || vm.Rows.Count != 3) throw new IOException("Forward did not restore the playlist.");
        await vm.Run("Songs");
        if (vm.CanGoForward) throw new IOException("New navigation must clear forward history.");
        await vm.OpenPlaylist(playlist);
        Songs.UpdateLayout();
        Songs.SelectedItems.Clear();
        Songs.SelectedItems.Add(Songs.Items[0]);
        Songs.SelectedItems.Add(Songs.Items[1]);
        Songs.Focus();
        var originalRows = vm.Rows;
        var key = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
            System.Windows.PresentationSource.FromVisual(this), 0, System.Windows.Input.Key.Delete)
            { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
        Songs.RaiseEvent(key);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (ReferenceEquals(originalRows, vm.Rows)) await Task.Delay(50, timeout.Token);
        var remaining = (await vm.Library.PlaylistTracks(playlist, 0)).Tracks;
        if (!key.Handled || remaining.Count != 1 || remaining[0].Id != track.Id || (await vm.Api.Fresh(track.Id)).Id != track.Id)
            throw new IOException("Delete must preserve other playlist occurrences and the library track.");
        await vm.Library.DeletePlaylist(playlist);
        await vm.Run("Songs");
    }

    static IEnumerable<T> VisualChildren<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed)
                yield return typed;
            foreach (var descendant in VisualChildren<T>(child))
                yield return descendant;
        }
    }
}
