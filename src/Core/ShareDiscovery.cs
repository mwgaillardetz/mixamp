namespace Mixamp.Core;

public static class ShareDiscovery
{
    // A Plex mount such as /volume1/Music may be exported as Music, or below Media.
    public static IEnumerable<Mapping> Candidates(string root, IEnumerable<string> shares) =>
        Candidates(root, shares, '\\');

    public static IEnumerable<Mapping> MountedCandidates(string root, IEnumerable<string> mounts) =>
        Candidates(root, mounts, Path.DirectorySeparatorChar);

    static IEnumerable<Mapping> Candidates(string root, IEnumerable<string> shares, char separator)
    {
        var parts = root.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p is "." or "..")) yield break;
        var seen = new HashSet<string>(separator == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var share in shares)
        {
            string folder = share.TrimEnd(separator);
            if (seen.Add(folder)) yield return new(root, folder);
            for (int start = 0; start < parts.Length; start++)
            {
                if (parts.Skip(start).Any(p => p.IndexOfAny([':', '*', '?', '"', '<', '>', '|']) >= 0)) continue;
                string candidate = folder + separator + string.Join(separator, parts.Skip(start));
                if (seen.Add(candidate)) yield return new(root, candidate);
            }
        }
    }

    public static bool Matches(Mapping map, IEnumerable<Track> tracks)
    {
        var parts = tracks.SelectMany(t => t.Parts).DistinctBy(p => p.File).ToArray();
        if (parts.Length == 0) return false;
        try
        {
            foreach (var part in parts)
            {
                var file = new FileInfo(MappedFiles.ResolveMount(part.File, map));
                if (part.Size <= 0 || file.Length != part.Size) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }
    }
}
