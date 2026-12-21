using System.Windows.Automation;
using System.Windows.Data;
using System.Windows.Media;

namespace Mixamp;

public partial class SettingsWindow : Window
{
    internal SettingsWindow(MainWindow owner)
    {
        InitializeComponent();
        Owner = owner;
        // Use the same dynamic palette and button styles, including live theme and contrast changes.
        Resources.MergedDictionaries.Add(owner.Resources);
        SetBinding(FontFamilyProperty, new Binding(nameof(FontFamily)) { Source = owner });
        SetBinding(FontWeightProperty, new Binding(nameof(FontWeight)) { Source = owner });
        Width = Math.Min(Math.Max(560, owner.FontSize * 40), SystemParameters.WorkArea.Width * .95);
        Height = Math.Min(780, SystemParameters.WorkArea.Height * .9);
        Loaded += (_, _) => ThemeChoice.Focus();
    }

    internal void ConfigurePlayback(Session vm)
    {
        ConfigureAssistant(vm);
        const string custom = "Custom…";
        void Refresh()
        {
            bool active = vm.EqMode.StartsWith("Custom|", StringComparison.Ordinal);
            Equalizer.SelectedItem = active ? custom : vm.EqMode;
            EditEq.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        }
        Equalizer.ItemsSource = ToneProfile.Modes.Append(custom).ToArray();
        Refresh();
        Equalizer.SelectionChanged += (_, _) =>
        {
            if (Equalizer.SelectedItem is not string mode) return;
            if (mode == custom)
            {
                Equalizer.IsDropDownOpen = false;
                EditCustomEq(vm);
            }
            else if (mode != vm.EqMode) vm.EqMode = mode;
            Refresh();
        };
        EditEq.Click += (_, _) => EditCustomEq(vm);
    }

    void ConfigureAssistant(Session vm)
    {
        AssistantUrl.Text = vm.AssistantUrl;
        void Refresh()
        {
            SaveAssistant.Content = vm.AssistantEnabled ? "Save changes" : "Save and enable";
            ForgetAssistant.IsEnabled = vm.HasAssistantLogin;
            AssistantHint.Text = vm.AssistantEnabled
                ? "Enabled. Leave the token blank to keep it for this server."
                : vm.HasAssistantLogin ? "Couldn’t read saved settings. Enter the URL and token again." : "Disabled";
        }
        Refresh();
        AssistantUrl.TextChanged += (_, _) =>
        {
            AssistantToken.Clear();
            AssistantHint.Text = "Enter a token for this server, then save.";
        };
        AssistantToken.PasswordChanged += (_, _) => AssistantHint.Text = "Save to apply changes.";
        async void Connect(object sender, RoutedEventArgs e)
        {
            bool save = sender == SaveAssistant;
            AssistantUrl.IsEnabled = AssistantToken.IsEnabled = TestAssistant.IsEnabled =
                SaveAssistant.IsEnabled = ForgetAssistant.IsEnabled = false;
            AssistantHint.Text = "Checking connection…";
            try
            {
                var login = vm.AssistantCredentials(AssistantUrl.Text.Trim(), AssistantToken.Password.Trim());
                var count = await CastSession.TestAssistant(login.Url, login.Token);
                if (!IsVisible) return;
                if (save)
                {
                    vm.SaveAssistantLogin(login);
                    AssistantToken.Clear();
                    Refresh();
                }
                AssistantHint.Text = (save ? "Enabled. " : "Connection successful. ") +
                    (count == 1 ? "1 player found." : $"{count} players found.");
            }
            catch (UnauthorizedAccessException) { AssistantHint.Text = "Music Assistant rejected the token. Create a new one and try again."; }
            catch (Exception ex) { AssistantHint.Text = Session.Message(ex); }
            finally
            {
                AssistantUrl.IsEnabled = AssistantToken.IsEnabled = TestAssistant.IsEnabled = SaveAssistant.IsEnabled = true;
                ForgetAssistant.IsEnabled = vm.HasAssistantLogin;
            }
        }
        TestAssistant.Click += Connect;
        SaveAssistant.Click += Connect;
        ForgetAssistant.Click += (_, _) =>
        {
            try
            {
                vm.SaveAssistantLogin(null);
                AssistantUrl.Clear();
                AssistantToken.Clear();
                Refresh();
            }
            catch (Exception ex) { AssistantHint.Text = Session.Message(ex); }
        };
    }

    void EditCustomEq(Session vm)
    {
        var current = vm.EqMode;
        bool custom = current.StartsWith("Custom|", StringComparison.Ordinal);
        var preset = ToneProfile.Choose(custom ? current : vm.Store.Get("installation", "customEq") ?? "Flat", "");
        var panel = new StackPanel { Margin = new Thickness(20) };
        double[] values = [preset.Low, preset.Mid, preset.High];
        string[] names = ["Bass · 120 Hz", "Midrange · 1 kHz", "Treble · 6.5 kHz"];
        string Mode() => ToneProfile.Custom(values[0], values[1], values[2]);
        for (int i = 0; i < values.Length; i++)
        {
            int band = i;
            var label = new TextBlock();
            void Label() => label.Text = $"{names[band]}    {values[band]:+0.0;-0.0;0} dB";
            Label();
            panel.Children.Add(label);
            var slider = new Slider
            {
                Minimum = -6, Maximum = 6, TickFrequency = .5, SmallChange = .5, IsSnapToTickEnabled = true,
                Value = values[i], Margin = new Thickness(0, 4, 0, 8), Height = 22, Style = (Style)FindResource("PlayerFader")
            };
            AutomationProperties.SetName(slider, names[i] + " (dB)");
            slider.ValueChanged += (_, _) =>
            {
                values[band] = slider.Value;
                Label();
                vm.PreviewEq(Mode());
            };
            panel.Children.Add(slider);
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var key = (Style)FindResource("Key");
        buttons.Children.Add(new Button { Content = "Cancel", Style = key, IsCancel = true, MinWidth = 80 });
        var save = new Button { Content = "Apply", Style = key, IsDefault = true, MinWidth = 80 };
        buttons.Children.Add(save);
        panel.Children.Add(buttons);
        var editor = Dialogs.Window("Custom equalizer", new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        editor.Resources.MergedDictionaries.Add(Owner.Resources);
        editor.SetResourceReference(BackgroundProperty, "Paper");
        editor.SetResourceReference(ForegroundProperty, "Ink");
        editor.FontSize = FontSize;
        editor.Loaded += (_, _) => panel.Children.OfType<Slider>().First().Focus();
        save.Click += (_, _) => editor.DialogResult = true;
        vm.PreviewEq(Mode());
        if (editor.ShowDialog() == true)
        {
            vm.EqMode = Mode();
            vm.Store.Set("installation", "customEq", vm.EqMode);
        }
        else vm.PreviewEq(current);
    }
}

public partial class MainWindow
{
    static readonly int[] TextSizes = [85, 100, 115, 130];
    int TextSizePercent => int.TryParse(vm.Store.Get("installation", "textSize"), out int size) && TextSizes.Contains(size)
        ? size : 100;

    void SetTextSize(int size) => Shell.LayoutTransform = new ScaleTransform(size / 100d, size / 100d);

    void DisplayVisualizer(bool enabled) => VisualizerPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;

    void SetMeter(string style)
    {
        DisplayMeter(style);
        vm.Store.Set("installation", "nowPlayingVisualizer", style);
    }

    void DisplayMeter(string style)
    {
        NowBars.MeterStyle = LimeBars.MeterStyle = style;
        LimeBars.Visibility = style == VisualizerStyles.Off ? Visibility.Collapsed : Visibility.Visible;
        DisplayLimeView();
        RefreshLimeControls();
        NowBars.Visibility = style == VisualizerStyles.Off || LimeShell.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        SpectrumColumn.Width = new GridLength(style == VisualizerStyles.Off && theme == "Bitstream 98" && !SystemParameters.HighContrast ? 0 : 1, GridUnitType.Star);
        NowBars.InvalidateVisual();
    }

    void ShowSettings() => CreateSettings().ShowDialog();

    SettingsWindow CreateSettings()
    {
        var dialog = new SettingsWindow(this);
        void Save(string key, string value) => vm.Store.Set("installation", key, value);
        void Toggle(CheckBox box, string key, Action<bool> apply)
        {
            box.IsChecked = vm.Store.Get("installation", key) == "on";
            box.Click += (_, _) =>
            {
                bool enabled = box.IsChecked == true;
                Save(key, enabled ? "on" : "off");
                apply(enabled);
            };
        }
        void ShowAccent() => dialog.AccentChoice.Visibility = theme is ThemeCatalog.Clicktunes or ThemeCatalog.ClicktunesDark
            ? Visibility.Visible : Visibility.Collapsed;
        dialog.ThemeChoice.ItemsSource = ThemeCatalog.All;
        dialog.ThemeChoice.SelectedValue = theme;
        dialog.ThemeChoice.SelectionChanged += (_, _) =>
        {
            if (dialog.ThemeChoice.SelectedItem is not PlayerTheme selected) return;
            Apply(selected.Name);
            ShowAccent();
        };
        ShowAccent();
        dialog.AccentChoice.ItemsSource = ThemeCatalog.ClicktunesAccents;
        dialog.AccentChoice.SelectedItem = clicktunesAccent;
        dialog.AccentChoice.SelectionChanged += (_, _) =>
        {
            if (dialog.AccentChoice.SelectedItem is not SelectionAccent accent) return;
            clicktunesAccent = accent;
            Save("clicktunesAccent", accent.Name);
            Apply(theme);
        };
        var fonts = new Dictionary<string, string>
        {
            ["system"] = "System (Segoe UI)",
            ["ubuntu"] = "Ubuntu", ["barlow"] = "Barlow", ["atkinson"] = "Atkinson Hyperlegible Next", ["theme"] = "Theme font"
        };
        dialog.FontChoice.ItemsSource = fonts;
        dialog.FontChoice.SelectedValue = fonts.ContainsKey(fontKey) ? fontKey : "system";
        dialog.FontChoice.SelectionChanged += (_, _) =>
        {
            if (dialog.FontChoice.SelectedValue is not string key) return;
            fontKey = key;
            Save("font", key);
            ApplyFont();
        };
        void SizeDialogText(int size) => dialog.FontSize = FontSize * size / 100d;
        dialog.SizeChoice.ItemsSource = TextSizes;
        dialog.SizeChoice.SelectedItem = TextSizePercent;
        SizeDialogText(TextSizePercent);
        dialog.SizeChoice.SelectionChanged += (_, _) =>
        {
            if (dialog.SizeChoice.SelectedItem is not int size) return;
            SetTextSize(size);
            SizeDialogText(size);
            Save("textSize", size.ToString());
        };
        Toggle(dialog.BoldText, "boldText", value => FontWeight = value ? FontWeights.Bold : FontWeights.Normal);
        Toggle(dialog.Glass, "glass", value => { glassEnabled = value; ApplyCaption(); });
        Toggle(dialog.Visualizer, "visualizer", DisplayVisualizer);
        dialog.Meter.ItemsSource = VisualizerStyles.All;
        dialog.Meter.SelectedItem = NowBars.MeterStyle;
        dialog.Meter.SelectionChanged += (_, _) =>
        {
            if (dialog.Meter.SelectedItem is string style) SetMeter(style);
        };
        dialog.ConfigurePlayback(vm);
        dialog.GeneratedLength.ItemsSource = new[] { 25, 50, 75, 100 };
        dialog.GeneratedLength.SelectedItem = vm.Store.GeneratedTrackCount;
        dialog.GeneratedLength.SelectionChanged += (_, _) =>
        {
            if (dialog.GeneratedLength.SelectedItem is int count) vm.Store.GeneratedTrackCount = count;
        };
        dialog.FileAccess.Command = dialog.ImportFolder.Command = vm.Action;
        dialog.LibraryHint.Text = vm.Api == null
            ? "Connect to a Plex library to set up file access and imports."
            : "Choose which folders Mixamp can use for your Plex library.";
        void ShowStatus(object sender, RoutedEventArgs e) =>
            dialog.LibraryHint.SetBinding(TextBlock.TextProperty, new Binding(nameof(vm.Status)) { Source = vm });
        dialog.FileAccess.Click += ShowStatus;
        dialog.ImportFolder.Click += ShowStatus;
        dialog.UpdateChoice.ItemsSource = new[] { "Check on startup", "Check manually only" };
        dialog.UpdateChoice.SelectedIndex = vm.Store.Get("installation", "startupUpdates") == "on" ? 0 : 1;
        dialog.UpdateChoice.SelectionChanged += (_, _) => Save("startupUpdates", dialog.UpdateChoice.SelectedIndex == 0 ? "on" : "off");
        return dialog;
    }
}
