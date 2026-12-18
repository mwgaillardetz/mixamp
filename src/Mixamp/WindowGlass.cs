using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using Windows.UI.ViewManagement;

namespace Mixamp;

public partial class MainWindow
{
    bool glassEnabled;
    bool glassActive; // The OS can decline the user's preference, including at runtime.
    UISettings? effectsSettings;
    [StructLayout(LayoutKind.Sequential)]
    struct FrameMargins { public int Left,Right,Top,Bottom; }
    [DllImport("dwmapi.dll")]
    static extern int DwmExtendFrameIntoClientArea(nint hwnd,ref FrameMargins margins);

    void ConfigureGlass()
    {
        glassEnabled=vm.Store.Get("installation","glass")=="on";
        try {
            effectsSettings=new UISettings();
            effectsSettings.AdvancedEffectsEnabledChanged+=EffectsChanged;
            Closed+=(_,_)=>effectsSettings.AdvancedEffectsEnabledChanged-=EffectsChanged;
        }
        catch(PlatformNotSupportedException){effectsSettings=null;}
    }

    void EffectsChanged(UISettings sender,object args) => Dispatcher.BeginInvoke(ApplyCaption);

    void ApplyGlass(nint hwnd)
    {
        bool enabled=glassEnabled && !SystemParameters.HighContrast &&
            OperatingSystem.IsWindowsVersionAtLeast(10,0,22621) && effectsSettings?.AdvancedEffectsEnabled==true;
        int backdrop=enabled?3:1; // DWMSBT_TRANSIENTWINDOW (acrylic) or DWMSBT_NONE
        if(DwmSetWindowAttribute(hwnd,38,ref backdrop,sizeof(int))!=0)enabled=false;
        var margins=new FrameMargins{Left=enabled?-1:0};
        if(DwmExtendFrameIntoClientArea(hwnd,ref margins)!=0)enabled=false;
        var surface=((SolidColorBrush)FindResource("Canvas")).Color;
        var source=HwndSource.FromHwnd(hwnd);
        if(source?.CompositionTarget!=null)source.CompositionTarget.BackgroundColor=enabled?Colors.Transparent:surface;
        glassActive=enabled;
        Brush Material(string key,double opacity)
        {
            var original=(Brush)FindResource(key);
            if(!enabled || opacity==1)return original;
            if(opacity==0)return Brushes.Transparent;
            var brush=original.Clone();
            brush.Opacity=opacity;
            brush.Freeze();
            return brush;
        }

        // As on Mac, tint the native backdrop once. The menu and player share
        // that surface; only the controls themselves should catch the light.
        Background=enabled ? Material("GlassTint",.36) : (Brush)FindResource("Canvas");
        Shell.Background=enabled ? GlassWash(surface) : (Brush)FindResource("FrameFace");
        Menus.Background=Material("MenuFace",0);
        PlayerDeck.Background=Material("Deck",0);
        PlayerDeck.BorderBrush=Material("DeckLine",0);
        Rail.Background=Material("Side",.34);
        Inspector.Background=Rail.Background;
        LibraryPane.Background=Material("Paper",.38);
        LibraryToolsScroll.Background=Material("ToolbarFace",.56);
        FooterBar.Background=theme == ThemeCatalog.Clicktunes || !enabled ? Material("FooterFace",.60) : Rail.Background;
        FooterBar.BorderBrush=Material("Line",.44);
        Search.Background=Material("Paper",.52);
        Search.BorderBrush=Material("SearchLine",.65);
        Songs.AlternatingRowBackground=Material("Stripe",.26);
        Songs.Resources["ColumnSurface"]=Material("ColumnFace",.82);

        var edge=(Brush)FindResource("Line");
        if(enabled)
        {
            // A fine highlight on the upper edge, fading into the theme's hairline.
            var line=((SolidColorBrush)edge).Color;
            line.A=142;
            edge=new LinearGradientBrush(Color.FromArgb(92,255,255,255),line,90);
        }
        Rail.BorderBrush=LibraryPane.BorderBrush=Inspector.BorderBrush=edge;
        if(!enabled)
        {
            bool metal=theme=="Bitstream 98" && !SystemParameters.HighContrast;
            PlayerScreen.Background=(Brush)FindResource("PlayerDisplay");
            PlayerScreen.BorderBrush=(Brush)FindResource("DisplayRim");
            TransportCapsule.Background=VolumeCapsule.Background=metal ? Brushes.Transparent : (Brush)FindResource("CapsuleFace");
            TransportCapsule.BorderBrush=VolumeCapsule.BorderBrush=metal ? Brushes.Transparent : (Brush)FindResource("CapsuleRim");
        }
        ApplyPlayerChrome(enabled);
        ApplyPlaybackGlass(enabled);
    }

    Brush GlassWash(Color canvas)
    {
        // Match the Mac canvas veil (16%) plus its fading accent (14%).
        // Keep the accent RGB at zero alpha: WPF's Transparent fades to white.
        var accent=((SolidColorBrush)FindResource("Accent")).Color;
        var wash=new LinearGradientBrush { StartPoint=new Point(0,0), EndPoint=new Point(1,.58) };
        accent.A=36;
        wash.GradientStops.Add(new GradientStop(accent,0));
        accent.A=0;
        wash.GradientStops.Add(new GradientStop(accent,.52));
        canvas.A=41;
        var bounds=new RectangleGeometry(new Rect(0,0,960,640));
        var layers=new DrawingGroup();
        layers.Children.Add(new GeometryDrawing(new SolidColorBrush(canvas),null,bounds));
        // The Bitstream LED green belongs in the display, not over the
        // graphite player. On macOS the accent wash starts below the deck.
        if(theme == "Bitstream 98")
        {
            var glow=new DrawingGroup { OpacityMask=new LinearGradientBrush(
                Colors.Transparent,Colors.White,new Point(0,.24),new Point(0,.46)) };
            glow.Children.Add(new GeometryDrawing(wash,null,bounds));
            layers.Children.Add(glow);
        }
        else layers.Children.Add(new GeometryDrawing(wash,null,bounds));
        if(theme == ThemeCatalog.Clicktunes)
        {
            // Keep the brushed finish behind the controls without introducing
            // a seam between the menu and the deck.
            var grain=new DrawingGroup { Opacity=.64, OpacityMask=new LinearGradientBrush(
                Colors.White,Colors.Transparent,new Point(0,.09),new Point(0,.2)) };
            grain.Children.Add(new GeometryDrawing((Brush)FindResource("ClicktunesGrain"),null,bounds));
            layers.Children.Add(grain);
        }
        var brush=new DrawingBrush(layers);
        brush.Freeze();
        return brush;
    }
}
