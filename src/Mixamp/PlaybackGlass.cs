using System.Windows;
using System.Windows.Media;

namespace Mixamp;

public enum PlaybackLensKind
{
    Transport,
    Display,
    Volume
}

/// <summary>
/// Draws the material as a small number of static layers, before its live controls.
/// No bitmap effects are applied to text, artwork, sliders, or buttons.
/// </summary>
public sealed class PlaybackGlassBorder : Border
{
    Brush? core;
    Brush? reflection;
    Brush? rim;
    Brush? innerEdge;
    Brush? lcd;
    Pen? rimPen;
    Pen? innerPen;
    Color ampTint;
    static readonly Brush[] DepthBands = { Depth(14), Depth(11), Depth(8) };

    public PlaybackLensKind LensKind { get; set; }
    public bool GlassEnabled { get; private set; }
    public bool AmpGlassMode { get; private set; }
    public bool Expanded
    {
        get => expanded;
        set
        {
            if (expanded == value) return;
            expanded = value;
            InvalidateVisual();
        }
    }
    bool expanded;

    public void SetGlass(bool enabled, Color color, Brush? lcdBrush = null, bool ampGlass = false)
    {
        GlassEnabled = enabled;
        AmpGlassMode = enabled && ampGlass;
        if (!enabled)
        {
            InvalidateVisual();
            return;
        }

        ampTint = color;
        lcd = lcdBrush?.Clone();
        if (lcd is Freezable lcdFreezable && lcdFreezable.CanFreeze) lcdFreezable.Freeze();
        var pale = Blend(color, Colors.White, .48);
        var deep = Blend(color, Colors.Black, .28);
        core = Freeze(new LinearGradientBrush(
            new GradientStopCollection {
                new(Color.FromArgb(108,pale.R,pale.G,pale.B),0),
                new(Color.FromArgb(82,color.R,color.G,color.B),.48),
                new(Color.FromArgb(96,deep.R,deep.G,deep.B),1)
            }, new Point(0,0), new Point(0,1)));
        reflection = Freeze(new LinearGradientBrush(
            new GradientStopCollection {
                new(Color.FromArgb(74,255,255,255),0),
                new(Color.FromArgb(19,255,255,255),.28),
                new(Color.FromArgb(0,255,255,255),.62),
                new(Color.FromArgb(18,pale.R,pale.G,pale.B),1)
            }, new Point(0,0), new Point(0,1)));
        rim = Freeze(new LinearGradientBrush(
            new GradientStopCollection {
                new(Color.FromArgb(218,255,255,255),0),
                new(Color.FromArgb(108,pale.R,pale.G,pale.B),.18),
                new(Color.FromArgb(52,color.R,color.G,color.B),.48),
                new(Color.FromArgb(92,deep.R,deep.G,deep.B),.78),
                new(Color.FromArgb(188,255,255,255),1)
            }, new Point(0,0), new Point(1,1)));
        innerEdge = Freeze(new LinearGradientBrush(
            Color.FromArgb(84,0,0,0), Color.FromArgb(20,255,255,255), 90));
        rimPen = FreezePen(new Pen(rim, 1.15));
        innerPen = FreezePen(new Pen(innerEdge, .7));

        Background = Brushes.Transparent;
        BorderBrush = Brushes.Transparent;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (GlassEnabled && RenderSize.Width >= 6 && RenderSize.Height >= 6)
            DrawLens(drawingContext);
        base.OnRender(drawingContext);
    }

    void DrawLens(DrawingContext dc)
    {
        double width = RenderSize.Width, height = RenderSize.Height;
        if (AmpGlassMode)
        {
            DrawAmpLens(dc, width, height);
            return;
        }
        double radius = LensKind == PlaybackLensKind.Display && Expanded
            ? Math.Min(CornerRadius.TopLeft, height / 2)
            : Math.Min(height / 2, width / 2);
        var rect = new Rect(.8, .8, width - 1.6, height - 1.6);

        // Tight, feather-like bands give the lens lift without a bitmap/drop-shadow
        // effect that would soften the controls layered over it.
        for (int i = 3; i >= 1; i--)
        {
            var shadow = new Rect(rect.X + .35, rect.Y + i, rect.Width - .7, rect.Height - i);
            dc.DrawRoundedRectangle(DepthBands[3-i], null, shadow, radius, radius);
        }

        var silhouette = new RectangleGeometry(rect, radius, radius);
        dc.DrawRoundedRectangle(core, null, rect, radius, radius);
        if (LensKind == PlaybackLensKind.Display && lcd != null)
        {
            dc.PushClip(silhouette);
            dc.DrawRectangle(lcd, null, rect);
            dc.Pop();
        }

        // Keep the specular wash above the LCD/material, but clipped to its silhouette.
        dc.PushClip(silhouette);
        dc.DrawRectangle(reflection, null, rect);
        dc.Pop();

        // The diagonal outline concentrates its glints at opposing corners instead
        // of reading as a uniform white stroke.
        dc.DrawRoundedRectangle(null, rimPen, rect, radius, radius);
        var innerRect = new Rect(rect.X + 1.4, rect.Y + 1.4, rect.Width - 2.8, rect.Height - 2.8);
        dc.DrawRoundedRectangle(null, innerPen, innerRect,
            Math.Max(0, radius - 1.4), Math.Max(0, radius - 1.4));
    }

    void DrawAmpLens(DrawingContext dc, double width, double height)
    {
        var rect = new Rect(.8,.8,width-1.6,height-1.6);
        if (LensKind == PlaybackLensKind.Volume &&
            FindName("VolumeBar") is FrameworkElement volumeBar)
        {
            var volumeEnd=volumeBar.TranslatePoint(
                new Point(volumeBar.ActualWidth,volumeBar.ActualHeight/2),this);
            rect.Width=Math.Clamp(volumeEnd.X+5-rect.X,0,rect.Width);
        }
        if(rect.Width<6 || rect.Height<6)return;
        double radius = LensKind == PlaybackLensKind.Display
            ? Expanded ? Math.Min(22,rect.Height/2) : Math.Min(rect.Height/2,rect.Width/2)
            : rect.Height/2;
        var shape = new RectangleGeometry(rect,radius,radius);
        bool display = LensKind == PlaybackLensKind.Display;
        Color smoked = Blend(ampTint,Color.FromRgb(24,25,36),display?.68:.30);
        Color frosted = Blend(smoked,Color.FromRgb(157,157,185),display?.08:.18);
        var fill = Freeze(new LinearGradientBrush(
            new GradientStopCollection {
                new(Color.FromArgb(display?(byte)100:(byte)92,frosted.R,frosted.G,frosted.B),0),
                new(Color.FromArgb(display?(byte)96:(byte)76,smoked.R,smoked.G,smoked.B),.48),
                new(Color.FromArgb(display?(byte)98:(byte)86,frosted.R,frosted.G,frosted.B),1)
            },new Point(0,0),new Point(0,1)));
        for(int i=3;i>=1;i--)
        {
            var shadow=new Rect(rect.X+.3,rect.Y+i,Math.Max(0,rect.Width-.6),Math.Max(0,rect.Height-i));
            dc.DrawRoundedRectangle(DepthBands[3-i],null,shadow,radius,radius);
        }
        dc.DrawRoundedRectangle(fill,null,rect,radius,radius);
        dc.PushClip(shape);
        var sheen = Freeze(new LinearGradientBrush(
            new GradientStopCollection {
                new(Color.FromArgb(display?(byte)8:(byte)42,255,255,255),0),
                new(Color.FromArgb(display?(byte)3:(byte)11,255,255,255),.38),
                new(Color.FromArgb(0,255,255,255),.72),
                new(Color.FromArgb(display?(byte)4:(byte)20,220,222,240),1)
            },new Point(0,0),new Point(0,1)));
        dc.DrawRectangle(sheen,null,rect);
        dc.Pop();
        var outline = FreezePen(new Pen(
            new LinearGradientBrush(
                new GradientStopCollection {
                    new(Color.FromArgb(display?(byte)38:(byte)72,222,224,240),0),
                    new(Color.FromArgb(display?(byte)22:(byte)35,195,197,215),.48),
                    new(Color.FromArgb(display?(byte)42:(byte)65,230,231,244),1)
                },new Point(0,0),new Point(1,1)),1));
        dc.DrawRoundedRectangle(null,outline,rect,radius,radius);
    }

    static Color Blend(Color first, Color second, double amount) => Color.FromRgb(
        (byte)Math.Round(first.R * (1 - amount) + second.R * amount),
        (byte)Math.Round(first.G * (1 - amount) + second.G * amount),
        (byte)Math.Round(first.B * (1 - amount) + second.B * amount));

    static Brush Freeze(Brush brush)
    {
        if (brush.CanFreeze) brush.Freeze();
        return brush;
    }

    static Pen FreezePen(Pen pen)
    {
        if (pen.CanFreeze) pen.Freeze();
        return pen;
    }

    static Brush Depth(byte alpha)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha,0,0,0));
        brush.Freeze();
        return brush;
    }
}

public partial class MainWindow
{
    /// <summary>Toggle the three playback material lenses after the window surfaces are applied.</summary>
    void ApplyPlaybackGlass(bool enabled)
    {
        bool active = enabled && !SystemParameters.HighContrast;
        bool ampGlass = active && theme == "Bitstream 98";
        var tint = ((SolidColorBrush)FindResource("GlassTint")).Color;
        bool clicktunes = theme is ThemeCatalog.Clicktunes or ThemeCatalog.ClicktunesDark;
        Brush? lcd = active && clicktunes ? FindResource("PlayerDisplay") as Brush : null;
        PlayerScreen.Padding = ampGlass ? new Thickness(13,4,13,4) :
            active ? new Thickness(23,6,23,6) : new Thickness(12,3,12,3);
        TransportCapsule.MinHeight = ampGlass ? 34 : active ? 44 : 0;
        VolumeCapsule.MinHeight = ampGlass ? 38 : active ? 44 : 0;
        VolumeCapsule.Padding = ampGlass ? new Thickness(8,4,4,4) : new Thickness(5,3,5,3);
        CastOutline.Width = CastOutline.Height = ampGlass ? 30 : double.NaN;
        CastOutline.Margin = new Thickness(ampGlass ? 14 : 6,0,0,0);
        CastOutline.CornerRadius = ampGlass ? new CornerRadius(15) : new CornerRadius(14);
        CastOutline.BorderThickness = ampGlass ? new Thickness(1) : new Thickness(0);
        CastOutline.BorderBrush = ampGlass
            ? new SolidColorBrush(Color.FromArgb(62,224,226,240))
            : Brushes.Transparent;
        if (CastControls.Items.Count > 0 && CastControls.Items[0] is MenuItem castItem)
            castItem.Tag = ampGlass ? "GlassAmp" : null;

        foreach (var lens in new[] { TransportCapsule, PlayerScreen, VolumeCapsule })
            lens.SetGlass(active, tint, lens == PlayerScreen ? lcd : null, ampGlass);
    }
}
