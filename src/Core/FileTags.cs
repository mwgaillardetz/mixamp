using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mixamp.Core;

public record Mapping(string ServerRoot, string Share, string? SmbAddress = null)
{
    // Recognizing a Finder mount is not permission to sign into it later.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool MountedOnly { get; init; }

    public static Mapping[] Saved(Store store, Scope scope)
    {
        if (store.Get(scope.Key,"mappings") is string saved)
            return JsonSerializer.Deserialize<Mapping[]>(saved) ?? [];
        var old = JsonSerializer.Deserialize<Mapping>(store.Get(scope.Key,"mount") ?? "null");
        return old == null ? [] : [old];
    }

    public void Save(Store store, Scope scope)
    {
        var maps = Saved(store,scope).Where(m => !m.MapsRoot(ServerRoot)).Append(this);
        store.Set(scope.Key,"mappings",JsonSerializer.Serialize(maps));
    }

    static bool IsSmbUrl(string root) => root.StartsWith("smb://",StringComparison.OrdinalIgnoreCase);
    public static char Separator(string root) => root.StartsWith('/') || IsSmbUrl(root) ? '/' : '\\';

    public bool MapsRoot(string root)
    {
        char separator = Separator(root);
        return string.Equals(ServerRoot.TrimEnd(separator),root.TrimEnd(separator),
            separator == '/' ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    internal static bool Contains(string root,string path)
    {
        char separator = Separator(root);
        return path.StartsWith(root.TrimEnd(separator) + separator,
            separator == '/' ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    public string[] Parts(string path)
    {
        if (!Contains(ServerRoot,path)) throw new IOException("File is outside the music folder.");
        char separator = Separator(ServerRoot);
        var parts = path[(ServerRoot.TrimEnd(separator).Length + 1)..].Split(separator);
        if (IsSmbUrl(ServerRoot))
        {
            parts = parts.Select(Uri.UnescapeDataString).ToArray();
            if (parts.Any(p => p.Contains('\\'))) throw new IOException("Invalid SMB file path.");
        }
        if (parts.Any(p => p is "" or "." or ".." || p.Contains('/') || p.Any(char.IsControl)))
            throw new IOException("Invalid file path.");
        return parts;
    }

    public string ServerPath(params string[] parts)
    {
        char separator = Separator(ServerRoot);
        if (IsSmbUrl(ServerRoot)) parts = parts.Select(Uri.EscapeDataString).ToArray();
        return ServerRoot.TrimEnd(separator) + separator + string.Join(separator,parts);
    }

    public string Renamed(string path, string name)
    {
        var parts = Parts(path);
        parts[^1] = name;
        return ServerPath(parts);
    }

    public static string RootFor(string path, IEnumerable<string> roots) =>
        roots.OrderByDescending(r => r.Length).FirstOrDefault(r => Contains(r,path))
        ?? throw new IOException("Plex did not report a music folder for this file.");

    public static Uri SmbUri(string address)
    {
        // System.Uri normalizes dot segments; validate before that can change
        // the share or move a nested folder outside the reported library.
        if (!IsSmbUrl(address) || address.Any(char.IsControl) || address.Contains('\\') ||
            address.Split('/').Any(s => Uri.UnescapeDataString(s) is "." or "..") ||
            !Uri.TryCreate(address,UriKind.Absolute,out var uri) || uri.Scheme != "smb" ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0 || uri.Segments.Length < 2 ||
            uri.Segments.Skip(1).Select(s => Uri.UnescapeDataString(s.TrimEnd('/'))).Any(s =>
                s is "" or "." or ".." || s.Contains('/') || s.Contains('\\') || s.Any(char.IsControl)))
            throw new IOException("Enter an SMB address such as smb://nas/Music. Enter your login in the system sign-in window.");
        return uri;
    }
}

public static class MappedFiles
{
    public static Mapping Match(string serverPath, IEnumerable<Mapping> mappings) =>
        mappings
            .OrderByDescending(x => x.ServerRoot.Length)
            .FirstOrDefault(x => Mapping.Contains(x.ServerRoot,serverPath))
            ?? throw new IOException("No matching Plex root mapping.");

    public static string ResolveMount(string server, Mapping m)
    {
        var parts = m.Parts(server);
        var root=Path.GetFullPath(m.Share);
        if(!Directory.Exists(root)) throw new IOException("Mount the music share first.");
        string path=root;
        for (var p=new DirectoryInfo(root);p!=null;p=p.Parent)
            if(p.LinkTarget!=null) throw new IOException("Choose a direct mounted path.");
        foreach(var piece in parts)
        {
            path=Path.Combine(path,piece);
            if(new FileInfo(path).LinkTarget != null) throw new IOException("Symbolic links cannot be moved.");
        }
        return path;
    }

    public static string Resolve(string serverPath, IEnumerable<Mapping> mappings, bool allowMissing = false)
    {
        var m = Match(serverPath,mappings);
        var components = m.Parts(serverPath);
        if (
            components.Any(s =>
                s is "" or "." or ".."
                || s.Contains('\\') || s.EndsWith(' ')
                || s.EndsWith('.')
                || s.Any(c => c < 32 || "<>:\"|?*".Contains(c))
                || System.Text.RegularExpressions.Regex.IsMatch(
                    s,
                    @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase
                )
            )
        )
            throw new IOException("Unsafe or ambiguous path component.");
        if (
            !OperatingSystem.IsWindows()
            || !m.Share.StartsWith(@"\\")
            || m.Share.StartsWith(@"\\?")
            || m.Share.StartsWith(@"\\.")
            || m.Share.Contains('/')
            || m.Share[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Length < 2
        )
            throw new IOException("Choose a Windows UNC share.");
        var root = Path.GetFullPath(m.Share).TrimEnd('\\');
        var path = Path.GetFullPath(
            Path.Combine(
                root,
                Path.Combine(components)
            )
        );
        if (!path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Path leaves the configured root.");
        for (string? p = path; p != null; p = Path.GetDirectoryName(p))
        {
            try
            {
                if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Links and junctions are read-only.");
            }
            catch (IOException ex) when (allowMissing && p.Length > root.Length
                && ex is FileNotFoundException or DirectoryNotFoundException) { }
        }
        return path;
    }
}

// Compare native FLAC blocks and encoded frames independently of TagLib's tag model.
public static class FlacGuard
{
    public static string Signature(string path, IEnumerable<string> changed)
    {
        using var s = File.OpenRead(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var omit = changed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        byte[] h = new byte[4];
        s.ReadExactly(h);
        if (!h.AsSpan().SequenceEqual("fLaC"u8))
            throw new IOException("Only native FLAC is writable.");
        int comments = 0;
        while (true)
        {
            s.ReadExactly(h);
            int kind = h[0] & 127,
                len = (h[1] << 16) | (h[2] << 8) | h[3];
            var data = new byte[len];
            s.ReadExactly(data);
            if (kind == 4)
            {
                comments++;
                using var r = new BinaryReader(
                    new MemoryStream(data),
                    new UTF8Encoding(false, true)
                );
                string Field()
                {
                    int n = r.ReadInt32();
                    if (n < 0 || n > r.BaseStream.Length - r.BaseStream.Position)
                        throw new InvalidDataException("Malformed Vorbis comment.");
                    return new UTF8Encoding(false, true).GetString(r.ReadBytes(n));
                }
                Field();
                int n = r.ReadInt32();
                List<string> keep = [];
                for (int i = 0; i < n; i++)
                {
                    var f = Field();
                    var parts = f.Split('=', 2);
                    if (parts.Length != 2)
                        throw new IOException("Invalid Vorbis field.");
                    if (!omit.Contains(parts[0]))
                        keep.Add(parts[0].ToUpperInvariant() + "=" + parts[1]);
                }
                if (r.BaseStream.Position != len)
                    throw new IOException("Unknown FLAC comment variant.");
                foreach (var f in keep.Order(StringComparer.Ordinal))
                {
                    var bytes = Encoding.UTF8.GetBytes(f);
                    hash.AppendData(BitConverter.GetBytes(bytes.Length));
                    hash.AppendData(bytes);
                }
            }
            else if (kind != 1)
            {
                hash.AppendData([(byte)kind]);
                hash.AppendData(BitConverter.GetBytes(len));
                hash.AppendData(data);
            }
            if ((h[0] & 128) != 0)
                break;
        }
        if (comments != 1)
            throw new IOException("Only a single Vorbis comment block is writable.");
        byte[] buf = new byte[65536];
        int count;
        while ((count = s.Read(buf)) > 0)
            hash.AppendData(buf, 0, count);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static void EditCopy(string path, Dictionary<string, string> changes)
    {
        var before = Signature(path, changes.Keys);
        using (var file = TagLib.File.Create(path))
        {
            var tag =
                file.GetTag(TagLib.TagTypes.Xiph) as TagLib.Ogg.XiphComment
                ?? throw new IOException("Unsupported FLAC tags.");
            foreach (var (field, v) in changes)
            {
                if (
                    field
                    is not (
                        "TITLE"
                        or "ARTIST"
                        or "ALBUM"
                        or "ALBUMARTIST"
                        or "GENRE"
                        or "DATE"
                        or "DISCNUMBER"
                        or "TRACKNUMBER"
                    )
                )
                    throw new ArgumentException("Unsupported tag.");
                if (v == "")
                    tag.RemoveField(field);
                else
                    tag.SetField(field, v);
            }
            file.Save();
        }
        using (var file = TagLib.File.Create(path))
        {
            var tag = (TagLib.Ogg.XiphComment)file.GetTag(TagLib.TagTypes.Xiph);
            foreach (var (k, v) in changes)
                if (!tag.GetField(k).SequenceEqual(v == "" ? Array.Empty<string>() : [v]))
                    throw new IOException("FLAC verification failed for " + k);
        }
        if (Signature(path, changes.Keys) != before)
            throw new IOException(
                "Encoded frames or unrelated tags changed. The original was retained."
            );
    }
}
