using System.Diagnostics;
using System.IO.Compression;
using Microsoft.Win32;

namespace Mixamp;

static class WindowsUpdate
{
    public static async Task Prepare(string version)
    {
        var payload=new DirectoryInfo(AppContext.BaseDirectory);
        var root=payload.Parent?.FullName;
        if(root==null || !payload.Name.Equals("app",StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(root,"Mixamp.exe")))
            throw new IOException("Run the installed or extracted copy of Mixamp to update it.");
        var installed=Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Mixamp\Installer","Directory",null) as string;
        bool msi=installed!=null && Path.TrimEndingDirectorySeparator(installed).Equals(root,StringComparison.OrdinalIgnoreCase);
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
