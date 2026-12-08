namespace Mixamp.Core;

public static class ShareDiscovery
{
    // A Plex mount such as /volume1/Music may be exported as Music, or below Media.
    public static IEnumerable<Mapping> Candidates(string root, IEnumerable<string> shares)
    {
        var parts = root.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p is "." or "..")) yield break;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var share in shares)
        {
            if (seen.Add(share.TrimEnd('\\'))) yield return new(root, share.TrimEnd('\\'));
            for (int start = 0; start < parts.Length; start++)
            {
                if (parts.Skip(start).Any(p => p.IndexOfAny([':', '*', '?', '"', '<', '>', '|']) >= 0)) continue;
                string candidate = share.TrimEnd('\\') + "\\" + string.Join("\\", parts.Skip(start));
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
