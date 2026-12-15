using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mixamp.Core;

public sealed partial class Library
{
    // Prefer fresh opening tracks while retaining every entry, including playlist duplicates.
    public int[] ShuffleOrder(Store store, string source, IReadOnlyList<string> ids)
    {
        if (ids.Count == 0) throw new IOException("No tracks are available to shuffle.");
        string key = "shuffle:" + source;
        var recent = JsonSerializer.Deserialize<List<string>>(store.Get(scope.Key,key) ?? "[]") ?? [];
        var order = Enumerable.Range(0,ids.Count).ToArray();
        Random.Shared.Shuffle(order);
        int capacity = Math.Clamp(ids.Distinct().Count()/2,1,24);
        var previous = recent.TakeLast(capacity).ToHashSet();
        order = order.OrderBy(i => previous.Contains(ids[i])).ToArray();
        foreach (string id in order.Select(i => ids[i]).Distinct().Take(Math.Clamp(capacity/2,1,5)))
        {
            recent.Remove(id);
            recent.Add(id);
        }
        store.Set(scope.Key,key,JsonSerializer.Serialize(recent.TakeLast(capacity)));
        return order;
    }

    public List<Track> ShuffleTracks(Store store,string source,IReadOnlyList<Track> tracks) =>
        ShuffleOrder(store,source,tracks.Select(t=>t.Id).ToArray()).Select(i=>tracks[i]).ToList();

    public async Task<List<Track>> ShuffleCollection(Store store,string kind,string id,CancellationToken ct=default)
    {
        List<Track> tracks = [];
        if (kind == "playlist")
        {
            int offset = 0;
            while (true)
            {
                var page = await PlaylistTracks(id,offset,ct,512);
                tracks.AddRange(page.Tracks);
                if (!page.More) break;
                offset = page.End;
            }
        }
        else
        {
            var filter = kind switch {
                "library" => "",
                "artist" when id.Length > 0 => "&artist.id=" + E(id),
                _ => throw new IOException("Choose a library artist to shuffle.")
            };
            var trackCount = store.GeneratedTrackCount;
            var page = await api.Call($"/library/sections/{E(scope.Library)}/all?type=10{filter}&sort=random&X-Plex-Container-Size={trackCount}",ct:ct);
            tracks.AddRange(page.Items("Metadata").Select(Track.Read).Where(t=>t.Id!="" && (kind!="artist" || t.ArtistId==id)).Take(trackCount));
        }
        return ShuffleTracks(store,kind+":"+id,tracks);
    }

    public async Task<(RadioOption Station,JsonNode Queue)> ShuffleRadio(Store store,IReadOnlyList<RadioOption> stations,int? trackCount=null)
    {
        int count=trackCount.HasValue ? Store.CheckTrackCount(trackCount.Value) : store.GeneratedTrackCount;
        if(stations.Count==0)throw new IOException("No radio stations are available.");
        var options = stations.Where(s=>s.Kind=="station").ToArray();
        if(options.Length==0)options=stations.ToArray();
        var order=ShuffleOrder(store,"stations",options.Select(s=>s.Name).ToArray());
        foreach(var i in order)
        {
            var option=options[i];
            if(option.Kind=="station")return (option,await StartRadio(option,[],null,count));
            var choices=await RadioChoices(option,null);
            if(choices.Count>0)return (option,await StartRadio(option,[choices[Random.Shared.Next(choices.Count)].Id],null,count));
        }
        throw new IOException("No radio choices are available.");
    }
}
