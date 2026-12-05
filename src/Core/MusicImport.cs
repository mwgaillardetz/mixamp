using System.Text.Json.Nodes;

namespace Mixamp.Core;

public static class MusicImport
{
    public static readonly string[] Extensions = [".mp3", ".flac", ".m4a", ".aac", ".ogg", ".opus", ".wav", ".aif", ".aiff", ".wma"];

    public static string[] Roots(JsonNode section) => section.Objects("Location").Select(l => l.Str("path"))
        .Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToArray();

    public static string? SavedFolder(Store store, Scope scope, string root, IEnumerable<Mapping> mappings)
    {
        var mapped = mappings.FirstOrDefault(m => m.ServerRoot.TrimEnd('/', '\\') == root.TrimEnd('/', '\\'));
        return store.Get(scope.Key, "import-folder:" + root) ?? mapped?.Share;
    }

    public sealed record Result(int Copied, int Existing, List<string> Errors, string Scan)
    {
        public string Summary => $"{Copied} imported · {Existing} skipped (name exists) · {Errors.Count} failed" +
            (Scan.Length == 0 ? "." : ". " + Scan);
    }

    public static async Task<Result> Run(Plex api, Scope scope, string serverRoot, string folder, string[] files,
        Action<int, string> progress, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            throw new IOException("The music folder is unavailable. Mount the share and try again.");

        int copied = 0, existing = 0;
        List<string> errors = [];
        bool canceled = false;
        string[]? commonFolder = null;
        foreach (var file in files)
        {
            if (ct.IsCancellationRequested) { canceled = true; break; }
            var name = Path.GetFileName(file);
            progress(copied + existing + errors.Count + 1, name);
            try
            {
                var (added, directory) = await Task.Run(() => Copy(file, folder, ct), ct).ConfigureAwait(false);
                if (added) copied++; else existing++;
                var relative = Path.GetRelativePath(folder, directory);
                var parts = relative == "." ? [] : relative.Split(Path.DirectorySeparatorChar);
                commonFolder = commonFolder == null ? parts : commonFolder.Zip(parts)
                    .TakeWhile(pair => pair.First == pair.Second).Select(pair => pair.First).ToArray();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { canceled = true; break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TagLib.CorruptFileException or TagLib.UnsupportedFormatException)
            {
                errors.Add($"{name} — {ex.Message}");
            }
        }
        string scan = "";
        if (commonFolder != null)
        {
            try
            {
                char separator = serverRoot.Contains('\\') ? '\\' : '/';
                string scanPath = commonFolder.Length == 0 ? serverRoot :
                    serverRoot.TrimEnd(separator) + separator + string.Join(separator, commonFolder);
                await api.Call("/library/sections/" + Plex.E(scope.Library) + "/refresh?path=" + Plex.E(scanPath), ct: ct);
                scan = "Plex scan requested.";
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    await Task.Delay(attempt == 0 ? 1000 : 1500, ct);
                    var sections = await api.Call("/library/sections", ct: ct);
                    var section = sections.Objects("Directory").FirstOrDefault(d => d.Str("key") == scope.Library);
                    if (section?.Str("refreshing").ToLowerInvariant() is not ("1" or "true")) break;
                    if (attempt == 9) scan = "Plex is still scanning. Choose Library → Sync when it finishes.";
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or ObjectDisposedException)
            {
                scan = scan.Length == 0 ? "Plex scan could not be confirmed. Run Scan Library Files in Plex." :
                    "Plex scan requested. Choose Library → Sync after indexing.";
            }
        }
        if (canceled) scan = ("Import stopped. " + scan).TrimEnd();
        return new(copied, existing, errors, scan);
    }

    static async Task<(bool Added, string Directory)> Copy(string source, string root, CancellationToken ct)
    {
        var extension = Path.GetExtension(source);
        if (!Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            throw new IOException("Unsupported audio format.");
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        using var audio = TagLib.File.Create(source);
        if (!audio.Properties.MediaTypes.HasFlag(TagLib.MediaTypes.Audio))
            throw new IOException("This file has no audio track.");

        string folder = root;
        string artist = audio.Tag.FirstAlbumArtist ?? audio.Tag.FirstPerformer ?? "";
        foreach (var tag in new[] { artist, audio.Tag.Album ?? "" })
        {
            var part = PortableName(tag);
            if (part.Length == 0) continue;
            folder = Path.Combine(folder, part);
            if (new DirectoryInfo(folder).LinkTarget != null)
                throw new IOException("The album folder is a symbolic link.");
            Directory.CreateDirectory(folder);
        }
        var stem = PortableName(Path.GetFileNameWithoutExtension(source));
        if (stem.Length == 0) throw new IOException("The audio file needs a name.");
        var target = Path.Combine(folder, stem + extension);
        if (File.Exists(target)) return (false, folder);
        string temp = Path.Combine(folder, ".mixamp-" + Guid.NewGuid().ToString("N") + ".tmp");
        var staging = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        try
        {
            using (staging)
                await input.CopyToAsync(staging, ct);
            ct.ThrowIfCancellationRequested();
            try { File.Move(temp, target, overwrite: false); }
            catch (IOException) when (File.Exists(target)) { return (false, folder); }
            return (true, folder);
        }
        finally { File.Delete(temp); }
    }

    internal static string PortableName(string value)
    {
        var name = string.Concat(value.Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c)).Trim().Trim(' ', '.');
        if (System.Text.RegularExpressions.Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase)) name = "_" + name;
        return name;
    }
}
