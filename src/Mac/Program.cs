using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Photino.NET;
using Mixamp.Core;
using Microsoft.Extensions.Hosting;

namespace Mixamp;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        bool fixture = args is ["--fixture-host", _];
        bool checkWindow = args is ["--check-window", _];
        string profile = fixture || checkWindow ? args[1] : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library","Application Support","Mixamp");
        using var library = new MacLibrary(profile,allowKeychainPrompt:!fixture && !checkWindow,fixtureHost:fixture);
        string root = Path.Combine(AppContext.BaseDirectory,"wwwroot");
        if (!Directory.Exists(root))
            root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","Resources","wwwroot"));
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = root,
            // The app bundle is immutable. Starting a configuration watcher can block the macOS UI thread.
            Args = ["--hostBuilder:reloadConfigOnChange=false"]
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o=>o.Listen(IPAddress.Loopback,0));
        var web = builder.Build();
        string ticket=Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), cookie=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string cookieName="mixamp_"+ticket[..12];
        web.Use(async (ctx,next) =>
        {
            if(ctx.Request.Host.Host!="127.0.0.1") {ctx.Response.StatusCode=403;return;}
            if(ctx.Request.Path=="/launch/"+ticket)
            {
                ctx.Response.Cookies.Append(cookieName,cookie,new CookieOptions{HttpOnly=true,SameSite=SameSiteMode.Strict,Path="/"});
                ctx.Response.Headers.CacheControl="no-store"; ctx.Response.Redirect("/");return;
            }
            if(ctx.Request.Cookies[cookieName]!=cookie || (ctx.Request.Method=="POST" &&
                (ctx.Request.Headers["X-Mixamp"]!="app" || ctx.Request.Headers.Origin!=$"http://{ctx.Request.Host}")))
            {ctx.Response.StatusCode=403;return;}
            ctx.Response.Headers.ContentSecurityPolicy="default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'self'; media-src 'self'; frame-ancestors 'none'; object-src 'none'";
            ctx.Response.Headers["Referrer-Policy"]="no-referrer";
            ctx.Response.Headers.CacheControl="no-store";
            await next();
        });
        web.UseDefaultFiles();web.UseStaticFiles();
        web.MapMethods("/offline-audio/{name}",["GET","HEAD"],(string name)=>library.DownloadedAudio(name));
        web.MapMethods("/audio/{name}",["GET","HEAD"],(string name,HttpContext ctx)=>library.Audio(name,ctx));
        web.MapGet("/artwork/{id}",(string id, CancellationToken ct)=>library.Artwork(id,ct));
        web.MapMethods("/nav-media/{kind}/{id}",["GET","HEAD"],(string kind,string id,HttpContext ctx)=>library.NavMedia(kind,id,ctx));
        web.MapPost("/command",async (Request r,CancellationToken requestAborted)=>
        {
            try
            {
                using var stopped=CancellationTokenSource.CreateLinkedTokenSource(requestAborted,web.Lifetime.ApplicationStopping);
                var result = await library.Command(r,stopped.Token);
                if (checkWindow && r.Action == "resume") Console.WriteLine("Library window initialized");
                return Results.Json(result);
            }
            catch(OperationCanceledException) when(requestAborted.IsCancellationRequested || web.Lifetime.ApplicationStopping.IsCancellationRequested)
            { return Results.StatusCode(499); }
            catch(Exception ex) when(r.Action.StartsWith("nav",StringComparison.Ordinal)){return Results.Json(new {offline=ex is HttpRequestException or OperationCanceledException,error=ex is IOException ? ex.Message : "Couldn’t reach Navidrome. Check the server address and connection."},statusCode:502);}
            catch(OperationCanceledException) {return Results.Json(new {error=r.Action is "checkUpdates" or "installUpdate"?"The update request timed out.":"Plex timed out."},statusCode:504);}
            catch(Exception ex) when(r.Action is "songs" or "playlist")
            {
                var reason=ex switch {
                    HttpRequestException { StatusCode: {} code } => $"Plex returned HTTP {(int)code}.",
                    HttpRequestException => "The connection to Plex was interrupted.",
                    IOException => ex.Message,
                    _ => "Mixamp could not read the track list returned by Plex."
                };
                return Results.Json(new {error=reason},statusCode:502);
            }
            catch(Exception ex){return Results.BadRequest(new {error=ex is IOException or ArgumentException or TimeoutException ? ex.Message :
                ex is HttpRequestException h ? $"Plex connection failed ({h.StatusCode})." : "Operation failed. Check the library and try again."});}
        });
        web.StartAsync().GetAwaiter().GetResult();
        try
        {
            string url=web.Urls.Single()+"/launch/"+ticket;
            if(fixture){Console.WriteLine(url);web.WaitForShutdownAsync().GetAwaiter().GetResult();return;}
            var window = new PhotinoWindow().SetTitle("Mixamp").SetUseOsDefaultSize(false).SetSize(1120,720).SetMinSize(740,400);
            int titleBarHeight=0;
            void SyncTitleBar(bool refresh=false)
            {
                int height=MacTitleBar.LayoutTitleBar();
                if(!refresh && height==titleBarHeight)return;
                titleBarHeight=height;
                window.SendWebMessage($"titlebar-height:{height}");
            }
            if(OperatingSystem.IsMacOS())window.RegisterSizeChangedHandler((_,_)=>window.Invoke(()=>SyncTitleBar()));
            if(!checkWindow)library.QuitForUpdate=()=>window.Invoke(()=>window.Close());
            library.PickMusicFiles = extensions =>
            {
                string[] files = [];
                window.Invoke(() => files = window.ShowOpenFile("Import music", multiSelect: true,
                    filters: [("Audio files", extensions.Select(e => "*" + e).ToArray())]) ?? []);
                return files;
            };
            library.PickMusicFolder = title =>
            {
                string? folder = null;
                window.Invoke(() => folder = window.ShowOpenFolder(title)?.FirstOrDefault());
                return folder;
            };
            library.ArtistIndexProgress = (done,total) => window.SendWebMessage($"artist-index:{done}/{total}");
            library.BrowseChanges = () => window.SendWebMessage("library-changes");
            library.ImportProgress = text => window.SendWebMessage("import-progress:" + text);
            bool settingsOpened=false;
            window.RegisterWebMessageReceivedHandler((_,message) =>
            {
                if (!OperatingSystem.IsMacOS()) return;
                if (message.StartsWith("playback-glass:",StringComparison.Ordinal)) {window.Invoke(()=>MacTitleBar.LayoutPlaybackGlass(message[15..]));return;}
                if (message.StartsWith("menus:",StringComparison.Ordinal)) {window.Invoke(()=>{
                    MacTitleBar.InstallMenus(window,message[6..]);
                    if(checkWindow && MacTitleBar.CheckMenusAndOpenSettings()) Console.WriteLine("Native menus ready");
                });return;}
                if(checkWindow && message=="settings-open")
                {
                    settingsOpened=true;
                    window.Invoke(()=>MacTitleBar.CheckSettingsDialog());
                    return;
                }
                if(checkWindow && message=="settings-verified") {Console.WriteLine("Settings dialog verified");return;}
                if(message is "head-close" or "head-minimize"){window.Invoke(()=>MacTitleBar.HeadWindowAction(message=="head-close"));return;}
                if(message.StartsWith("head-drawers:",StringComparison.Ordinal)){
                    var widths=message[13..].Split(',');
                    if(widths.Length==2 && int.TryParse(widths[0],out int left) && int.TryParse(widths[1],out int right)
                        && left is (0 or >=190 and <=4096) && right is (0 or >=190 and <=4096))
                        window.Invoke(()=>MacTitleBar.SetDrawers(left,right));
                    return;
                }
                if(message=="head-drag"){window.Invoke(MacTitleBar.DragLimeWindow);return;}
                bool headOnly=message.StartsWith("head:",StringComparison.Ordinal);
                bool webReduced=message.StartsWith("muted:",StringComparison.Ordinal);
                bool glass=webReduced || message.StartsWith("glass:",StringComparison.Ordinal);
                if (!headOnly && !glass && !message.StartsWith("theme:",StringComparison.Ordinal)) return;
                var theme = ThemeCatalog.All.FirstOrDefault(t => t.Name == message[(message.IndexOf(':')+1)..]);
                if (theme != null) window.Invoke(() =>
                {
                    bool applied=MacTitleBar.Apply(theme,glass,webReduced,headOnly,checkWindow,out bool active);
                    if(applied)SyncTitleBar(refresh:true);
                    window.SendWebMessage(MacTitleBar.HasPlaybackGlass?"glass-active:liquid":active?"glass-active:on":"glass-active:off");
                    if (applied && checkWindow)
                    {
                        Console.WriteLine("Window theme applied");
                        if(settingsOpened && theme.Name==ThemeCatalog.Clicktunes && active) Console.WriteLine("Native glass applied");
                    }
                });
            });
            window.SetMediaAutoplayEnabled(true).Load(url).WaitForClose();
        }
        finally {web.StopAsync().GetAwaiter().GetResult();web.DisposeAsync().AsTask().GetAwaiter().GetResult();}
    }
}
