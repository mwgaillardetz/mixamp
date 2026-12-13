using System.Diagnostics;
using System.IO.Compression;
using Microsoft.Win32;

namespace Mixamp;

static class WindowsUpdate
{
    internal static (string Root, bool Msi) ResolveLayout(string baseDirectory, string? installed)
    {
        var payload=new DirectoryInfo(Path.TrimEndingDirectorySeparator(baseDirectory));
        bool Registered(string path) => !string.IsNullOrWhiteSpace(installed) &&
            Path.TrimEndingDirectorySeparator(installed).Equals(path,StringComparison.OrdinalIgnoreCase);
        // A standalone build can replace the launcher. Only the registered MSI may repair that layout.
        if(Registered(payload.FullName))return (payload.FullName,true);
        if(payload.Name.Equals("app",StringComparison.OrdinalIgnoreCase) && payload.Parent is {} parent &&
            File.Exists(Path.Combine(parent.FullName,"Mixamp.exe")))
            return (parent.FullName,Registered(parent.FullName));
        throw new IOException("This standalone build cannot update itself. Install the Windows MSI or extract the complete portable ZIP.");
    }

    public static async Task Prepare(string version)
    {
        var installed=Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Mixamp\Installer","Directory",null) as string;
        var (root,msi)=ResolveLayout(AppContext.BaseDirectory,installed);
        var stage=Path.Combine(msi?Path.GetTempPath():root,".mixamp-update-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            var archive=Path.Combine(stage,msi?"update.msi":"update.zip");
            await AppUpdates.Download(version,msi?"Mixamp-win-x64.msi":"Mixamp-win-x64.zip",archive);
            if(!msi)
            {
                await Task.Run(()=>ZipFile.ExtractToDirectory(archive,stage));
                if(!File.Exists(Path.Combine(stage,"Mixamp","app","Mixamp.exe")) || !File.Exists(Path.Combine(stage,"Mixamp","Mixamp.exe")))
                    throw new IOException("The update does not contain the portable application.");
            }
            var script=Path.Combine(stage,"install.ps1");
            using(var source=typeof(WindowsUpdate).Assembly.GetManifestResourceStream("Mixamp.InstallUpdate.ps1")!)
            using(var file=File.Create(script))await source.CopyToAsync(file);
            var shell=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"))
                {UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Path.GetTempPath()};
            foreach(var arg in new[]{"-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-File",script,
                root, Environment.ProcessId.ToString(),msi?"msi":"portable"})shell.ArgumentList.Add(arg);
            using var helper=Process.Start(shell) ?? throw new IOException("Could not start the update helper.");
        }
        catch
        {
            Directory.Delete(stage,true);
            throw;
        }
    }
}
