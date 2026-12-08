using NAudio.CoreAudioApi;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Threading;

namespace Mixamp;

public sealed class Visualizer : FrameworkElement
{
    static readonly Brush[] SpectrumColors =
        [Brushes.LightGreen, Brushes.GreenYellow, Brushes.Gold, Brushes.Coral, Brushes.Plum, Brushes.LightSkyBlue];
    public bool Multicolor { get; set; }
    readonly float[] peaks = new float[48];
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    MMDevice? device;
    AudioSessionControl? session;
    DateTime nextLookup;
    PlaybackSpectrum? spectrum;
    readonly float[] bands = new float[PlaybackSpectrum.BandCount];
    readonly float[] waveform = new float[PlaybackSpectrum.WavePoints];
    int head;
    public string MeterStyle { get; set; } = VisualizerStyles.Pixels;
    public bool BottomAligned { get; set; }

    public Visualizer()
    {
        timer.Tick += (_, _) => Sample();
        IsVisibleChanged += (_, _) => UpdateActivity();
        DataContextChanged += (_, args) =>
        {
            if (args.OldValue is Session previous) previous.PropertyChanged -= PlaybackChanged;
            if (args.NewValue is Session current) current.PropertyChanged += PlaybackChanged;
            UpdateActivity();
        };
    }

    void PlaybackChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Session.Playing)) UpdateActivity();
    }

    void UpdateActivity()
    {
        if (IsVisible && DataContext is Session { Playing: true })
        {
            if (BottomAligned) spectrum ??= new PlaybackSpectrum();
            timer.Start();
        }
        else
        {
            timer.Stop();
            spectrum?.Dispose();
            spectrum = null;
            Array.Clear(bands);
            Array.Clear(waveform);
            Release();
            Array.Clear(peaks);
            nextLookup = DateTime.MinValue;
            InvalidateVisual();
        }
    }

    void Release()
    {
        session?.Dispose();
        session = null;
        device?.Dispose();
        device = null;
    }

    void Sample()
    {
        if (DataContext is not Session { Playing: true })
        {
            if (device != null) Release();
            return;
        }
        if (spectrum != null)
        {
            spectrum.Read(bands, waveform);
            InvalidateVisual();
            return;
        }
        float level = 0;
        try
        {
            if (session == null && DateTime.UtcNow >= nextLookup)
            {
                nextLookup = DateTime.UtcNow.AddSeconds(2);
                Release();
                using var devices = new MMDeviceEnumerator();
                device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                var sessions = device.AudioSessionManager.Sessions;
                for (int i = 0; i < sessions.Count; i++)
                {
                    var candidate = sessions[i];
                    if (candidate.GetProcessID == Environment.ProcessId &&
                        candidate.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive)
                    {
                        session = candidate;
                        break;
                    }
                    candidate.Dispose();
                }
            }
            if (session != null)
            {
                if (session.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive)
                    level = session.AudioMeterInformation.MasterPeakValue;
                else Release();
            }
        }
        catch (COMException) { Release(); }
        peaks[head] = Math.Clamp(level, 0, 1);
        head = (head + 1) % peaks.Length;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!timer.IsEnabled || ActualWidth <= 0 || ActualHeight <= 0) return;
        var ink = (Brush)FindResource("Accent");
        if (BottomAligned && MeterStyle == VisualizerStyles.Wave)
        {
            var trace = new StreamGeometry();
            using (var path = trace.Open())
            {
                for (int i = 0; i < waveform.Length; i++)
                {
                    var point = new Point(i * ActualWidth / (waveform.Length - 1),
                        ActualHeight * (.5 - .46 * Math.Clamp(waveform[i] * 2, -1, 1)));
                    if (i == 0) path.BeginFigure(point, false, false);
                    else path.LineTo(point, true, true);
                }
            }
            dc.DrawGeometry(null, new Pen(ink, 1.75) { LineJoin = PenLineJoin.Round }, trace);
        }
        else DrawBands(dc, ink, new Rect(RenderSize), BottomAligned ? MeterStyle : VisualizerStyles.Mirror);
    }

    void DrawBands(DrawingContext dc, Brush ink, Rect bounds, string style)
    {
        const int levels = 8;
        bool mirror = style == VisualizerStyles.Mirror;
        bool dots = style == VisualizerStyles.Dots;
        // Match the Mac's narrow columns instead of stretching 24 blocks across the player.
        int count = BottomAligned ? Math.Clamp((int)(bounds.Width / 4), 2, bands.Length) : peaks.Length;
        var dpi = VisualTreeHelper.GetDpi(this);
        double slot = bounds.Width / count;
        double step = bounds.Height / (mirror ? levels * 2 : levels);
        for (int level = 0; level < levels; level++)
        {
            dc.PushOpacity(.54 + .42 * (level + 1) / levels);
            double y = (mirror ? bounds.Top + bounds.Height / 2 : bounds.Bottom) - (level + 1) * step;
            for (int i = 0; i < count; i++)
            {
                double position = i * (bands.Length - 1.0) / (count - 1);
                int band = (int)position;
                double amplitude = BottomAligned
                    ? bands[band] + (bands[Math.Min(band + 1, bands.Length - 1)] - bands[band]) * (position - band)
                    : Math.Sqrt(peaks[(head + i) % count]);
                if (Math.Round(amplitude * levels) <= level) continue;
                double x = bounds.Left + i * slot;
                if (Multicolor) ink = SpectrumColors[i * SpectrumColors.Length / count];
                if (dots)
                {
                    double radius = Math.Min(slot, step) * .35;
                    dc.DrawEllipse(ink, null, new Point(x + slot / 2, y + step / 2), radius, radius);
                    continue;
                }
                double left = Math.Round(x * dpi.DpiScaleX) / dpi.DpiScaleX;
                double top = Math.Round(y * dpi.DpiScaleY) / dpi.DpiScaleY;
                double width = Math.Max(1 / dpi.DpiScaleX, Math.Round((x + slot * .78) * dpi.DpiScaleX) / dpi.DpiScaleX - left);
                double height = Math.Max(1 / dpi.DpiScaleY, Math.Round(step * .8 * dpi.DpiScaleY) / dpi.DpiScaleY);
                var block = new Rect(left, top, width, height);
                dc.DrawRectangle(ink, null, block);
                if (mirror)
                {
                    block.Y = bounds.Top + bounds.Bottom - block.Bottom;
                    dc.DrawRectangle(ink, null, block);
                }
            }
            dc.Pop();
        }
    }
}
