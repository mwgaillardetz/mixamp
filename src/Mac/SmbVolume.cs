using System.Runtime.InteropServices;
using System.Text;
using Mixamp.Core;

namespace Mixamp;

static class SmbVolume
{
    const string NetFS = "/System/Library/Frameworks/NetFS.framework/NetFS";
    const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    const uint Utf8 = 0x08000100;
    [DllImport(NetFS)] static extern int NetFSMountURLSync(nint url,nint mount,nint user,nint password,nint openOptions,nint mountOptions,out nint points);
    [DllImport(NetFS)] static extern nint NetFSCopyURLForRemountingVolume(nint fileUrl);
    [DllImport(CF)] static extern nint CFURLCreateWithBytes(nint allocator,byte[] bytes,nint length,uint encoding,nint baseUrl);
    [DllImport(CF)] static extern nint CFURLCreateFromFileSystemRepresentation(nint allocator,byte[] bytes,nint length,byte directory);
    [DllImport(CF)] static extern nint CFURLGetString(nint url);
    [DllImport(CF)] static extern nint CFStringGetLength(nint value);
    [DllImport(CF)] static extern byte CFStringGetCString(nint value,[Out] byte[] buffer,nint size,uint encoding);
    [DllImport(CF)] static extern nint CFArrayGetCount(nint array);
    [DllImport(CF)] static extern nint CFArrayGetValueAtIndex(nint array,nint index);
    [DllImport(CF)] static extern void CFRelease(nint value);
    [DllImport(CF)] static extern nint CFStringCreateWithCString(nint allocator,string text,uint encoding);
    [DllImport(CF)] static extern nint CFDictionaryCreateMutable(nint allocator,nint capacity,nint keys,nint values);
    [DllImport(CF)] static extern void CFDictionarySetValue(nint dictionary,nint key,nint value);

    static string ReadString(nint value)
    {
        var bytes = new byte[checked((int)CFStringGetLength(value) * 4 + 1)];
        if (CFStringGetCString(value,bytes,bytes.Length,Utf8) == 0) throw new IOException("Could not read the mounted volume path.");
        return Encoding.UTF8.GetString(bytes,0,Array.IndexOf(bytes,(byte)0));
    }

    static Uri? Remote(string path)
    {
        var bytes = Encoding.UTF8.GetBytes(path);
        var local = CFURLCreateFromFileSystemRepresentation(0,bytes,bytes.Length,1);
        if (local == 0) return null;
        try
        {
            var remote = NetFSCopyURLForRemountingVolume(local);
            if (remote == 0) return null;
            try
            {
                return Uri.TryCreate(ReadString(CFURLGetString(remote)),UriKind.Absolute,out var mounted)
                    && mounted.Scheme=="smb" ? mounted : null;
            }
            finally { CFRelease(remote); }
        }
        finally { CFRelease(local); }
    }

    static string? Mounted(SmbFolder share)
    {
        foreach (var disk in DriveInfo.GetDrives())
            if (Remote(disk.Name) is {} remote && share.IsVolume(remote)) return disk.Name;
        return null;
    }

    public static IEnumerable<string> MountedSmbVolumes() =>
        DriveInfo.GetDrives().Select(d => Path.TrimEndingDirectorySeparator(d.Name))
            .Where(path => path.StartsWith("/Volumes/",StringComparison.Ordinal) && Remote(path) != null);

    // Only inspect existing mounts. Preview must never ask NetAuth to sign in.
    public static bool Available(Mapping map)
    {
        if (map.SmbAddress == null) return Directory.Exists(map.Share);
        var share = new SmbFolder(map.SmbAddress);
        var mount = Mounted(share);
        if (mount == null) return false;
        try { return share.AtMount(map.ServerRoot,mount).Share == map.Share; }
        catch (IOException) { return false; }
    }

    // Finder supplies a local path. Remember the actual share and subfolder
    // when possible, never the username/password from its remount URL.
    public static Mapping FromFinder(string root,string folder)
    {
        var local = new Mapping(root,folder);
        if (!folder.StartsWith("/Volumes/",StringComparison.Ordinal)) return local;
        var mount = DriveInfo.GetDrives().Select(d=>Path.TrimEndingDirectorySeparator(d.Name))
            .Where(d=>d.StartsWith("/Volumes/",StringComparison.Ordinal) &&
                (folder==d || folder.StartsWith(d+"/",StringComparison.Ordinal)))
            .OrderByDescending(d=>d.Length).FirstOrDefault();
        if (mount == null || Remote(mount) is not {} remote || remote.Segments.Length!=2) return local;
        var address = remote.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path,UriFormat.UriEscaped).TrimEnd('/');
        foreach (var part in folder[mount.Length..].Split('/',StringSplitOptions.RemoveEmptyEntries))
            address+="/"+Uri.EscapeDataString(part);
        var share = new SmbFolder(address);
        return share.AtMount(root,mount);
    }

    // NetFS.h: kNAUIOptionKey = kNAUIOptionNoUI. Use CFType callbacks
    // so NetFS can look up the key by string value, not pointer identity.
    static nint SilentOptions()
    {
        var cf=NativeLibrary.Load(CF);
        try
        {
            var options=CFDictionaryCreateMutable(0,1,NativeLibrary.GetExport(cf,"kCFTypeDictionaryKeyCallBacks"),
                NativeLibrary.GetExport(cf,"kCFTypeDictionaryValueCallBacks"));
            if(options==0)throw new IOException("Could not disable the login prompt.");
            var key=CFStringCreateWithCString(0,"UIOption",Utf8);
            var value=CFStringCreateWithCString(0,"NoUI",Utf8);
            CFDictionarySetValue(options,key,value);
            CFRelease(key);
            CFRelease(value);
            return options;
        }
        finally {NativeLibrary.Free(cf);}
    }

    public static string? Connect(SmbFolder share,bool allowMount,bool silent=false)
    {
        // Ask Finder's existing mounts first. In particular, don't trigger
        // another login just to learn that the share is already mounted.
        var existing = Mounted(share);
        if (existing != null || !allowMount) return existing;
        var bytes = Encoding.UTF8.GetBytes(share.Volume.AbsoluteUri);
        var url = CFURLCreateWithBytes(0,bytes,bytes.Length,Utf8,0);
        if (url == 0) throw new IOException("Invalid SMB share address.");
        nint points = 0,options=0;
        try
        {
            // NetAuth presents the system login and can reuse a saved Keychain item.
            if(silent)options=SilentOptions();
            int status = NetFSMountURLSync(url,0,0,0,options,0,out points);
            if(silent && status is not (0 or 17))return null;
            if (status == -128) throw new OperationCanceledException();
            if (status is 0 or 17)
            {
                if (points != 0 && CFArrayGetCount(points) == 1)
                    return ReadString(CFArrayGetValueAtIndex(points,0));
                if (Mounted(share) is {} mounted) return mounted;
            }
            throw new IOException($"Could not connect to the music share (macOS {status}). Check its address and login in File access settings.");
        }
        finally
        {
            if (points != 0) CFRelease(points);
            if (options != 0) CFRelease(options);
            CFRelease(url);
        }
    }
}
