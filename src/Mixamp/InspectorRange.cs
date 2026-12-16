using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Input;

namespace Mixamp;

public partial class TrackInspector
{
    Cue saved = new();
    bool updatingRange;

    async Task LoadRange(Track item, CancellationToken ct)
    {
        try
        {
            var cue = await vm.ReadCue(scope, item, ct);
            if (!Current(ct)) return;
            cue.Validate(item.Duration);
            saved = cue;
            SetRange(item.Duration, cue);
            PlaybackSection.Visibility = Visibility.Visible;
        }
        catch (Exception ex) { if (Current(ct)) Message.Text = Session.Message(ex); }
    }

    void SetRange(long duration, Cue cue)
    {
        updatingRange = true;
        Start.Maximum = End.Maximum = duration;
        Start.Value = cue.Start ?? 0;
        End.Value = cue.End ?? duration;
        updatingRange = false;
        PaintRange();
    }

    void RangeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (updatingRange || PlaybackSection.Visibility != Visibility.Visible) return;
        updatingRange = true;
        if (sender == Start) Start.Value = Math.Min(Math.Round(e.NewValue), End.Value - 1);
        else End.Value = Math.Max(Math.Round(e.NewValue), Start.Value + 1);
        updatingRange = false;
        PaintRange();
    }

    void RangeKey(object sender, KeyEventArgs e)
    {
        if (sender is not Slider slider || Keyboard.Modifiers != ModifierKeys.Shift ||
            e.Key is not (Key.Left or Key.Right or Key.Down or Key.Up)) return;
        e.Handled = true;
        slider.Value += e.Key is Key.Left or Key.Down ? -100 : 100;
    }

    static string Stamp(long ms) => Cue.Format(ms) + (ms % 1000 == 0 ? "" : $".{ms % 1000:000}");

    void PaintRange()
    {
        From.Text = Stamp((long)Start.Value);
        Until.Text = Stamp((long)End.Value);
        Start.ToolTip = "Start: " + From.Text;
        End.ToolTip = "Stop: " + Until.Text;
        AutomationProperties.SetHelpText(Start, From.Text);
        AutomationProperties.SetHelpText(End, Until.Text);
        Save.IsEnabled = Start.Value != (saved.Start ?? 0) || End.Value != (saved.End ?? (long)End.Maximum);
        Reset.IsEnabled = Start.Value != 0 || End.Value != End.Maximum;
        PaintRail();
    }

    void RailSizeChanged(object sender, SizeChangedEventArgs e) => PaintRail();

    void PaintRail()
    {
        // Each handle reserves the other handle's width, even for a one-millisecond clip.
        double inset = Start.Margin.Right;
        double scale = Math.Max(0, Rail.ActualWidth - 2 * inset) / Start.Maximum;
        Interval.Margin = new Thickness(inset / 2 + Start.Value * scale, 0,
            inset / 2 + (End.Maximum - End.Value) * scale, 0);
    }

    void ResetRange(object sender, RoutedEventArgs e)
    {
        SetRange((long)End.Maximum, new Cue());
        if (Save.IsEnabled) Save.Focus();
        else Start.Focus();
    }

    async void SaveRange(object sender, RoutedEventArgs e)
    {
        if (track == null || request == null || api == null) return;
        var item = track;
        var ct = request.Token;
        PlaybackSection.IsEnabled = false;
        try
        {
            var cue = new Cue(Start.Value == 0 ? null : (long)Start.Value,
                End.Value == item.Duration ? null : (long)End.Value);
            cue.Validate(item.Duration);
            var before = await vm.ReadCue(scope, item, ct);
            if (!Current(ct)) return;
            if (before != saved)
            {
                saved = before;
                SetRange(item.Duration, saved);
                Message.Text = "The playback range changed. Review it before saving.";
                return;
            }
            if (before != cue)
            {
                var id = vm.Store.Remember(scope, Guid.NewGuid().ToString(), "Edit playback range",
                    new(item, "Cue", "", "", JsonSerializer.Serialize(before), JsonSerializer.Serialize(cue)));
                try { vm.Store.SaveCue(scope, item, cue); }
                catch { vm.Store.Forget(scope, id); throw; }
            }
            saved = cue;
            PaintRange();
            Message.Text = vm.DownloadedIds.Contains(item.Id) ? "Download again to update the offline range." : "";
            vm.Status = "Playback range saved.";
        }
        catch (Exception ex) { if (Current(ct)) Message.Text = Session.Message(ex); }
        finally { if (Current(ct)) PlaybackSection.IsEnabled = true; }
    }
}
