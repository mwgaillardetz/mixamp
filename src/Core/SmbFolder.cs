using System.Net;

namespace Mixamp.Core;

// Plex reports the library folder, which may be several directories below
// the exported volume. Keep the original Plex root for moves and rescans.
public sealed class SmbFolder
{
    public Uri Address { get; }
    public Uri Volume { get; }
    readonly string[] parts;

    public SmbFolder(string address)
    {
        Address = Mapping.SmbUri(address);
        parts = Address.Segments.Skip(1).Select(s => Uri.UnescapeDataString(s.TrimEnd('/'))).ToArray();
        Volume = new Uri(Address.GetLeftPart(UriPartial.Authority) + "/" + Address.Segments[1].TrimEnd('/'));
    }

    public static SmbFolder? FromRoot(string root)
    {
        if (root.StartsWith("smb://", StringComparison.OrdinalIgnoreCase)) return new(root);
        if (!root.StartsWith(@"\\", StringComparison.Ordinal) && !root.StartsWith("//", StringComparison.Ordinal))
            return null;
        char separator = root[0];
        var names = root[2..].TrimEnd(separator).Split(separator);
        if (names.Length < 2 || Uri.CheckHostName(names[0]) is not (UriHostNameType.Dns or UriHostNameType.IPv4) ||
            names.Any(s => string.IsNullOrWhiteSpace(s) || s is "." or ".." || s.Any(char.IsControl) ||
                s.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0))
            throw new IOException("Plex reported an invalid network folder.");
        // UNC names are literal text: a percent sign is part of the filename.
        return new("smb://" + names[0] + "/" + string.Join("/", names.Skip(1).Select(Uri.EscapeDataString)));
    }

    // Do not initiate automatic logins to arbitrary hosts named by shared
    // libraries. Saved mappings and an explicit user choice are separate.
    public bool CanAutoConnect(bool owned)
    {
        if (!owned || Port(Address) != 445) return false;
        string host = Address.IdnHost;
        if (!IPAddress.TryParse(host, out var ip))
            return !host.Contains('.') || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase);
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return ip.IsIPv6UniqueLocal || ip.IsIPv6LinkLocal ||
            ip.GetAddressBytes() is [10, _, _, _] or [192, 168, _, _] or [172, >=16 and <=31, _, _] or [169, 254, _, _];
    }

    public string WindowsPath()
    {
        if (Port(Address) != 445 || Address.HostNameType == UriHostNameType.IPv6)
            throw new IOException("Use a Windows SMB hostname and the standard SMB port.");
        if (parts.Any(s => s.EndsWith('.') || s.EndsWith(' ') || s.IndexOfAny([':', '*', '?', '"', '<', '>', '|']) >= 0))
            throw new IOException("The SMB folder is not a valid Windows path.");
        return @"\\" + Address.Host + @"\" + string.Join("\\", parts);
    }

    static int Port(Uri url) => url.IsDefaultPort ? 445 : url.Port;

    public bool IsVolume(Uri mounted) =>
        mounted.Scheme == Volume.Scheme &&
        string.Equals(mounted.IdnHost, Volume.IdnHost, StringComparison.OrdinalIgnoreCase) &&
        Port(mounted) == Port(Volume) &&
        string.Equals(Uri.UnescapeDataString(mounted.AbsolutePath.TrimEnd('/')), "/" + parts[0],
            StringComparison.OrdinalIgnoreCase);

    public Mapping AtMount(string root, string mount)
    {
        string folder = Path.TrimEndingDirectorySeparator(mount);
        foreach (var part in parts.Skip(1))
        {
            folder = Path.Combine(folder, part);
            if (new DirectoryInfo(folder).LinkTarget != null) throw new IOException("Choose a direct mounted path.");
        }
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            throw new IOException("The music folder was not found on that share.");
        return new(root, folder, Address.AbsoluteUri);
    }
}
