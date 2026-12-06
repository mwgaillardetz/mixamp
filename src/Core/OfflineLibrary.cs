using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mixamp.Core;

public sealed record OfflinePlaylist(string Id, string Name, string[] Tracks);
public sealed record OfflineTrack(Track Track, Cue Cue, string File, long Bytes, bool SavedIndividually=false);

public sealed class OfflineLibrary(Store store, Scope scope)
{
    readonly string folder = Path.Combine(store.DownloadFolder, Key(scope.Key));
    static string Key(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    string Index(string kind,string id) => Path.Combine(folder,kind+"-"+Key(id)+".json");
    static T Read<T>(string file) => JsonSerializer.Deserialize<T>(File.ReadAllText(file)) ?? throw new IOException("Unreadable download index.");
    IEnumerable<T> Entries<T>(string kind) => Directory.Exists(folder)
        ? Directory.EnumerateFiles(folder,kind+"-*.json").Select(Read<T>) : [];
    static void Publish<T>(string path,T value)
    {
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try { File.WriteAllText(temp,JsonSerializer.Serialize(value)); File.Move(temp,path,true); }
        finally { File.Delete(temp); }
    }
    sealed record PendingFile(string TrackId,string Created,string? Previous);
    string PendingPath => Path.Combine(folder,"pending.json");

    void FinishPending()
    {
        if(!File.Exists(PendingPath))return;
        var pending=Read<PendingFile>(PendingPath);
        var saved=ReadTrack(pending.TrackId);
        foreach(var name in new[]{pending.Created,pending.Previous})
            if(name!=null && name==Path.GetFileName(name) && name!=Path.GetFileName(saved?.File))
                File.Delete(Path.Combine(folder,name));
        File.Delete(PendingPath);
    }

    FileStream Lock()
    {
        Directory.CreateDirectory(folder);
        FileStream writer;
        try { writer=new FileStream(Path.Combine(folder,"write.lock"),FileMode.OpenOrCreate,FileAccess.Write,FileShare.None); }
        catch(IOException ex){throw new IOException("Could not start writing downloads. Check available disk space and whether another download is running.",ex);}
        try { FinishPending(); return writer; }
        catch { writer.Dispose(); throw; }
    }

    public bool HasTracks => Directory.Exists(folder) && Directory.EnumerateFiles(folder,"track-*.json").Any();
    public HashSet<string> AvailableIds()
    {
        var ids=new HashSet<string>(StringComparer.Ordinal);
        foreach(var entry in Entries<OfflineTrack>("track"))
            if(Path.GetFileName(entry.File)==entry.File && HasMedia(entry with {File=Path.Combine(folder,entry.File)}))
                ids.Add(entry.Track.Id);
        return ids;
    }

    public OfflinePlaylist[] Playlists() => Entries<OfflinePlaylist>("list").OrderBy(p=>p.Name).ToArray();
    public Track[] Tracks(string playlist="")
    {
        if(playlist.Length==0)return Entries<OfflineTrack>("track").Select(e=>e.Track).OrderBy(t=>t.Title).ToArray();
        var list=Read<OfflinePlaylist>(Index("list",playlist));
        var tracks=Entries<OfflineTrack>("track").ToDictionary(e=>e.Track.Id,e=>e.Track);
        return list.Tracks.Where(tracks.ContainsKey).Select(id=>tracks[id]).ToArray();
    }
    OfflineTrack? ReadTrack(string id)
    {
        var path=Index("track",id);
        if(!File.Exists(path))return null;
        var saved=Read<OfflineTrack>(path);
        if(saved.Track.Id!=id || Path.GetFileName(saved.File)!=saved.File)throw new IOException("Invalid downloaded track.");
        return saved with {File=Path.Combine(folder,saved.File)};
    }

    static bool HasMedia(OfflineTrack saved)
    {
        var file=new FileInfo(saved.File);
        return file.Exists && file.Length==saved.Bytes;
    }

    public OfflineTrack? Get(string id)
    {
        var entry=ReadTrack(id);
        return entry!=null && HasMedia(entry) ? entry : null;
    }

    public async Task<int> Download(Plex api,IEnumerable<string> selected,string playlist,string name,
        Action<string> progress,CancellationToken ct)
    {
        if(api.IsRelay)throw new IOException("Downloads need a direct connection to Plex. Check Remote Access or use the local network.");
        using var writer=Lock();
        var library=new Library(api,scope);
        var ids=selected.ToList();
        var listFile=Index("list",playlist);
        var previous=playlist.Length>0 && File.Exists(listFile) ? Read<OfflinePlaylist>(listFile) : null;
        if(playlist.Length>0)
        {
            progress("Reading playlist…");
            var view=new PlaylistBrowser(library,playlist);
            for(int offset=0;;)
            {
                var page=await view.Read(offset,ct:ct);
                if(page.Tracks.Any(t=>t.Id.Length==0))throw new IOException("This playlist contains an unavailable entry.");
                ids.AddRange(page.Tracks.Select(t=>t.Id));
                if(!page.More)break;
                if(page.Tracks.Count==0)throw new IOException("Plex returned an incomplete playlist.");
                offset+=page.Tracks.Count;
            }
        }
        var unique=ids.Distinct().ToArray();
        if(unique.Length==0 && playlist.Length==0)throw new IOException("Select tracks to download.");
        for(int i=0;i<unique.Length;i++)
        {
            ct.ThrowIfCancellationRequested();
            var t=await api.Fresh(unique[i],ct);
            if(t.LibraryId!=scope.Library || t.Parts.Length!=1 || t.Parts[0].Key.Length==0)
                throw new IOException($"Cannot download {t.Title} from this music library.");
            progress($"Downloading {i+1} of {unique.Length} · {t.Title}");
            var part=t.Parts[0];
            var old=ReadTrack(t.Id);
            var cue=await library.PlaybackCue(store,t,ct);
            if(old!=null && old.Track.Identity==t.Identity && HasMedia(old))
            {
                Publish(Index("track",t.Id),old with {Track=t,Cue=cue,File=Path.GetFileName(old.File),SavedIndividually=old.SavedIndividually || playlist.Length==0});
                continue;
            }
            var ext=Path.GetExtension(part.File).ToLowerInvariant();
            if(ext.Length is <2 or >10 || !ext.Skip(1).All(char.IsAsciiLetterOrDigit))ext=".audio";
            var dest=Path.Combine(folder,Guid.NewGuid().ToString("N")+ext);
            Publish(PendingPath,new PendingFile(t.Id,Path.GetFileName(dest),Path.GetFileName(old?.File)));
            try
            {
                long length;
                await using(var file=new FileStream(dest,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    await api.CopyOriginal(part.Key+"?download=1",file,ct);
                    length=file.Length;
                }
                ct.ThrowIfCancellationRequested();
                Publish(Index("track",t.Id),new OfflineTrack(t,cue,Path.GetFileName(dest),length,playlist.Length==0 || old?.SavedIndividually==true));
            }
            finally { FinishPending(); }
        }
        if(playlist.Length>0)
        {
            Publish(listFile,new OfflinePlaylist(playlist,name,ids.ToArray()));
            if(previous!=null)RemoveUnreferenced(previous.Tracks.Except(ids));
        }
        return unique.Length;
    }

    public void RemovePlaylist(string id)
    {
        using var writer=Lock();
        var path=Index("list",id);
        var list=Read<OfflinePlaylist>(path);
        File.Delete(path);
        RemoveUnreferenced(list.Tracks);
    }

    void RemoveUnreferenced(IEnumerable<string> candidates)
    {
        var keep=Playlists().SelectMany(list=>list.Tracks).ToHashSet();
        foreach(var id in candidates.Distinct().Where(id=>!keep.Contains(id)))
            if(ReadTrack(id) is { SavedIndividually:false } entry)
            {
                File.Delete(entry.File);
                File.Delete(Index("track",id));
            }
    }

    public void Remove(IEnumerable<string> ids)
    {
        using var writer=Lock();
        var removed=ids.ToHashSet();
        foreach(var id in removed)
        {
            var track=ReadTrack(id);
            if(track!=null)File.Delete(track.File);
            File.Delete(Index("track",id));
        }
        foreach(var list in Playlists().Where(p=>p.Tracks.Any(removed.Contains)))
            Publish(Index("list",list.Id),list with {Tracks=list.Tracks.Where(id=>!removed.Contains(id)).ToArray()});
    }
}
