using System.Runtime.InteropServices;
using System.Text;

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

    static string ReadString(nint value)
    {
        var bytes = new byte[checked((int)CFStringGetLength(value) * 4 + 1)];
        if (CFStringGetCString(value,bytes,bytes.Length,Utf8) == 0) throw new IOException("Could not read the mounted volume path.");
        return Encoding.UTF8.GetString(bytes,0,Array.IndexOf(bytes,(byte)0));
    }

    // macOS can report EEXIST when Finder has already mounted the share. Match the
    // remote URL since different servers can both have a volume named "Music".
    static bool Matches(string path,Uri share)
    {
        var bytes = Encoding.UTF8.GetBytes(path);
        var local = CFURLCreateFromFileSystemRepresentation(0,bytes,bytes.Length,1);
        if (local == 0) return false;
        try
        {
            var remote = NetFSCopyURLForRemountingVolume(local);
            if (remote == 0) return false;
            try
            {
                return Uri.TryCreate(ReadString(CFURLGetString(remote)),UriKind.Absolute,out var mounted) &&
                    mounted.Scheme == share.Scheme && string.Equals(mounted.IdnHost,share.IdnHost,StringComparison.OrdinalIgnoreCase) && mounted.Port == share.Port &&
                    mounted.AbsolutePath.TrimEnd('/') == share.AbsolutePath.TrimEnd('/');
            }
            finally { CFRelease(remote); }
        }
        finally { CFRelease(local); }
    }

    public static string Connect(Uri share)
    {
        var bytes = Encoding.UTF8.GetBytes(share.AbsoluteUri);
        var url = CFURLCreateWithBytes(0,bytes,bytes.Length,Utf8,0);
        if (url == 0) throw new IOException("Invalid SMB share address.");
        nint points = 0;
        try
        {
            // NetAuth presents the system login and can reuse a saved Keychain item.
            int status = NetFSMountURLSync(url,0,0,0,0,0,out points);
            if (status == -128) throw new OperationCanceledException();
            if (status is 0 or 17)
            {
                if (points != 0 && CFArrayGetCount(points) == 1)
                    return ReadString(CFArrayGetValueAtIndex(points,0));
                foreach (var disk in DriveInfo.GetDrives())
                    if (Matches(disk.Name,share)) return disk.Name;
            }
            throw new IOException($"Could not connect to the music share (macOS {status}). Check its address and login in File access settings.");
        }
        finally
        {
            if (points != 0) CFRelease(points);
            CFRelease(url);
        }
    }
}
