using System.Windows.Media;

namespace Mixamp;

public partial class MainWindow
{
    // The packaged UI smoke test runs on Windows runners without an audio endpoint.
    // Keep the real session and command routing; --probe-media still uses Playback.
    sealed class SmokePlayback : IPlayback
    {
        public event Action<bool>? StateChanged;
        public event Action? Ended { add { } remove { } }
        public event Action<string>? Failed { add { } remove { } }
        public event Action<int>? Skip { add { } remove { } }
        public string EqMode { get; set; } = "Auto";
        public string EqProfile => EqMode;
        public string Route => "UI fixture";
        public bool Playing { get; private set; }
        public long Position { get; private set; }
        public double Volume { get; set; } = .7;

        public Task Start(Track track, Cue cue, Plex? server, Uri? source, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Position = cue.Start ?? 0;
            Playing = true;
            return Task.CompletedTask;
        }

        public void Toggle()
        {
            Playing = !Playing;
            StateChanged?.Invoke(Playing);
        }

        public void Seek(long ms) => Position = ms;
        public void Stop() => Playing = false;
        public void Dispose() => Stop();
    }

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
            Activate();
            var library = Menus.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "_Library"));
            if (Menus.Items.OfType<MenuItem>().Any(m => m.Header is "_Mixamp" or "_Settings") ||
                !library.Items.OfType<MenuItem>().Any(m => Equals(m.Header, "Check for Updates…")))
                throw new IOException("Settings and Check for Updates must be under Library, without a separate app menu.");
            await CheckMenuTheme(library);
            var command = library.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "_Settings…"));
            if (command.InputGestureText != "Ctrl+,")
                throw new IOException("Settings must show its Ctrl+, shortcut.");
            // The click runs a modal dispatcher loop. Inspect the real window and close it even if a check fails.
            var inspect = Dispatcher.InvokeAsync(() =>
            {
                var dialog = OwnedWindows.OfType<SettingsWindow>().Single(w => w.IsVisible);
                try
                {
                    if (Dialogs.Owner != dialog || !dialog.ThemeChoice.IsVisible || !dialog.ThemeChoice.Items.Cast<PlayerTheme>().SequenceEqual(ThemeCatalog.All) ||
                        !dialog.AccentChoice.Items.Cast<SelectionAccent>().SequenceEqual(ThemeCatalog.ClicktunesAccents))
                        throw new IOException("Settings did not offer all themes and accents.");
                    foreach (var option in ThemeCatalog.All)
                    {
                        dialog.ThemeChoice.SelectedItem = option;
                        dialog.UpdateLayout();
                        bool clicktunes = option.Name is ThemeCatalog.Clicktunes or ThemeCatalog.ClicktunesDark;
                        if (dialog.AccentChoice.IsVisible != clicktunes || theme != option.Name ||
                            vm.Store.Get("installation", "theme") != theme || !Equals(dialog.Background, FindResource("Side")))
                            throw new IOException("Settings did not follow the selected theme: " + option.Name);
                        if (!clicktunes) continue;
                        foreach (var color in ThemeCatalog.ClicktunesAccents.Reverse())
                        {
                            dialog.AccentChoice.SelectedItem = color;
                            if (clicktunesAccent != color || vm.Store.Get("installation", "clicktunesAccent") != color.Name)
                                throw new IOException("Settings did not save the Clicktunes accent: " + color.Name);
                            if (!SystemParameters.HighContrast &&
                                (FindResource("NavSelection") is not SolidColorBrush fill || fill.Color != Paint(color.Top).Color ||
                                 FindResource("NavSelectionText") is not SolidColorBrush text || text.Color != Paint(color.Text).Color))
                                throw new IOException($"{theme} changed the {color.Name} selection colors.");
                        }
                    }
                    dialog.ThemeChoice.SelectedValue = ThemeCatalog.Clicktunes;
                    if (!Equals(dialog.AccentChoice.SelectedItem, clicktunesAccent) || !dialog.AccentChoice.IsVisible)
                        throw new IOException("Returning to Clicktunes did not restore its selected accent.");
                    dialog.UpdateLayout();
                    var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                        (int)dialog.ActualWidth, (int)dialog.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(dialog);
                    var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                    using var output = File.Create(Path.Combine(destination, "appearance-settings.png"));
                    png.Save(output);
                }
                finally { dialog.Close(); }
            }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await inspect;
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
            foreach (bool requestGlass in new[] { false, true })
            foreach (var sample in new[]
            {
                (System: 1d, App: 1d, Width: 1100d),
                (System: 2d, App: 1d, Width: 640d),
                (System: 2d, App: 1d, Width: 1100d),
                (System: 1d, App: 1.3, Width: 820d),
                (System: 2d, App: 1.3, Width: 640d),
            })
            {
                glassEnabled = requestGlass;
                foreach (var sampleTheme in new[] { ThemeCatalog.Clicktunes, ThemeCatalog.ClicktunesDark, "Bitstream 98", "Groovamp" })
                {
                    FontSize = 12 * sample.System;
                    Apply(sampleTheme);
                    Shell.LayoutTransform = new ScaleTransform(sample.App, sample.App);
                    Width = sample.Width;
                    UpdateLayout();
                    await Dispatcher.InvokeAsync(() => UpdateLayout(), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    Rect PlayerBounds(FrameworkElement part) =>
                        part.TransformToVisual(DeckLayout).TransformBounds(new Rect(part.RenderSize));
                    var display = PlayerBounds(PlayerScreen);
                    if (display.IntersectsWith(PlayerBounds(TransportKeys)) || display.IntersectsWith(PlayerBounds(VolumePanel)))
                        throw new IOException($"{theme} playback controls overlap the display at {sample.Width}px, app {sample.App:P0}.");
                    if (TrackDisplay.ActualWidth < 40)
                        throw new IOException($"{theme} title collapsed to {TrackDisplay.ActualWidth}px at {sample.Width}px, app {sample.App:P0}.");
                    if (sampleTheme == "Bitstream 98" && glassActive)
                    {
                        var seek = PlayerBounds(SeekBar);
                        var cast = PlayerBounds(CastControls);
                        if (PlayerBounds(TimeDisplay).Right > PlayerBounds(CoverToggle).Left ||
                            PlayerBounds(TransportCapsule).Right > seek.Left || seek.Width < 40 ||
                            seek.Right > PlayerBounds(VolumeCapsule).Left ||
                            PlayerBounds(VolumeBar).Right + 8 > cast.Left || cast.Right > DeckLayout.ActualWidth + 1)
                            throw new IOException($"Bitstream glass controls overlap at {sample.Width}px, app {sample.App:P0}: seek={seek}, cast={cast}.");
                    }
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
                            theme = sampleTheme, requestGlass, glassActive, systemScale = sample.System, appScale = sample.App,
                            width = sample.Width, angle, art = art.ToString(),
                            title = title.ToString(), credits = credits.ToString()
                        });
                        if (angle == 27 &&
                            ((sampleTheme == ThemeCatalog.Clicktunes && sample.System == 1 && sample.App == 1 && sample.Width == 1100) ||
                             (sampleTheme == ThemeCatalog.ClicktunesDark && sample.System == 2 && sample.App == 1.3 && sample.Width == 640) ||
                             (sampleTheme == "Bitstream 98" && glassActive && sample.System == 2 && sample.App == 1.3 && sample.Width == 640) ||
                             (sampleTheme == "Groovamp" && sample.System == 2 && sample.App == 1 && sample.Width == 1100)))
                        {
                            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                                (int)ActualWidth, (int)ActualHeight, 96, 96, PixelFormats.Pbgra32);
                            bitmap.Render(this);
                            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                            using var output = File.Create(Path.Combine(destination,
                                $"appearance-{(requestGlass ? "glass-" : "")}{sampleTheme.Replace(" ", "-")}-{(int)sample.Width}-{sample.App:P0}.png"));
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

    void CaptureLibrary(string path)
    {
        var visual = (FrameworkElement)Content;
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)visual.ActualWidth, (int)visual.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        if (glassActive)
        {
            // Render the window tint, leaving alpha for the desktop material supplied by DWM.
            var tint = new DrawingVisual();
            using (var dc = tint.RenderOpen()) dc.DrawRectangle(Background, null, new Rect(visual.RenderSize));
            bitmap.Render(tint);
        }
        bitmap.Render(visual);
        var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        png.Save(stream);
    }

    void CheckLibraryScrollbars()
    {
        // Constrain the real grid so both tracks are needed, including the short
        // vertical thumb produced by a large library in a small viewport.
        Songs.MaxWidth = 420;
        Songs.MaxHeight = 220;
        try
        {
            UpdateLayout();
            var bars = VisualChildren<System.Windows.Controls.Primitives.ScrollBar>(Songs).Where(b => b.IsVisible).ToArray();
            foreach (var axis in new[] { Orientation.Vertical, Orientation.Horizontal })
            {
                var bar = bars.Single(b => b.Orientation == axis);
                if (bar.Template.FindName("PART_Track", bar) is not System.Windows.Controls.Primitives.Track { Thumb: { } thumb } track)
                    throw new IOException($"The grid did not use the theme scrollbar for {axis}.");
                double thickness = axis == Orientation.Vertical ? bar.ActualWidth : bar.ActualHeight;
                double expected = (double)FindResource("ScrollThickness");
                var bounds = thumb.TransformToVisual(track).TransformBounds(new Rect(thumb.RenderSize));
                double length = axis == Orientation.Vertical ? bounds.Height : bounds.Width;
                var area = new Rect(track.RenderSize);
                area.Inflate(1, 1); // allow for display scaling and layout rounding
                if (Math.Abs(thickness - expected) > 1 || length < 19 || !area.Contains(bounds))
                    throw new IOException($"{theme} {axis} scrollbar: bar={bar.RenderSize}, thumb={bounds}, expected thickness={expected}.");
            }
        }
        finally
        {
            Songs.ClearValue(MaxWidthProperty);
            Songs.ClearValue(MaxHeightProperty);
            UpdateLayout();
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
            UpdateLayout();
            foreach (double y in new[] { 4, Body.ActualHeight / 2, Body.ActualHeight - 4 })
            {
                var point = new Point(RailWidth.ActualWidth - RailSplitter.ActualWidth / 2, y);
                if (Body.InputHitTest(point) is not DependencyObject hit ||
                    (hit != RailSplitter && !RailSplitter.IsAncestorOf(hit)))
                    throw new IOException("Sources splitter did not span the full height of the pane.");
            }
            void PressSplitter(GridSplitter splitter, System.Windows.Input.Key key)
            {
                splitter.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                    System.Windows.PresentationSource.FromVisual(this), 0, key)
                    { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent });
                UpdateLayout();
            }
            double originalRailWidth = RailWidth.ActualWidth;
            PressSplitter(RailSplitter, System.Windows.Input.Key.Right);
            RailSplitter.RaiseEvent(new System.Windows.Controls.Primitives.DragCompletedEventArgs(0, 0, false));
            if (RailWidth.ActualWidth <= originalRailWidth ||
                !int.TryParse(vm.Store.Get("installation", "sidebarWidth"), out int savedRail) ||
                Math.Abs(RailWidth.ActualWidth - savedRail) > 1)
                throw new IOException("Sources splitter did not expand and save the pane width.");
            PressSplitter(RailSplitter, System.Windows.Input.Key.Enter);
            if (Math.Abs(RailWidth.ActualWidth - originalRailWidth) > 1)
                throw new IOException("Sources splitter did not restore its default width.");
            ToggleDetails(this, new RoutedEventArgs());
            UpdateLayout();
            double originalDetailsWidth = DetailsWidth.ActualWidth;
            InspectorView.QueueTab.IsChecked = true;
            UpdateLayout();
            if (!InspectorView.QueuePane.IsVisible || InspectorView.Details.IsVisible)
                throw new IOException("The queue tab did not replace track details.");
            InspectorView.LyricsTab.IsChecked = true;
            UpdateLayout();
            if (InspectorView.QueuePane.IsVisible || !InspectorView.LyricsTab.IsChecked.GetValueOrDefault())
                throw new IOException("The lyrics tab did not replace the queue.");
            InspectorView.DetailsTab.IsChecked = true;
            UpdateLayout();
            PressSplitter(DetailsSplitter, System.Windows.Input.Key.Left);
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
            var settings = CreateSettings();
            foreach(var name in new[]{"Ubuntu","Barlow","Atkinson Hyperlegible Next"})
            {
                settings.FontChoice.SelectedItem = settings.FontChoice.Items.Cast<KeyValuePair<string,string>>().Single(pair => pair.Value == name);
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
            var artistHeader=VisualChildren<System.Windows.Controls.Primitives.DataGridColumnHeader>(Songs)
                .First(h=>h.Column!=null && ColumnKey(h.Column)==nameof(Track.Artist));
            if (!Songs.CanUserReorderColumns || !artistHeader.Column.CanUserReorder ||
                new[]{"PART_LeftHeaderGripper","PART_RightHeaderGripper"}.Any(name=>
                    artistHeader.Template.FindName(name,artistHeader) is not System.Windows.Controls.Primitives.Thumb {Width:>=24}))
                throw new IOException("Column drag or the wide divider grips are missing.");
            var titleHeader=VisualChildren<System.Windows.Controls.Primitives.DataGridColumnHeader>(Songs)
                .First(h=>h.Column!=null && ColumnKey(h.Column)==nameof(Track.Title));
            var titleColumn=titleHeader.Column;
            var artistColumn=artistHeader.Column;
            double center=titleColumn.ActualWidth/2;
            if(ColumnDrop(titleHeader,center,new(center+9,5)).Target!=null ||
                ColumnDrop(titleHeader,center,new(center+10,5)).Target!=artistColumn ||
                ColumnDrop(artistHeader,40,new(30,5)).Target!=titleColumn ||
                ColumnKey(ColumnDrop(titleHeader,center,new(titleColumn.ActualWidth+artistColumn.ActualWidth+13,5)).Target!)!=nameof(Track.Album))
                throw new IOException("Column swaps should skip hidden columns and respond to short drags.");
            if(ColumnDrop(titleHeader,center,new(center+20,5),90).Target!=null ||
                ColumnDrop(artistHeader,40,new(20,5),90).Target!=null ||
                ColumnDrop(titleHeader,center,new(center+95,titleHeader.ActualHeight+1),90).Target!=null)
                throw new IOException("Returning a column or dropping outside the header should keep its original position.");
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
            foreach (var command in new[] { "File access settings…", "Choose import folder…" })
            {
                if (new[] { settings.FileAccess, settings.ImportFolder }.Single(m => Equals(m.CommandParameter, command)).Command != vm.Action ||
                    libraryMenu.Items.OfType<MenuItem>().Any(m => Equals(m.CommandParameter, command)))
                    throw new IOException($"{command} must use the library command from Settings only.");
            }
            if (!settings.Equalizer.Items.Cast<string>().SequenceEqual(ToneProfile.Modes.Append("Custom…")))
                throw new IOException("Settings did not expose all equalizer presets and the custom editor.");
            foreach (bool apply in new[] { true, false })
            {
                var edit = Dispatcher.InvokeAsync(() =>
                {
                    var editor = OwnedWindows.OfType<Window>().Single(w => w.Title == "Custom equalizer");
                    try
                    {
                        double bass = apply ? 1.5 : -1;
                        VisualChildren<Slider>(editor).First().Value = bass;
                        if (vm.EqMode != ToneProfile.Custom(bass, 0, 0))
                            throw new IOException("The custom equalizer did not preview the new gain.");
                    }
                    finally { editor.DialogResult = apply; }
                }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                if (apply) settings.Equalizer.SelectedItem = "Custom…";
                else settings.EditEq.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await edit;
                if (settings.EditEq.Visibility != Visibility.Visible || vm.EqMode != ToneProfile.Custom(1.5, 0, 0) ||
                    vm.Store.Get("installation", "customEq") != vm.EqMode)
                    throw new IOException("The custom equalizer did not retain its applied gains.");
            }
            settings.Equalizer.SelectedItem = "Auto";
            if (vm.EqMode != "Auto" || settings.EditEq.Visibility != Visibility.Collapsed)
                throw new IOException("The equalizer did not return to Auto.");
            static void ToggleSetting(CheckBox box, bool enabled)
            {
                box.IsChecked = enabled;
                box.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            }
            foreach (bool enabled in new[] { true, false })
            {
                ToggleSetting(settings.Visualizer, enabled);
                ToggleSetting(settings.Glass, enabled);
                ToggleSetting(settings.BoldText, enabled);
                settings.UpdateChoice.SelectedIndex = enabled ? 0 : 1;
                settings.SizeChoice.SelectedItem = enabled ? 115 : 100;
                settings.Meter.SelectedItem = enabled ? VisualizerStyles.Off : VisualizerStyles.Pixels;
                UpdateLayout();
                // Windows can deny the backdrop even with the preference on.
                bool translucent = Background.Opacity < 1;
                if (translucent != (LibraryPane.Background.Opacity < 1) ||
                    translucent != (Songs.AlternatingRowBackground.Opacity < 1) ||
                    (translucent && (!enabled || SystemParameters.HighContrast ||
                        Songs.Background is not SolidColorBrush { Color.A: 0 } ||
                        Songs.RowBackground is not SolidColorBrush { Color.A: 0 })))
                    throw new IOException("Library surfaces did not follow the active Windows backdrop.");
                if (Levels.IsVisible != enabled || (NowBars.Visibility == Visibility.Collapsed) != enabled ||
                    (FontWeight == FontWeights.Bold) != enabled || ((ScaleTransform)Shell.LayoutTransform).ScaleX != (enabled ? 1.15 : 1) ||
                    new[] { "boldText", "glass", "visualizer", "startupUpdates" }.Any(key =>
                        vm.Store.Get("installation", key) != (enabled ? "on" : "off")))
                    throw new IOException("Settings did not apply the playback, appearance and update preferences.");
            }
            Songs.SelectedIndex = 0;
            Songs.Focus();
            await vm.Run("Add to Queue");
            var selected = Songs.SelectedItem;
            vm.Store.Set("installation", "limeStyle", "traditional");
            foreach (var option in ThemeCatalog.All)
            {
                var name = option.Name;
                settings.ThemeChoice.SelectedItem = option;
                if (theme != name || !Equals(settings.ThemeChoice.SelectedValue, name) || vm.Store.Get("installation", "theme") != name)
                    throw new IOException("Settings failed to apply and save " + name);
                UpdateLayout();
                await Dispatcher.InvokeAsync(
                    () => { },
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle
                );
                if (name == "LimeWireframe" &&
                    (!IsVisible || headPlayer != null || LimeShell.IsVisible || !PlayerDeck.IsVisible || !DetailsButton.IsVisible))
                    throw new IOException("LimeWireframe must use the standard library layout and details controls.");
                if ((DownloadPlaylistButton.Content is System.Windows.Shapes.Path) != (name == "Bitstream 98" && !SystemParameters.HighContrast) ||
                    System.Windows.Automation.AutomationProperties.GetName(DownloadPlaylistButton) != "Download playlist" ||
                    !Equals(DownloadPlaylistButton.CommandParameter, "Download playlist"))
                    throw new IOException("Unexpected playlist download button for " + name);
                if (!ReferenceEquals(selected, Songs.SelectedItem))
                    throw new IOException("Theme lost the selected track.");
                if (name is not (ThemeCatalog.Clicktunes or ThemeCatalog.ClicktunesDark))
                {
                    var rim = name == "Bitstream 98" && !SystemParameters.HighContrast ? "Canvas" : "Line";
                    if (PlayerScreen.BorderBrush is not SolidColorBrush brush || brush.Color != ((SolidColorBrush)FindResource(rim)).Color)
                        throw new IOException($"Player border did not follow the {name} palette.");
                }
                if(Math.Abs(SpectrumColumn.ActualWidth-PlayerContent.ActualWidth/2)>1 ||
                    TrackDisplay.TranslatePoint(new Point(TrackDisplay.ActualWidth,0),PlayerContent).X >
                    SpectrumColumn.Offset+1)
                    throw new IOException("Now Playing text overlaps the spectrum.");
                await CheckMenuTheme(libraryMenu);
                await CheckMenuTheme((MenuItem)CastControls.Items[0]);
                if (name is ThemeCatalog.Clicktunes or "Groovamp") CheckLibraryScrollbars();
                if (NavigationStack.Children[0] is not Button { Content: "Up Next", IsVisible: true })
                    throw new IOException($"Up Next must be first in the sidebar in {name}.");
                if (Math.Abs(PlayerScreen.CornerRadius.TopLeft - PlayerScreen.ActualHeight / 2) > 1)
                    throw new IOException($"Non-pill player in {name}.");
                CaptureLibrary(Path.Combine(destination, name + ".png"));
                try
                {
                    ToggleSetting(settings.Glass, true);
                    UpdateLayout();
                    if (glassActive)
                    {
                        if (PlayerDeck.Background != Brushes.Transparent || Menus.Background != Brushes.Transparent)
                            throw new IOException("The glass player is obscured by an opaque header.");
                        if (new[] { TransportCapsule, PlayerScreen, VolumeCapsule }.Any(lens => !lens.GlassEnabled))
                            throw new IOException($"Unexpected glass controls for {name}.");
                        CaptureLibrary(Path.Combine(destination, $"Glass-{name}.png"));
                        if (name == "Bitstream 98")
                        {
                            if (NextTrack.Style != FindResource("GlassAmpKey") || VolumeBar.Style != FindResource("GlassAmpVolume") ||
                                SeekBar.Style != FindResource("GlassAmpSeek"))
                                throw new IOException("Bitstream glass retained the metal playback controls.");
                            var castItem = (MenuItem)CastControls.Items[0];
                            var glyph = (TextBlock)castItem.Header;
                            var glyphBounds = glyph.TransformToVisual(CastOutline).TransformBounds(new Rect(glyph.RenderSize));
                            var surface = (Border)castItem.Template.FindName("surface", castItem);
                            if (CastControls.ActualWidth - surface.Padding.Left - surface.Padding.Right < glyph.FontSize ||
                                glyphBounds.Width < glyph.FontSize - 1 || glyphBounds.Left < 0 ||
                                glyphBounds.Right > CastOutline.ActualWidth + 1)
                                throw new IOException($"Bitstream Cast glyph is clipped: {glyphBounds} within {CastOutline.RenderSize}.");
                            await CheckMenuTheme(castItem);
                        }
                    }
                }
                finally
                {
                    ToggleSetting(settings.Glass, false);
                    UpdateLayout();
                    if (glassActive || PlayerScreen.GlassEnabled || Background.Opacity != 1 || PlayerDeck.Background != FindResource("Deck"))
                        throw new IOException("The opaque player did not return after disabling glass.");
                    if (name == "Bitstream 98" && !SystemParameters.HighContrast &&
                        (NextTrack.Style != FindResource("MetalKey") || VolumeBar.Style != FindResource("MetalFader") ||
                        SeekBar.Style != FindResource("SeekFader") || CoverToggle.Width != 28))
                        throw new IOException("Bitstream did not restore the metal controls.");
                }
            }
            settings.FontChoice.SelectedValue = "ubuntu";
            settings.ThemeChoice.SelectedValue = "Bitstream 98";
            foreach (var family in new[] { Songs.FontFamily, libraryMenu.FontFamily, TrackDisplay.FontFamily })
            {
                if (!new Typeface(family,FontStyles.Normal,FontWeights.Normal,FontStretches.Normal)
                    .TryGetGlyphTypeface(out var glyphs) || !glyphs.FamilyNames.Values.Contains("Ubuntu"))
                    throw new IOException("The Ubuntu option did not load the bundled font.");
            }
            settings.FontChoice.SelectedValue = "theme";
            if (FontFamily.Source != (SystemParameters.HighContrast ? "Segoe UI" : "Tahoma") ||
                vm.Store.Get("installation","font") != "theme")
                throw new IOException("Selecting Theme font did not restore the theme font.");
            var lengthChoices = settings.GeneratedLength;
            int savedLength=vm.Store.GeneratedTrackCount;
            if (!lengthChoices.Items.Cast<int>().SequenceEqual(new[] {25,50,75,100}) ||
                !Equals(lengthChoices.SelectedItem,savedLength))
                throw new IOException("Generated length choices do not reflect the saved preference.");
            try
            {
                foreach (int count in lengthChoices.Items)
                {
                    lengthChoices.SelectedItem = count;
                    if (vm.Store.GeneratedTrackCount != count || !Equals(lengthChoices.SelectedItem, count))
                        throw new IOException("Choosing a generated length did not save and select it.");
                }
            }
            finally { lengthChoices.SelectedItem = savedLength; settings.Close(); }
            var selectedTrack = (Mixamp.Core.Track)selected;
            await ExerciseEditor(selectedTrack, destination);
            await vm.Run("Radio");
            await vm.PlayRadio(vm.Stations.First(s => s.Kind == "station"), []);
            UpdateLayout();
            if (ImportMusicButton.IsVisible || !QueueBack.IsVisible || !Songs.IsVisible || Songs.Items.Count != savedLength || !ReferenceEquals(vm.Rows,vm.Queue))
                throw new IOException("Starting a station did not open the live queue.");
            var originalQueue = vm.Queue.ToArray();
            var originalTrack = vm.Current;
            var originalIndex = vm.PlayingQueueIndex;
            // Exercise the live seek binding, pause icon and credits, not only the idle player.
            glassEnabled = true;
            ApplyCaption();
            if (glassActive && vm.Seekable)
            {
                long position = vm.Position;
                vm.Seek(vm.Minimum + (vm.Maximum - vm.Minimum) / 3);
                TimeDisplay.GetBindingExpression(TextBlock.TextProperty)?.UpdateTarget();
                await Dispatcher.InvokeAsync(() => UpdateLayout(), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                if (SeekBar.Value != vm.Position || !SeekBar.IsEnabled)
                    throw new IOException("The Bitstream glass slider lost its playback binding.");
                CaptureLibrary(Path.Combine(destination, "Bitstream-playing.png"));
                Apply(ThemeCatalog.Clicktunes);
                UpdateLayout();
                CaptureLibrary(Path.Combine(destination, "Clicktunes-playing.png"));
                ToggleAlbum(this, new RoutedEventArgs());
                UpdateLayout();
                if (!PlayerScreen.Expanded || PlayerScreen.CornerRadius.TopLeft != 22)
                    throw new IOException("The expanded player did not switch to rounded panel corners.");
                CaptureLibrary(Path.Combine(destination, "Clicktunes-expanded.png"));
                ToggleAlbum(this, new RoutedEventArgs());
                UpdateLayout();
                if (PlayerScreen.Expanded || Math.Abs(PlayerScreen.CornerRadius.TopLeft - PlayerScreen.ActualHeight / 2) > 1)
                    throw new IOException("The collapsed player did not return to its pill shape.");
                Apply("Bitstream 98");
                vm.Seek(position);
            }
            glassEnabled = false;
            ApplyCaption();
            void SpaceFrom(Control control, bool expectedPlaying)
            {
                if (originalTrack == null || vm.Playing == expectedPlaying)
                    throw new IOException($"Unexpected playback state before Space on {control.Name}.");
                control.Focus();
                var key=new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(this),0,System.Windows.Input.Key.Space)
                    { RoutedEvent=System.Windows.Input.Keyboard.PreviewKeyDownEvent };
                control.RaiseEvent(key);
                if (!key.Handled || vm.Playing != expectedPlaying ||
                    !ReferenceEquals(vm.Current,originalTrack) || vm.PlayingQueueIndex != originalIndex)
                    throw new IOException($"Space on {control.Name} did not toggle the current track. Handled={key.Handled}, playing={vm.Playing}, index={vm.PlayingQueueIndex}.");
            }
            ToggleDetails(this,new RoutedEventArgs());
            UpdateLayout();
            SpaceFrom(InspectorView.DetailsTab,false);
            InspectorView.QueueTab.IsChecked=true;
            UpdateLayout();
            InspectorView.QueueRows.SelectedIndex=(originalIndex+1)%originalQueue.Length;
            SpaceFrom(InspectorView.QueueRows,true);
            InspectorView.DetailsTab.IsChecked=true;
            CloseInspector();
            await CheckTrackHeaderSorting();
            if(!ReferenceEquals(vm.Current,originalTrack) || vm.PlayingQueueIndex!=originalIndex ||
               !vm.Queue.SequenceEqual(originalQueue))
                throw new IOException("Sorting the radio view changed playback or queue order.");
            var wasPlaying = vm.Playing;
            var originalShuffle = vm.IsShuffleEnabled;
            var shuffleButton = TransportKeys.Children.OfType<System.Windows.Controls.Primitives.ToggleButton>()
                .Single(button => Equals(button.CommandParameter, "Shuffle"));
            if (!shuffleButton.IsVisible || TransportKeys.Children.IndexOf(shuffleButton) != TransportKeys.Children.IndexOf(NextTrack) + 1)
                throw new IOException("Shuffle is not visible immediately after Next.");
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

    async Task ExerciseEditor(Mixamp.Core.Track track, string destination)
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
                    var listener = new Store(Path.Combine(destination, "listener-" + Guid.NewGuid().ToString("N")), useCatalog:false);
                    listener.ConfigureRangeFolders(vm.Scope, vm.MatchRoots, owned:true);
                    if (track.FilePath.StartsWith("/demo/", StringComparison.Ordinal))
                    {
                        // The standard mock reports a virtual path, not its physical temp folder.
                        var music = Directory.CreateDirectory(Path.Combine(destination, "music-" + Guid.NewGuid().ToString("N")));
                        var mapping = new Mapping("/demo", music.FullName);
                        mapping.Save(vm.Store, vm.Scope);
                        mapping.Save(listener, vm.Scope);
                    }
                    save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(70));
                    while (!save.IsEnabled)
                        await Task.Delay(50, timeout.Token);
                    if (listener.ReadCue(vm.Scope, track) != new Cue(42000, 248000))
                        throw new IOException("Song Info did not share the playback range.");
                    File.WriteAllText(Path.Combine(destination, "shared-track.txt"), track.Id);
                    tabs.SelectedIndex = 0;
                    editor.UpdateLayout();
                    var title = VisualChildren<TextBox>(editor)
                        .Single(b =>
                            System.Windows.Automation.AutomationProperties.GetName(b) == "Title"
                        );
                    title.Text = "Demo · verified title";
                    save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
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
