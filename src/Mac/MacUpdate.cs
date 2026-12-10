using System.Diagnostics;
using System.Runtime.InteropServices;
using Mixamp.Core;

namespace Mixamp;

sealed partial class MacLibrary
{
    int installingUpdate;
    public Action? QuitForUpdate { get; set; }

    [DllImport("libSystem.B.dylib", SetLastError=true)]
    static extern int renamex_np(string first,string second,uint flags);

    async Task InstallUpdate(string version,CancellationToken ct)
    {
        if(!OperatingSystem.IsMacOS() || QuitForUpdate==null)throw new IOException("Run the installed Mixamp app to update it.");
        if(Interlocked.Exchange(ref installingUpdate,1)!=0)throw new IOException("An update is already in progress.");
        string? staging=null;
        bool handedOff=false;
        try
        {
            var app=Directory.GetParent(AppContext.BaseDirectory.TrimEnd('/'))?.Parent;
            if(app?.Parent==null || !app.Name.EndsWith(".app") || !File.Exists(Path.Combine(app.FullName,"Contents/Info.plist")))
                throw new IOException("Move Mixamp.app to a writable Applications folder before updating.");
            staging=Path.Combine(app.Parent.FullName,".mixamp-update-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            string archive=Path.Combine(staging,"update.zip"),replacement=Path.Combine(staging,"Mixamp.app");
            string chip=RuntimeInformation.ProcessArchitecture==Architecture.Arm64?"silicon":"intel";
            await AppUpdates.Download(version,$"Mixamp-mac-{chip}.zip",archive,ct);
            await RunTool("/usr/bin/ditto","-x","-k",archive,staging);
            await RunTool("/usr/bin/codesign","--verify","--deep","--strict",replacement);
            var plist=Path.Combine(replacement,"Contents/Info.plist");
            if(await RunTool("/usr/bin/plutil","-extract","CFBundleIdentifier","raw",plist)!="app.mixamp.player" ||
                await RunTool("/usr/bin/plutil","-extract","CFBundleShortVersionString","raw",plist)!=version)
                throw new IOException("The downloaded application does not match this update.");
            ct.ThrowIfCancellationRequested();
            // Atomic swap on the same volume; the previous bundle remains available until relaunch.
            if(renamex_np(app.FullName,replacement,2)!=0)throw new IOException("Could not replace Mixamp.app. Check the folder permissions.");
            try
            {
                var restart=new ProcessStartInfo("/bin/sh"){WorkingDirectory="/",UseShellExecute=false};
                foreach(var arg in new[]{"-c","""
                    while kill -0 "$1" 2>/dev/null; do sleep 0.2; done
                    if /usr/bin/open -n "$2"; then
                        /bin/rm -rf "$3"
                    elif /bin/mv "$2" "$3/failed.app" && /bin/mv "$3/Mixamp.app" "$2"; then
                        /usr/bin/open -n "$2"
                        /usr/bin/osascript -e 'display alert "Mixamp could not open the update. The previous version was restored."'
                    fi
                    ""","mixamp-update",Environment.ProcessId.ToString(),app.FullName,staging})restart.ArgumentList.Add(arg);
                using var helper=Process.Start(restart) ?? throw new IOException("Could not start the update helper.");
                handedOff=true;
            }
            catch
            {
                if(renamex_np(app.FullName,replacement,2)!=0)staging=null; // Preserve the backup on rollback failure.
                throw;
            }
            QuitForUpdate();
        }
        catch(UnauthorizedAccessException ex)
        {
            throw new IOException("Mixamp cannot write to its installation folder. Move it to a writable Applications folder and try again.",ex);
        }
        finally
        {
            if(!handedOff)
            {
                Interlocked.Exchange(ref installingUpdate,0);
                if(staging!=null && Directory.Exists(staging))Directory.Delete(staging,true);
            }
        }
    }

    static async Task<string> RunTool(string path,params string[] args)
    {
        var start=new ProcessStartInfo(path){UseShellExecute=false,RedirectStandardOutput=true};
        foreach(var arg in args)start.ArgumentList.Add(arg);
        using var process=Process.Start(start)!;
        var output=await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        if(process.ExitCode!=0)throw new IOException($"Could not verify or unpack the update ({Path.GetFileName(path)}).");
        return output.Trim();
    }
}
