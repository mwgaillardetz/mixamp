using System.Runtime.InteropServices;
using Mixamp.Core;

namespace Mixamp;

internal static partial class MacTitleBar
{
    // Photino owns the NSWindow. AppKit exposes the title bar and its traffic lights
    // separately from the web view, so update them on the window's UI thread.
    const string ObjC = "/usr/lib/libobjc.A.dylib";
    [DllImport(ObjC)] static extern nint objc_getClass(string name);
    [DllImport(ObjC)] static extern nint sel_registerName(string name);
    [DllImport(ObjC, EntryPoint="objc_msgSend")] static extern nint Get(nint obj, nint selector);
    [DllImport(ObjC, EntryPoint="objc_msgSend")] static extern nint ObjectArg(nint obj, nint selector, nint arg);
    [DllImport(ObjC, EntryPoint="objc_msgSend")] static extern nint StringArg(nint obj, nint selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string arg);
    [DllImport(ObjC, EntryPoint="objc_msgSend")] static extern void SetObject(nint obj, nint selector, nint arg);
    [DllImport(ObjC, EntryPoint="objc_msgSend")] static extern void SetBool(nint obj, nint selector, byte arg);
    [DllImport(ObjC, EntryPoint="objc_msgSend")] static extern nint Color(nint obj, nint selector, double r, double g, double b, double a);

    public static bool Apply(PlayerTheme theme,bool glass,bool webReduced,bool headOnly,bool checkWindow,out bool active)
    {
        active=false;
        var app = Get(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
        var windows = Get(app, sel_registerName("windows"));
        var count = Get(windows, sel_registerName("count"));
        for (nint i = 0; i < count; i++)
        {
            var window = ObjectArg(windows, sel_registerName("objectAtIndex:"), i);
            var title = Get(window, sel_registerName("title"));
            if (Marshal.PtrToStringUTF8(Get(title, sel_registerName("UTF8String"))) != "Mixamp") continue;
            var web=WebView(Get(window,sel_registerName("contentView")),objc_getClass("WKWebView"));
            if(web==0)continue;
            if(!checkWindow && !frameConfigured)
            {
                ObjectArg(window,sel_registerName("setFrameUsingName:"),NativeString("MixampLibrary"));
                ObjectArg(window,sel_registerName("setFrameAutosaveName:"),NativeString("MixampLibrary"));
                frameConfigured=true;
            }
            if(!headOnly)
            {
                if(headWindow!=0)SetHeadWindow(window,web,false);
                if(titleDragArea==0)ConfigureTitleBar(window);
            }
            var top=theme.Name=="LimeWireframe" ? theme.Palette.Side : theme.Palette.DeckTop;
            var rgb = Convert.FromHexString(top[1..]);
            var color = Color(objc_getClass("NSColor"), sel_registerName("colorWithSRGBRed:green:blue:alpha:"),
                rgb[0]/255d, rgb[1]/255d, rgb[2]/255d, 1);
            var style = rgb[0]+rgb[1]+rgb[2] < 384 ? "NSAppearanceNameDarkAqua" : "NSAppearanceNameAqua";
            var name = StringArg(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), style);
            var appearance = ObjectArg(objc_getClass("NSAppearance"), sel_registerName("appearanceNamed:"), name);
            SetObject(window, sel_registerName("setAppearance:"), appearance);
            bool reduced=glass && (webReduced || ShouldReduceTransparency());
            active=ApplyMaterial(window,web,glass && !reduced);
            if(checkWindow && glass)
            {
                Console.WriteLine($"Glass selection received, reduced transparency={reduced}, material attached={active}");
                // Exercise attachment even when the CI desktop requests reduced transparency.
                // Its isolated first-launch window is restored before returning to the event loop.
                if(reduced && ApplyMaterial(window,web,true))
                {
                    ApplyMaterial(window,web,false);
                    Console.WriteLine("Native glass applied and restored for reduced transparency");
                }
            }
            if(active)
            {
                var tint=Color(objc_getClass("NSColor"),sel_registerName("colorWithSRGBRed:green:blue:alpha:"),
                    rgb[0]/255d,rgb[1]/255d,rgb[2]/255d,.36);
                SetObject(materialTint,sel_registerName("setFillColor:"),tint);
                if(HasPlaybackGlass)
                {
                    var glassTint=Color(objc_getClass("NSColor"),sel_registerName("colorWithSRGBRed:green:blue:alpha:"),
                        rgb[0]/255d,rgb[1]/255d,rgb[2]/255d,.3);
                    foreach(var panel in playbackGlass)SetObject(panel,sel_registerName("setTintColor:"),glassTint);
                }
                color=Get(objc_getClass("NSColor"),sel_registerName("clearColor"));
            }
            SetObject(window, sel_registerName("setBackgroundColor:"), color);
            SetBool(window, sel_registerName("setTitlebarAppearsTransparent:"), 1);
            SetObject(window, sel_registerName("setTitlebarSeparatorStyle:"), 1); // NSTitlebarSeparatorStyleNone
            if(headOnly)SetHeadWindow(window,web,true);
            SetLimeDragWindow(theme.Name=="LimeWireframe" ? window : 0);
            return true;
        }
        if(checkWindow) Console.WriteLine("Mixamp window with its WKWebView was unavailable");
        return false;
    }

    const int FullSizeContentView = 1 << 15;
    static nint titleDragArea;
    static void ConfigureTitleBar(nint window)
    {
        // AppKit preserves the old content size when changing this mask, which
        // would otherwise shrink the saved window by one title bar on each launch.
        var frame=WindowRect(window,"frame");
        var mask=Get(window,sel_registerName("styleMask"));
        SetObject(window,sel_registerName("setStyleMask:"),mask | FullSizeContentView);
        SetWindowFrame(window,sel_registerName("setFrame:display:"),frame,0);

        // A transparent title bar passes clicks through to WebKit. Cover just
        // that strip with a clear NSView so AppKit still handles window drags.
        var content=Get(window,sel_registerName("contentView"));
        titleDragArea=Get(Alloc("NSView"),sel_registerName("init"));
        SetObject(content,sel_registerName("addSubview:"),titleDragArea);
        SendVoid(titleDragArea,sel_registerName("release")); // owned by the player content view
        SetBool(window,sel_registerName("setMovableByWindowBackground:"),1);
    }

    public static int LayoutTitleBar()
    {
        if(titleDragArea==0)return 0;
        var content=Get(titleDragArea,sel_registerName("superview"));
        var bounds=WindowRect(content,"bounds");
        var safe=WindowRect(content,"safeAreaRect");
        bool flipped=GetBool(content,sel_registerName("isFlipped"))!=0;
        var y=flipped ? bounds.Y : safe.Y+safe.Height;
        var height=Math.Max(0,flipped ? safe.Y-y : bounds.Y+bounds.Height-y);
        SetFrame(titleDragArea,sel_registerName("setFrame:"),new(bounds.X,y,bounds.Width,height));
        return (int)Math.Ceiling(height);
    }

    static nint headWindow, savedFrame, savedMask;
    static bool frameConfigured;
    static Point savedMinimum;
    [DllImport(ObjC,EntryPoint="objc_msgSend")] static extern Point GetSize(nint obj,nint selector);
    [DllImport(ObjC,EntryPoint="objc_msgSend")] static extern void SetSize(nint obj,nint selector,Point size);

    static void SetHeadWindow(nint window,nint web,bool enable)
    {
        if(enable && headWindow==0)
        {
            headWindow=window;
            if(frameConfigured)
            {
                SetObject(window,sel_registerName("saveFrameUsingName:"),NativeString("MixampLibrary"));
                ObjectArg(window,sel_registerName("setFrameAutosaveName:"),NativeString(""));
            }
            savedFrame=Get(Get(window,sel_registerName("stringWithSavedFrame")),sel_registerName("retain"));
            savedMask=Get(window,sel_registerName("styleMask"));
            savedMinimum=GetSize(window,sel_registerName("minSize"));
            SetSize(window,sel_registerName("setMinSize:"),new(236,404));
            SetObject(window,sel_registerName("setStyleMask:"),(savedMask & ~(nint)(9 | FullSizeContentView)) | 6);
            SetSize(window,sel_registerName("setContentSize:"),new(283,485));
        }
        else if(!enable)
        {
            SetObject(window,sel_registerName("setStyleMask:"),savedMask);
            SetSize(window,sel_registerName("setMinSize:"),savedMinimum);
            SetObject(window,sel_registerName("setFrameFromString:"),savedFrame);
            if(frameConfigured)ObjectArg(window,sel_registerName("setFrameAutosaveName:"),NativeString("MixampLibrary"));
            SendVoid(savedFrame,sel_registerName("release"));
            headWindow=savedFrame=0;drawerLeft=0;
        }
        var clear=Get(objc_getClass("NSColor"),sel_registerName("clearColor"));
        var draws=ObjectArg(objc_getClass("NSNumber"),sel_registerName("numberWithInt:"),enable?0:1);
        SetKey(web,sel_registerName("setValue:forKey:"),draws,NativeString("drawsBackground"));
        SetObject(web,sel_registerName("setUnderPageBackgroundColor:"),enable?clear:0);
        SetBool(window,sel_registerName("setOpaque:"),enable?(byte)0:(byte)1);
        if(enable)SetObject(window,sel_registerName("setBackgroundColor:"),clear);
        SendVoid(window,sel_registerName("invalidateShadow"));
    }

    static double drawerLeft;
    [DllImport(ObjC,EntryPoint="objc_msgSend")] static extern Rect ReadRect(nint obj,nint selector);
    [DllImport(ObjC,EntryPoint="objc_msgSend_stret")] static extern void ReadRectIntel(out Rect result,nint obj,nint selector);
    [DllImport(ObjC,EntryPoint="objc_msgSend")] static extern void SetWindowFrame(nint window,nint selector,Rect rect,byte display);
    static Rect WindowRect(nint obj,string property)
    {
        var selector=sel_registerName(property);
        if(RuntimeInformation.ProcessArchitecture!=Architecture.X64)return ReadRect(obj,selector);
        ReadRectIntel(out var rect,obj,selector);
        return rect;
    }

    public static void SetDrawers(int browseWidth,int libraryWidth)
    {
        if(headWindow==0)return;
        var screen=Get(headWindow,sel_registerName("screen"));
        if(screen==0)return;
        var area=WindowRect(screen,"visibleFrame");
        var frame=WindowRect(headWindow,"frame");
        double scale=Math.Min(283d/236,area.Width/(236+browseWidth+libraryWidth));
        double left=browseWidth*scale,width=(236+browseWidth+libraryWidth)*scale;
        double origin=Math.Clamp(frame.X+drawerLeft-left,area.X,area.X+area.Width-width);
        SetWindowFrame(headWindow,sel_registerName("setFrame:display:"),new(origin,frame.Y,width,frame.Height),1);
        drawerLeft=left;
        SendVoid(headWindow,sel_registerName("invalidateShadow"));
    }

    public static void HeadWindowAction(bool close)
    {
        if(headWindow==0)return;
        if(close){
            var app=Get(objc_getClass("NSApplication"),sel_registerName("sharedApplication"));
            SetObject(app,sel_registerName("terminate:"),headWindow);
        }
        else SetObject(headWindow,sel_registerName("miniaturize:"),0);
    }

    // WKWebView decides whether the clicked surface is draggable asynchronously.
    // NSApp.currentEvent may already be a drag by then. AppKit requires the
    // original left mouse-down, so keep it only for this window's current press.
    static nint limeWindow, dragMonitor, limePress;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate nint MouseHandler(nint block,nint evt);
    static readonly MouseHandler rememberPress=(_,evt)=>{
        SendVoid(limePress,sel_registerName("release"));
        limePress=Get(evt,sel_registerName("type"))==1 && Get(evt,sel_registerName("window"))==limeWindow
            ? Get(evt,sel_registerName("retain")) : 0;
        return evt;
    };

    // A capture-free Objective-C block. NSEvent copies the stack block; the
    // descriptor and callback must outlive that copy.
    [StructLayout(LayoutKind.Sequential)]
    readonly record struct EventBlock(nint Isa,int Flags,int Reserved,nint Invoke,nint Descriptor);
    [DllImport(ObjC,EntryPoint="objc_msgSend")]
    static extern nint AddMonitor(nint cls,nint selector,nuint mask,in EventBlock block);
    static nint blockDescriptor;
    static void SetLimeDragWindow(nint window)
    {
        if(window==limeWindow)return;
        var events=objc_getClass("NSEvent");
        if(dragMonitor!=0)SetObject(events,sel_registerName("removeMonitor:"),dragMonitor);
        SendVoid(limePress,sel_registerName("release"));
        limePress=dragMonitor=0;
        limeWindow=window;
        if(window==0)return;
        if(blockDescriptor==0)
        {
            blockDescriptor=System.Runtime.CompilerServices.RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(MacTitleBar),2*IntPtr.Size);
            Marshal.WriteIntPtr(blockDescriptor,0,0);
            Marshal.WriteIntPtr(blockDescriptor,IntPtr.Size,Marshal.SizeOf<EventBlock>());
        }
        var stackBlock=NativeLibrary.GetExport(NativeLibrary.GetMainProgramHandle(),"_NSConcreteStackBlock");
        var handler=new EventBlock(stackBlock,0,0,Marshal.GetFunctionPointerForDelegate(rememberPress),blockDescriptor);
        const nuint leftDownAndUp=(1<<1)|(1<<2);
        dragMonitor=AddMonitor(events,sel_registerName("addLocalMonitorForEventsMatchingMask:handler:"),leftDownAndUp,handler);
    }

    public static void DragLimeWindow()
    {
        var evt=limePress;
        if(evt==0)return;
        limePress=0;
        SetObject(limeWindow,sel_registerName("performWindowDragWithEvent:"),evt);
        SendVoid(evt,sel_registerName("release"));
    }
}
