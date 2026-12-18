using System.Diagnostics;
using Mixamp.Core;

namespace Mixamp;

sealed partial class MacLibrary
{
    static Task<Mapping?> ResolveRangeFolder(string root,Track track)
    {
        Mapping? mapping = null;
        if (SmbFolder.FromRoot(root) is {} share)
        {
            bool allowMount = share.CanAutoConnect(true);
            var mount = SmbVolume.Connect(share,allowMount:allowMount,silent:true);
            if (mount != null)
                mapping = share.AtMount(root,mount) with { MountedOnly=!allowMount };
        }
        else
        {
            var matches = ShareDiscovery.MountedCandidates(root,SmbVolume.MountedSmbVolumes())
                .Where(map => ShareDiscovery.Matches(map,[track])).Take(2).ToArray();
            if (matches.Length == 1) mapping = matches[0] with { MountedOnly=true };
        }
        return Task.FromResult(mapping);
    }

    void EnsureFolders(IEnumerable<Track> tracks,bool checkingMatch=false)
    {
        var session = browse ?? throw new IOException("Connect to a Plex library first.");
        var saved = Mapping.Saved(store,scope);
        var roots = session.ImportRoots.Concat(saved.Select(m => m.ServerRoot)).Distinct();
        try
        {
            foreach (var group in tracks.GroupBy(t => Mapping.RootFor(t.FilePath,roots)))
            {
                var root = group.Key;
                var map = saved.FirstOrDefault(m => m.MapsRoot(root));
                if (map?.SmbAddress is string address && !map.MountedOnly)
                {
                    ConnectShare(root,address);
                    continue;
                }
                if (map is { SmbAddress:null } && Directory.Exists(map.Share))
                {
                    if (checkingMatch && session.OwnServer && ShareDiscovery.Matches(map,group))
                    {
                        var located=SmbVolume.FromFinder(root,map.Share);
                        // An old local path alone isn't consent to log in to an arbitrary server.
                        if (located.SmbAddress is {} url && new SmbFolder(url).CanAutoConnect(session.OwnServer))
                            located.Save(store,scope);
                    }
                    continue;
                }
                if ((map == null || map.MountedOnly || checkingMatch) && SmbFolder.FromRoot(root) is {} share)
                {
                    bool allowMount = share.CanAutoConnect(session.OwnServer);
                    var mount = SmbVolume.Connect(share,allowMount);
                    if (mount != null)
                    {
                        var inferred = share.AtMount(root,mount) with {MountedOnly=!allowMount};
                        if ((map == null || checkingMatch) && !ShareDiscovery.Matches(inferred,group))
                            throw new IOException("The files on the share don’t match Plex. Check File access settings or sync the library.");
                        if (inferred != map) inferred.Save(store,scope);
                        continue;
                    }
                }
                if (checkingMatch) PickFolder(root,group);
                else ChooseFolderAccess(root,map);
            }
        }
        catch (OperationCanceledException) { throw new IOException("File access canceled."); }
    }

    void PickFolder(string root,IEnumerable<Track>? tracks=null)
    {
        if (PickMusicFolder==null) throw new IOException("Reconnect your music folder in Finder and check the files again.");
        var folder=PickMusicFolder("Choose the music folder corresponding to "+root) ?? throw new OperationCanceledException();
        var mapping=SmbVolume.FromFinder(root,folder);
        if (tracks!=null && !ShareDiscovery.Matches(mapping,tracks))
            throw new IOException("The selected folder doesn’t contain the expected Plex files. Choose the folder corresponding to "+root+".");
        mapping.Save(store,scope);
    }

    void ConfigureFileAccess()
    {
        var session = browse ?? throw new IOException("Connect to a Plex library first.");
        var saved = Mapping.Saved(store,scope);
        var roots = session.ImportRoots.Concat(saved.Select(m => m.ServerRoot)).Distinct().ToArray();
        if (roots.Length == 0) throw new IOException("Plex did not provide a music folder for this library.");
        var root = roots.Length == 1 ? roots[0] : PickAccessOption("Choose a Plex music folder",roots);
        ChooseFolderAccess(root,saved.FirstOrDefault(m => m.MapsRoot(root)),settings:true);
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
            PickFolder(root);
            return;
        }
        string address = ProfileDialog("""
            on run args
                return text returned of (display dialog "Music share address (for example, smb://nas/Music)" default answer (item 1 of args) with title "File access settings")
            end run
            """,current?.SmbAddress ?? SmbFolder.FromRoot(root)?.Address.AbsoluteUri ?? "smb://");
        ConnectShare(root,address);
    }

    void ConnectShare(string root,string address)
    {
        var share = new SmbFolder(address);
        var mount = SmbVolume.Connect(share,allowMount:true)!;
        share.AtMount(root,mount).Save(store,scope);
    }
}
