using System.Text.Json;
using Mixamp.Core;

namespace Mixamp;

sealed partial class MacLibrary
{
    sealed class EditActivity(string id,TrackMetadata metadata)
    {
        readonly Queue<string> steps = new();
        public string Id { get; } = id;
        public TrackMetadata Metadata { get; } = metadata;
        public Dictionary<string,string> Paths { get; } = new();
        public int Files { get; private set; }
        public int Moved { get; private set; }
        public void Report(string text)
        {
            lock (steps)
            {
                if (steps.Count == 64) steps.Dequeue();
                steps.Enqueue(text);
            }
        }
        public string[] Steps() { lock (steps) return steps.ToArray(); }
        public string Current(Track t) => $"{Files+1} of {Metadata.Count} · {t.Title}";
        public void Committed(Track t,ArtistRelocation? move)
        {
            Files++;
            Paths[t.Id] = move?.To ?? t.FilePath;
            if (move != null) Moved++;
            Report(move == null ? $"Saved tags at the existing path · {t.FilePath}" : $"Moved · {move.To}");
        }
        public string FileResult => $"Saved tags in {Files} {(Files == 1 ? "file" : "files")}. Moved {Moved}.";
    }
    volatile EditActivity? lastEdit;

    async Task<object> SaveEdit(Request r,bool files)
    {
        if (editor == null || editorId != r.Id) throw new IOException("Reopen the metadata editor.");
        var patch = JsonSerializer.Deserialize<Dictionary<string,string>>(r.Value) ?? throw new IOException("Missing metadata.");
        var tags = files ? patch : TrackMetadata.ArtistTags(patch);
        var activity = new EditActivity(r.Id,editor);
        lastEdit = activity;
        try
        {
            if (tags != null)
            {
                activity.Report("Checking access to the music folder…");
                EnsureFolders(editor.Tracks);
                activity.Report("Checking source files and destination folders…");
            }
            MoveCheck? check=null;
            try
            {
                if (files) await SaveFileTags(editor.Tracks,patch,activity);
                else await editor.Save(store,patch,writeTags:tags == null ? null :
                    (track,batch,move) => WriteFileTags(track,tags,batch,move,activity),progress:activity.Report);
            }
            finally
            {
                var artist=tags?.GetValueOrDefault("ALBUMARTIST");
                if (activity.Moved>0 || artist!=null && activity.Files>0)
                {
                    activity.Report("Checking the destination and the old Plex entry…");
                    check = await editor.VerifyArtist(artist,activity.Paths,report:activity.Report);
                    await browse!.Library.UpdateArtistIndex(check.Updated);
                    activity.Report(check.Message);
                }
            }
            var message = tags == null ? $"Saved Plex metadata for {editor.Count} {(editor.Count == 1 ? "track" : "tracks")}." : activity.FileResult;
            if(check!=null)message+=" "+check.Message;
            return new { message, pending=check?.Confirmed==false, indexed=check!=null, updated=check?.Updated, steps=activity.Steps() };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException or TagLib.CorruptFileException or TagLib.UnsupportedFormatException)
        {
            var reason = ex is OperationCanceledException ? "The request to Plex timed out." : ex.Message;
            if (activity.Files > 0) reason = activity.FileResult + " " + reason;
            throw new IOException(reason,ex);
        }
    }
}
