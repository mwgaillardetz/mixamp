using System.Runtime.InteropServices;
using System.Text.Json;
using Photino.NET;

namespace Mixamp;

internal static partial class MacTitleBar
{
    sealed record MenuEntry(string Label, string? Id = null, MenuEntry[]? Children = null);
    [DllImport(ObjC)] static extern nint objc_allocateClassPair(nint superclass, string name, nuint extra);
    [DllImport(ObjC)] static extern void objc_registerClassPair(nint cls);
    [DllImport(ObjC)] static extern byte class_addMethod(nint cls, nint selector, nint implementation, string signature);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void Click(nint self, nint cmd, nint sender);
    static readonly Dictionary<int, string> commands = new();
    static PhotinoWindow? host;
    static readonly Click clicked = (_, _, sender) =>
    {
        if (commands.TryGetValue((int)Get(sender, sel_registerName("tag")), out var id))
            host?.SendWebMessage("menu:" + id);
    };
    static nint target;
    static nint Alloc(string cls) => Get(objc_getClass(cls), sel_registerName("alloc"));
    static nint NativeString(string s) => StringArg(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), s);
    static nint Menu(string title) => ObjectArg(Alloc("NSMenu"), sel_registerName("initWithTitle:"), NativeString(title));
    static nint Item(string title)
    {
        var item = Get(Alloc("NSMenuItem"), sel_registerName("init"));
        SetObject(item, sel_registerName("setTitle:"), NativeString(title));
        return item;
    }
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern void Insert(nint obj, nint selector, nint item, nint index);
    // AppKit appends these to the menu containing Paste (the app menu in
    // Photino). Match native identities, including hidden shortcut variants,
    // rather than localized titles. Walk backwards so removal is safe.
    static IEnumerable<nint> SystemTextItems(nint menu)
    {
        for (nint i = Get(menu, sel_registerName("numberOfItems")); i > 0;)
        {
            var item = ObjectArg(menu, sel_registerName("itemAtIndex:"), --i);
            var action = Get(item, sel_registerName("action"));
            var identifier = Get(item, sel_registerName("identifier"));
            if (action == sel_registerName("startDictation:") ||
                action == sel_registerName("orderFrontCharacterPalette:") ||
                Marshal.PtrToStringUTF8(Get(identifier, sel_registerName("UTF8String"))) == "_NSMenuItemAutoFillIdentifier")
                yield return item;
        }
    }
    static nint TrailingSeparator(nint menu)
    {
        var last = Get(Get(menu, sel_registerName("itemArray")), sel_registerName("lastObject"));
        return GetBool(last, sel_registerName("isSeparatorItem")) != 0 ? last : 0;
    }
    static void RemoveSystemTextItems(nint menu)
    {
        foreach (var item in SystemTextItems(menu))
            SetObject(menu, sel_registerName("removeItem:"), item);
        var separator = TrailingSeparator(menu);
        if (separator != 0) SetObject(menu, sel_registerName("removeItem:"), separator);
    }
    static void AddEntries(nint parent, MenuEntry[] entries, nint index)
    {
        foreach (var entry in entries)
        {
            var item = Item(entry.Label);
            if (entry.Children != null)
            {
                var sub = Menu(entry.Label); AddEntries(sub, entry.Children, 0);
                SetObject(item, sel_registerName("setSubmenu:"), sub); SendVoid(sub, sel_registerName("release"));
            }
            else if (entry.Id is { } id)
            {
                int tag = commands.Count + 1; commands.Add(tag, id);
                SetObject(item, sel_registerName("setTag:"), tag);
                SetObject(item, sel_registerName("setTarget:"), target);
                SetObject(item, sel_registerName("setAction:"), sel_registerName("mixampMenuAction:"));
                if (entry.Label == "Settings…")
                    SetObject(item, sel_registerName("setKeyEquivalent:"), NativeString(","));
            }
            Insert(parent, sel_registerName("insertItem:atIndex:"), item, index++); SendVoid(item, sel_registerName("release"));
        }
    }
    public static void InstallMenus(PhotinoWindow window, string json)
    {
        if (host == null)
        {
            var groups = JsonSerializer.Deserialize<MenuEntry[]>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            var cls = objc_allocateClassPair(objc_getClass("NSObject"), "MixampMenuTarget", 0);
            class_addMethod(cls, sel_registerName("mixampMenuAction:"), Marshal.GetFunctionPointerForDelegate(clicked), "v@:@");
            objc_registerClassPair(cls); target = Get(Get(cls, sel_registerName("alloc")), sel_registerName("init"));
            var app = Get(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
            var bar = Get(app, sel_registerName("mainMenu"));
            var appMenu = Get(ObjectArg(bar, sel_registerName("itemAtIndex:"), 0), sel_registerName("submenu"));
            RemoveSystemTextItems(appMenu);
            RemoveSystemTextItems(SubmenuNamed(bar, "Edit"));
            int index = 1;
            foreach (var group in groups)
            {
                if(group.Label=="Mixamp")
                {
                    Insert(appMenu,sel_registerName("insertItem:atIndex:"),Get(objc_getClass("NSMenuItem"),sel_registerName("separatorItem")),0);
                    AddEntries(appMenu,group.Children!,0);
                    continue;
                }
                var existing = ObjectArg(bar, sel_registerName("itemWithTitle:"), NativeString(group.Label));
                var item = existing == 0 ? Item(group.Label) : Get(existing, sel_registerName("retain"));
                var sub = Get(item, sel_registerName("submenu"));
                if (existing != 0) SetObject(bar, sel_registerName("removeItem:"), item);
                if (sub == 0)
                {
                    sub = Menu(group.Label); SetObject(item, sel_registerName("setSubmenu:"), sub); SendVoid(sub, sel_registerName("release"));
                }
                else if (Get(sub, sel_registerName("numberOfItems")) > 0)
                    SetObject(sub, sel_registerName("addItem:"), Get(objc_getClass("NSMenuItem"), sel_registerName("separatorItem")));
                AddEntries(sub, group.Children!, Get(sub,sel_registerName("numberOfItems")));
                Insert(bar, sel_registerName("insertItem:atIndex:"), item, index++); SendVoid(item, sel_registerName("release"));
            }
            host = window;
        }
        window.SendWebMessage("menus-ready");
    }
    static nint MenuItemNamed(nint menu, string title) =>
        ObjectArg(menu, sel_registerName("itemWithTitle:"), NativeString(title));
    static nint SubmenuNamed(nint menu, string title) =>
        Get(MenuItemNamed(menu, title), sel_registerName("submenu"));
    public static bool CheckMenusAndOpenSettings()
    {
        var app = Get(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
        var bar = Get(app, sel_registerName("mainMenu"));
        string[] names = ["Library", "Edit"];
        if (Get(bar, sel_registerName("numberOfItems")) < names.Length + 1) return false;
        var appMenu=Get(ObjectArg(bar,sel_registerName("itemAtIndex:"),0),sel_registerName("submenu"));
        var edit = SubmenuNamed(bar, "Edit");
        if (SystemTextItems(appMenu).Any() || TrailingSeparator(appMenu) != 0 ||
            SystemTextItems(edit).Any() || TrailingSeparator(edit) != 0) return false;
        if (MenuItemNamed(appMenu,"Check for Updates…")==0 || MenuItemNamed(bar,"Updates")!=0 ||
            MenuItemNamed(bar,"EQ")!=0 || MenuItemNamed(bar,"Settings")!=0) return false;
        for (int i = 0; i < names.Length; i++)
        {
            var item = ObjectArg(bar, sel_registerName("itemAtIndex:"), i + 1);
            var title = Get(item, sel_registerName("title"));
            if (Marshal.PtrToStringUTF8(Get(title, sel_registerName("UTF8String"))) != names[i]) return false;
        }
        var library = SubmenuNamed(bar,"Library");
        var settings = MenuItemNamed(appMenu,"Settings…");
        if (settings==0 || Get(settings,sel_registerName("submenu"))!=0) return false;
        var key = Get(settings,sel_registerName("keyEquivalent"));
        const int commandKey = 1 << 20; // NSEventModifierFlagCommand
        if (Get(settings,sel_registerName("keyEquivalentModifierMask"))!=commandKey ||
            Marshal.PtrToStringUTF8(Get(key,sel_registerName("UTF8String")))!="," ||
            MenuItemNamed(library,"Import music…")==0) return false;
        var index = ObjectArg(appMenu,sel_registerName("indexOfItem:"),settings);
        SetObject(appMenu,sel_registerName("performActionForItemAtIndex:"),index);
        return true;
    }

    // Only run in the isolated --check-window profile. Exercise the actual dialog
    // controls rather than invoking the preference handlers directly.
    public static void CheckSettingsDialog()
    {
        var app = Get(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
        var window = Get(app,sel_registerName("mainWindow"));
        var web = WebView(Get(window,sel_registerName("contentView")),objc_getClass("WKWebView"));
        if (web==0) throw new InvalidOperationException("The settings web view was unavailable.");
        const string script = """
            (async () => {
              const field = name => document.getElementById('settings'+name), dialog = field('');
              if (!dialog.open || !dialog.offsetWidth || field('TrackCount').value !== '50') return;
              async function change(name,value) {
                const control = field(name);
                if (value === undefined) control.click();
                else { control.value=value; control.dispatchEvent(new Event('change',{bubbles:true})); }
                await settingsWrite;
              }
              await change('TrackCount','75');
              await change('Accent','Blue');
              await change('Glass');
              const saved = await call('config');
              if (saved.generatedTrackCount !== 75 || saved.clicktunesAccent !== 'Blue' || !saved.glass) return;
              field('Done').click();
              if (!dialog.open) window.external.sendMessage('settings-verified');
            })()
            """;
        SetKey(web,sel_registerName("evaluateJavaScript:completionHandler:"),NativeString(script),0);
    }
}
