using System.Diagnostics;
using Mixamp.Core;

namespace Mixamp;

sealed partial class MacLibrary
{
    void EnsureFolders(IEnumerable<Track> tracks)
    {
        var paths = tracks.Select(t => t.FilePath).Distinct().ToArray();
        if (paths.Length == 0) return;
        var session = browse ?? throw new IOException("Connect to a Plex library first.");
        var saved = Mapping.Saved(store,scope);
        var roots = session.ImportRoots.Concat(saved.Select(m => m.ServerRoot)).Distinct();
        try
        {
            foreach (var root in paths.Select(p => Mapping.RootFor(p,roots)).Distinct())
            {
                var map = saved.FirstOrDefault(m => m.ServerRoot == root);
                if (map?.SmbAddress is string address) ConnectShare(root,address);
                else if (map == null || !Directory.Exists(map.Share)) ChooseFolderAccess(root,map);
            }
        }
        catch (OperationCanceledException) { throw new IOException("File access canceled."); }
    }

    void ConfigureFileAccess()
    {
        var session = browse ?? throw new IOException("Connect to a Plex library first.");
        var saved = Mapping.Saved(store,scope);
        var roots = session.ImportRoots.Concat(saved.Select(m => m.ServerRoot)).Distinct().ToArray();
        if (roots.Length == 0) throw new IOException("Plex did not provide a music folder for this library.");
        var root = roots.Length == 1 ? roots[0] : PickAccessOption("Choose a Plex music folder",roots);
        ChooseFolderAccess(root,saved.FirstOrDefault(m => m.ServerRoot == root),settings:true);
    }

    static string PickAccessOption(string title,string[] choices) => ProfileDialog("""
        on run args
            set picked to choose from list (items 2 thru -1 of args) with prompt (item 1 of args)
            if picked is false then return ""
            return item 1 of picked
        end run
        """, [title,..choices]);

    void ChooseFolderAccess(string root,Mapping? current,bool settings=false)
    {
        if (PickMusicFolder == null) throw new IOException("Open File access settings in the desktop app to connect your music folder.");
        const string network = "Connect to SMB share…", local = "Choose a local or mounted folder…", passwords = "Manage saved logins in Keychain…";
        var choice = PickAccessOption("File access for " + root,settings ? [network,local,passwords] : [network,local]);
        if (choice == passwords)
        {
            using var app = Process.Start("/usr/bin/open","-b com.apple.keychainaccess");
            return;
        }
        if (choice == local)
        {
            var folder = PickMusicFolder("Choose the music folder corresponding to " + root) ?? throw new OperationCanceledException();
            new Mapping(root,folder).Save(store,scope);
            return;
        }
        string address = ProfileDialog("""
            on run args
                return text returned of (display dialog "Music share address (for example, smb://nas/Music)" default answer (item 1 of args) with title "File access settings")
            end run
            """,current?.SmbAddress ?? "smb://");
        ConnectShare(root,address);
    }

    void ConnectShare(string root,string address)
    {
        var uri = Mapping.SmbUri(address);
        string volumeUrl = uri.GetLeftPart(UriPartial.Authority) + "/" + uri.Segments[1].TrimEnd('/');
        string folder = Path.TrimEndingDirectorySeparator(SmbVolume.Connect(new Uri(volumeUrl)));
        foreach (var part in uri.Segments.Skip(2)) folder = Path.Combine(folder,Uri.UnescapeDataString(part.TrimEnd('/')));
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder)) throw new IOException("The music folder was not found on that share.");
        new Mapping(root,folder,uri.AbsoluteUri).Save(store,scope);
    }
}
