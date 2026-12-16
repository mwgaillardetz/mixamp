using System.Windows.Input;

namespace Mixamp;

static class Dialogs
{
    // File setup can be launched from the modal Settings window. Keep each prompt above it.
    internal static Window Owner => Application.Current.MainWindow.OwnedWindows.OfType<Window>()
        .FirstOrDefault(window => window.IsVisible && window is SettingsWindow or FixMatchWindow) ?? Application.Current.MainWindow;

    public static Window Window(string title, FrameworkElement body, double width = 440)
    {
        var w = new Window
        {
            Title = title,
            Owner = Owner,
            Width = width,
            MaxHeight = SystemParameters.WorkArea.Height * .9,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = body,
            ShowInTaskbar = false,
        };
        w.FontFamily = w.Owner.FontFamily;
        w.FontWeight = w.Owner.FontWeight;
        w.PreviewKeyDown += (s, e) =>
        {
            if (e.Key == Key.Escape)
                w.Close();
        };
        return w;
    }

    public static int Choose(string title,string[] labels) => ChooseConnection(title,labels,null).Index;

    public static (int Index,bool Remote) ChooseConnection(string title,string[] labels,bool?[]? routes,string? message=null)
    {
        if (labels.Length == 0)
            throw new IOException("No " + title.ToLowerInvariant() + " available.");
        var panel = new StackPanel { Margin = new Thickness(16) };
        var list = new ListBox
        {
            ItemsSource = labels,
            SelectedIndex = 0,
            MaxHeight = 350,
            MinHeight = 72,
        };
        if(!string.IsNullOrEmpty(message))
            panel.Children.Add(new TextBlock {Text=message,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,8)});
        panel.Children.Add(list);
        CheckBox? remote=null;
        if(routes!=null)
        {
            remote=new CheckBox {Content="Remote only",Margin=new Thickness(0,8,0,0)};
            panel.Children.Add(remote);
            void UpdateRoute()
            {
                bool? route=list.SelectedIndex<0 ? null : routes[list.SelectedIndex];
                remote.Visibility=route.HasValue?Visibility.Visible:Visibility.Collapsed;
                remote.IsChecked=route==true;
            }
            list.SelectionChanged+=(_,_)=>UpdateRoute();
            UpdateRoute();
        }
        var ok = new Button
        {
            Content = "Choose",
            IsDefault = true,
            Margin = new Thickness(0, 12, 0, 0),
        };
        panel.Children.Add(ok);
        var w = Window(title, panel);
        ok.Click += (s, e) => w.DialogResult = true;
        list.MouseDoubleClick += (s, e) => w.DialogResult = true;
        if (w.ShowDialog() != true)
            throw new OperationCanceledException();
        return (list.SelectedIndex,remote?.IsChecked==true);
    }

    public static bool Review(string title, string summary, IEnumerable<string> entries, string? action)
    {
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0,0,0,10) });
        panel.Children.Add(new ListBox { ItemsSource = entries.ToArray(), MaxHeight = 330, MinHeight = 80 });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,12,0,0) };
        panel.Children.Add(buttons);
        var window = Window(title, panel, 740);
        var cancel = new Button { Content = action == null ? "Close" : "Cancel", IsCancel = true,
            MinWidth = 82, Margin = new Thickness(4) };
        buttons.Children.Add(cancel);
        if (action != null)
        {
            var commit = new Button { Content = action, Padding = new Thickness(12,4,12,4), Margin = new Thickness(4) };
            commit.Click += (_, _) => window.DialogResult = true;
            buttons.Children.Add(commit);
        }
        return window.ShowDialog() == true;
    }

    public static string HomePin() => Password("Enter your Plex Home PIN",4);

    public static string Password(string title,int maxLength=0)
    {
        var panel = new StackPanel { Margin = new Thickness(16) };
        var pin = new PasswordBox { MaxLength = maxLength };
        var ok = new Button { Content = "Continue", IsDefault = true };
        panel.Children.Add(pin);
        panel.Children.Add(ok);
        var window = Window(title, panel);
        ok.Click += (_, _) => window.DialogResult = true;
        window.Loaded += (_, _) => pin.Focus();
        if (window.ShowDialog() != true) throw new OperationCanceledException();
        return pin.Password;
    }

    public static string Input(string title, string current = "")
    {
        var p = new StackPanel { Margin = new Thickness(16) };
        var box = new TextBox { Text = current };
        var ok = new Button
        {
            Content = "Continue",
            IsDefault = true,
            Margin = new Thickness(0, 12, 0, 0),
        };
        p.Children.Add(box);
        p.Children.Add(ok);
        var w = Window(title, p);
        ok.Click += (s, e) => w.DialogResult = true;
        w.Loaded += (s, e) =>
        {
            box.Focus();
            box.SelectAll();
        };
        if (w.ShowDialog() != true)
            throw new OperationCanceledException();
        return box.Text.Trim();
    }
}
