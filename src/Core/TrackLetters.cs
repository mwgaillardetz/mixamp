using System.Text;

namespace Mixamp.Core;

public static class TrackLetters
{
    public static bool Supports(string column) => column.ToLowerInvariant() is
        "" or "title" or "artist" or "artistdisplay" or "album" or "genre" or "filepath" or "format";

    public static string Key(Track track,string column) => column.ToLowerInvariant() switch {
        "artist" => track.AlbumArtistSortKey, "artistdisplay" => track.TrackArtistSortKey,
        "album" => track.Album, "genre" => track.Genre, "filepath" => track.FilePath,
        "format" => track.Format, _ => track.Title
    };

    static void Add(Dictionary<string,int> offsets,string value,int index)
    {
        value=value.TrimStart();
        if(value.Length==0)return;
        var initial=char.ToUpperInvariant(value[0]);
        if(initial>127)initial=char.ToUpperInvariant(value.Normalize(NormalizationForm.FormD)[0]);
        if(initial is >= 'A' and <= 'Z')offsets.TryAdd(initial.ToString(),index);
    }

    public static Dictionary<string,int> FromKeys(IEnumerable<string> keys)
    {
        Dictionary<string,int> offsets=[];
        int index=0;
        foreach(var value in keys)Add(offsets,value,index++);
        return offsets;
    }

    internal static async Task<Dictionary<string,int>> FromPages(string column,Func<int,Task<SongPage>> read,CancellationToken ct)
    {
        Dictionary<string,int> offsets=[];
        for(int start=0;;)
        {
            ct.ThrowIfCancellationRequested();
            var page=await read(start).ConfigureAwait(false);
            foreach(var track in page.Tracks)Add(offsets,track.Id.Length>0 ? Key(track,column) : "",start++);
            if(!page.More || offsets.Count==26)return offsets;
            if(page.Tracks.Count==0)throw new IOException("The track list changed. Refresh the list.");
        }
    }
}

public sealed partial class Library
{
    public async Task<Dictionary<string,int>> SongLetters(string column,bool descending,string search,string searchField,CancellationToken ct)
    {
        if(!TrackLetters.Supports(column))return [];
        var path=SongPath(column,descending,search,searchField);
        if(IsArtistColumn(column))
        {
            bool performer=column.Equals("artistDisplay",StringComparison.OrdinalIgnoreCase);
            var rows=await ArtistOrder(path,false,performer,descending,ct).ConfigureAwait(false);
            return TrackLetters.FromKeys(rows.Select(row=>performer ? row.Performer : row.AlbumArtist));
        }
        if(column.ToLowerInvariant() is "title" or "album")
        {
            var rows=await ReadArtistIndex(path,ct,reportProgress:false).ConfigureAwait(false);
            bool album=column.Equals("album",StringComparison.OrdinalIgnoreCase);
            return TrackLetters.FromKeys(rows.Where(row=>!IsDeleted(row.Id)).Select(row=>album ? row.Album : row.Title));
        }
        return await TrackLetters.FromPages(column,start=>Songs(start,column,descending,search,ct,searchField),ct).ConfigureAwait(false);
    }
}
