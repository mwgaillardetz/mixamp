using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Mixamp;

sealed partial class Session
{
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct NetworkResource
    {
        public int Scope, Type, DisplayType, Usage;
        public string? LocalName, RemoteName, Comment, Provider;
    }

    [DllImport("mpr.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int WNetAddConnection3W(nint owner,ref NetworkResource resource,string? password,string? user,int flags);

    internal async Task EnsureFileAccess(IEnumerable<Track> tracks)
    {
        var scope = Scope;
        var saved = Mapping.Saved(Store,scope);
        var roots = importRoots.Concat(saved.Select(m => m.ServerRoot)).Distinct();
        foreach (var group in tracks.GroupBy(t => Mapping.RootFor(t.FilePath,roots)))
        {
            var root = group.Key;
            var map = saved.FirstOrDefault(m => m.ServerRoot == root);
            if (map == null)
            {
                // A UNC library root already is a share address; only authentication may be needed.
                if (root.StartsWith(@"\\") && !root.StartsWith(@"\\?\") && !root.StartsWith(@"\\.\"))
                    map = new Mapping(root,root);
                else
                {
                    Status = "Finding the music folder for this library…";
                    var matches = await ShareDiscoveryWindows.Find(root,group.ToArray(),Api);
                    if (Scope != scope) throw new IOException("The library changed. Open the file action again.");
                    if (matches.Length > 0)
                        map = matches[matches.Length == 1 ? 0 : Dialogs.Choose("Matching music folders",matches.Select(m => m.Share).ToArray())];
                }
                if (map != null) map.Save(Store,scope);
            }
            if (map == null || !await Task.Run(() => Directory.Exists(map.Share)))
                await ConnectMusicFolder(scope,root,map,configure:map == null);
            if (Scope != scope) throw new IOException("The library changed. Open the file action again.");
        }
    }

    async Task FileAccessSettings()
    {
        var scope = Scope;
        var saved = Mapping.Saved(Store,scope);
        var roots = importRoots.Concat(saved.Select(m => m.ServerRoot)).Distinct().ToArray();
        var root = roots.Length == 1 ? roots[0] : roots[Dialogs.Choose("Plex music folder",roots)];
        if (Dialogs.Choose("File access settings",["Connect to music share…","Manage saved logins in Credential Manager…"]) == 1)
        {
            using var settings = Process.Start("control.exe","/name Microsoft.CredentialManager");
            return;
        }
        await ConnectMusicFolder(scope,root,saved.FirstOrDefault(m => m.ServerRoot == root),configure:true);
    }

    async Task ConnectMusicFolder(Scope scope,string root,Mapping? previous,bool configure)
    {
        string share = configure ? Dialogs.Input("Music share for " + root + @" (\\server\share or smb://server/share)",previous?.Share ?? "") : previous!.Share;
        if (share.StartsWith("smb://",StringComparison.OrdinalIgnoreCase))
        {
            var uri = Mapping.SmbUri(share);
            if (!uri.IsDefaultPort) throw new IOException("Use the standard Windows SMB port for this share.");
            share = @"\\" + uri.Host + @"\" + string.Join("\\",uri.Segments.Skip(1).Select(s => Uri.UnescapeDataString(s.TrimEnd('/'))));
        }
        if (!share.StartsWith(@"\\") || share.StartsWith(@"\\?\") || share.StartsWith(@"\\.\") || share.Contains('/'))
            throw new IOException(@"Enter a music share such as \\nas\Music.");
        string[] parts = share[2..].TrimEnd('\\').Split('\\');
        if (parts.Length < 2 || parts.Any(p => p is "" or "." or ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new IOException(@"Enter a music share such as \\nas\Music.");
        if (!await Task.Run(() => Directory.Exists(share)))
        {
            var owner = new WindowInteropHelper(Application.Current.MainWindow).Handle;
            var resource = new NetworkResource { Type=1, RemoteName=@"\\" + parts[0] + @"\" + parts[1] };
            const int interactive = 8;
            int error = await Task.Run(() => WNetAddConnection3W(owner,ref resource,null,null,interactive));
            if (error == 1223) throw new OperationCanceledException();
            if (error != 0) throw new IOException(new Win32Exception(error).Message);
            if (!await Task.Run(() => Directory.Exists(share))) throw new IOException("The music folder was not found on that share.");
        }
        if (Scope != scope) throw new IOException("The library changed. Open File access settings again.");
        new Mapping(root,share).Save(Store,scope);
    }
}
