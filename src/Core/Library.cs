using System.Text.Json.Nodes;

namespace Mixamp.Core;

public sealed partial class Library(Plex api, Scope scope)
{
    static string E(string value) => Plex.E(value);

    // Album edits can change inherited track fields without changing the track timestamp.
    static string Revision(JsonNode n) => n.Num("updatedAt") == 0 ? "" :
        System.Text.Json.JsonSerializer.Serialize(new[] { n.Str("updatedAt"), n.Str("title"),
            n.Str("grandparentTitle"), n.Str("parentTitle"), n.Str("originalTitle"),
            n.Str("grandparentRatingKey"), n.Str("parentRatingKey"), n.Str("parentIndex"),
            n.Str("index"), n.Str("year"), n.Str("duration"), n["Genre"]?.ToJsonString() ?? "", n.Str("addedAt") });

    public async Task<bool> Sync(Store store, Func<Task> firstPage, CancellationToken ct,
        Action<int,int,bool>? progress = null)
    {
        var missing = await Task.Run(() => store.Revisions(scope), ct);
        bool incremental = missing.Count > 0, changed = false;
        bool lightweight = missing.Values.Any(v => v.StartsWith('['));
        int pageSize = incremental ? 1024 : 256;
        int offset = 0, expected = -1;
        HashSet<string> seen = [];
        progress?.Invoke(0, expected, incremental);
        while (true)
        {
            string path = $"/library/sections/{E(scope.Library)}/all?type=10&sort=id&X-Plex-Container-Start={offset}&X-Plex-Container-Size={pageSize}";
            var response = await api.Call(path + (lightweight ? "&excludeElements=Media" : ""), ct: ct);
            if (response["offset"] != null && response.Num("offset") != offset)
                throw new IOException("Plex returned a different page.");
            if (response["totalSize"] != null)
            {
                int total = checked((int)response.Num("totalSize"));
                if (expected >= 0 && expected != total)
                    throw new IOException("Library changed during sync. Sync again.");
                expected = total;
            }
            var page = response.Items("Metadata").ToArray();
            var ids = page.Select(n => n.Str("ratingKey")).ToArray();
            if (ids.Any(id => id.Length == 0 || !seen.Add(id)) || page.Length == 0 && expected > offset)
                throw new IOException("Incomplete Plex page.");
            var versions = page.Select(Revision).ToArray();
            bool NeedsMedia(int i) => page[i]["Media"] == null && (versions[i].Length == 0 ||
                !missing.TryGetValue(ids[i], out var prior) || versions[i] != prior);
            if (lightweight && Enumerable.Range(0,page.Length).Any(NeedsMedia))
            {
                var full = await api.Call(path, ct: ct);
                page = full.Items("Metadata").ToArray();
                if (!page.Select(n => n.Str("ratingKey")).SequenceEqual(ids))
                    throw new IOException("Library changed during sync. Sync again.");
                versions = page.Select(Revision).ToArray();
            }
            // Tracks without timestamps need their media for the content hash. Request it up
            // front on the next page, then switch back when a page has reliable timestamps.
            lightweight = incremental && Array.TrueForAll(versions, v => v.Length > 0);
            Dictionary<string,string> revisions = [];
            List<Track> updates = [];
            for (int i = 0; i < page.Length; i++)
            {
                var n = page[i];
                string id = ids[i], version = versions[i];
                missing.Remove(id, out var prior);
                if (version.Length > 0 && version == prior) continue;
                var track = Track.Read(n);
                if (version.Length == 0)
                    version = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(track)));
                if (version == prior) continue;
                updates.Add(track);
                revisions.Add(id, version);
            }
            if (updates.Count > 0)
            {
                await Task.Run(() => store.Page(scope, updates, "", revisions), ct);
                changed = true;
            }
            if (offset == 0) await firstPage();
            offset += page.Length;
            progress?.Invoke(offset, expected, incremental);
            if (page.Length == 0 || offset == expected) break;
            if (expected >= 0 && offset > expected || expected < 0 && response["offset"] == null)
                throw new IOException("Server pagination could not be verified.");
        }
        ct.ThrowIfCancellationRequested();
        if (expected == seen.Count && missing.Count > 0)
        {
            await Task.Run(() => store.RemoveMissing(scope, missing, ct), ct);
            changed = true;
        }
        return changed;
    }

    public async Task<AlbumCover> ReadAlbumCover(string albumId, CancellationToken ct)
    {
        var result = await api.Call("/library/metadata/" + Plex.E(albumId), ct: ct);
        var album = result.Items("Metadata").FirstOrDefault(n => n.Str("ratingKey") == albumId && n.Str("type") == "album")
            ?? throw new IOException("Plex could not find the playing album.");
        var section = album.Str("librarySectionID");
        if (section != "" && section != scope.Library) throw new IOException("The album belongs to another library.");
        return new(album.Str("title"), album.Str("parentTitle"), Track.CleanKey(album.Str("thumb")));
    }

    public async Task<AlbumSong[]> ReadAlbumSongs(string albumId, CancellationToken ct)
    {
        var tracks = await WholeAlbum("/library/metadata/" + Plex.E(albumId) + "/children", albumId, ct);
        return tracks.Where(t=>!IsDeleted(t.Id)).OrderBy(t => t.Disc).ThenBy(t => t.Number)
            .Select(t => new AlbumSong(t.Id, t.Title, t.Disc, t.Number, t.Length)).ToArray();
    }

    public async Task<Track[]> ReadAlbumQueue(string albumId, CancellationToken ct)
    {
        var tracks = await WholeAlbum("/library/metadata/" + Plex.E(albumId) + "/children", albumId, ct, includeMedia:true);
        return tracks.Where(t=>!IsDeleted(t.Id)).OrderBy(t => t.Disc).ThenBy(t => t.Number).ToArray();
    }

    async Task<List<Track>> WholeAlbum(string path, string? displayAlbum = null, CancellationToken ct = default, bool includeMedia = false)
    {
        List<Track> tracks = [];
        int? expected = null;
        while (true)
        {
            var response = await api.Call(
                path + "?X-Plex-Container-Start=" + tracks.Count + "&X-Plex-Container-Size=256"
                    + (displayAlbum == null || includeMedia ? "" : "&excludeElements=Media"), ct: ct
            );
            var page = response.Items("Metadata").Select(Track.Read).ToList();
            if (response["offset"] != null && response.Num("offset") != tracks.Count)
                throw new IOException("Album page changed during review.");
            if (response["totalSize"] != null)
            {
                int total = checked((int)response.Num("totalSize"));
                if (expected.HasValue && total != expected)
                    throw new IOException("Album size changed during review.");
                expected = total;
            }
            foreach (var track in page)
            {
                var section = track.LibraryId != "" ? track.LibraryId : response.Str("librarySectionID");
                if (section != scope.Library && (displayAlbum == null || section != ""))
                    throw new IOException("Album scope could not be verified.");
                if (displayAlbum != null && track.AlbumId != displayAlbum)
                    throw new IOException("The playing album changed.");
            }
            tracks.AddRange(page);
            if (expected == tracks.Count || expected == null && page.Count < 256)
                break;
            if (page.Count == 0 || expected < tracks.Count || response["offset"] == null)
                throw new IOException("The server did not establish the full album membership.");
        }
        if (tracks.Select(t => t.Id).Distinct().Count() != tracks.Count)
            throw new IOException("Album membership is ambiguous.");
        return tracks;
    }

    public async Task AlbumArtist(
        Track[] tracks,
        string name,
        bool requireSelection,
        Func<List<Track>, bool> confirm
    )
    {
        if (name == "")
            throw new IOException("Choose an existing album artist.");
        var artists = (
            await api.Call(
                $"/library/sections/{Plex.E(scope.Library)}/all?type=8&title={Plex.E(name)}"
            )
        )
            .Items("Metadata")
            .Where(n => n.Str("title") == name)
            .ToList();
        if (artists.Count != 1)
            throw new IOException(
                "Plex must return one existing artist with this name before reassignment."
            );
        foreach (var group in tracks.GroupBy(t => t.AlbumId))
        {
            var id = Plex.E(group.Key);
            string path = "/library/metadata/" + id + "/children";
            var children = await WholeAlbum(path);
            if (children.Count == 0 || group.Any(t => !children.Any(c => c.Id == t.Id)))
                throw new IOException("Album membership changed.");
            if (children.All(c => c.ArtistId == artists[0].Str("ratingKey")))
                continue;
            if (requireSelection && children.Any(c => !group.Any(t => t.Id == c.Id)))
                throw new IOException("Select the entire album for a Both album artist change.");
            if (!confirm(children))
                throw new OperationCanceledException();
            var confirmed = await WholeAlbum(path);
            if (
                !confirmed
                    .Select(t => (t.Id, t.ArtistId, t.Performer))
                    .SequenceEqual(children.Select(t => (t.Id, t.ArtistId, t.Performer)))
            )
                throw new IOException("The album changed after review.");
            foreach (var c in children.Where(c => c.Performer == "" && c.ArtistDisplay != ""))
                await api.SetFields(
                    scope.Library,
                    c,
                    new() { ["originalTitle"] = c.ArtistDisplay }
                );
            await api.Call(
                $"/library/sections/{Plex.E(scope.Library)}/all?type=9&id={id}&artist.id.value={Plex.E(artists[0].Str("ratingKey"))}",
                HttpMethod.Put
            );
            var after = await WholeAlbum(path);
            if (
                after.Count != children.Count
                || children.Any(c =>
                    !after.Any(a =>
                        a.Id == c.Id && a.Artist == name && a.ArtistDisplay == c.ArtistDisplay
                    )
                )
            )
                throw new IOException(
                    "Album grouping or performer verification failed. Reread the album."
                );
        }
    }

    public async Task<List<JsonNode>> Stations(Track? artist)
    {
        if (artist != null)
        {
            var a = (
                await api.Call("/library/metadata/" + E(artist.ArtistId) + "?includeStations=1")
            )
                .Items("Metadata")
                .FirstOrDefault();
            return a?["Stations"] is JsonObject st
                ? st.Items("Metadata").ToList()
                : a?.Items("Stations")
                    .SelectMany(n => n["Metadata"] != null ? n.Items("Metadata") : [n])
                    .ToList()
                    ?? [];
        }
        var hubs = await api.Call("/hubs/sections/" + E(scope.Library) + "?includeStations=1&count=100");
        List<JsonNode> entries = [];
        foreach (var hub in hubs.Items("Hub").Where(h => h.Str("context") == "hub.music.stations" || h.Str("hubIdentifier").StartsWith("music.stations")))
        {
            var items = hub;
            if (hub.Num("more") == 1 && hub.Str("key").StartsWith('/')) items = await api.Call(hub.Str("key"));
            entries.AddRange(items.Items("Metadata"));
            foreach (var folder in items.Items("Directory"))
            {
                folder["directory"] = "1";
                entries.Add(folder);
            }
        }
        return entries;
    }

    string ServerUri(string path) =>
        E($"server://{scope.Server}/com.plexapp.plugins.library{path}");

    async Task<JsonNode> CreateRadioQueue(string encodedUri, int trackCount)
    {
        var queue = await api.Call($"/playQueues?type=audio&window={Store.CheckTrackCount(trackCount)}&uri=" + encodedUri, HttpMethod.Post);
        if (queue["Metadata"] is not JsonArray rows) return queue;
        while (rows.Count > trackCount) rows.RemoveAt(rows.Count - 1);
        var id = queue.Str("playQueueID");
        if (rows.Count == 0 || rows.Count == trackCount || id == "") return queue;

        // The creation response can be just the first ~20 entries. Read a larger
        // window of the same queue, then follow overlapping pages if Plex caps it.
        var seen = queue.Items("Metadata").Select(t => t.Str("playQueueItemID")).ToHashSet();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try
        {
            var path = $"/playQueues/{E(id)}?window={trackCount * 2}";
            bool centered = false;
            while (rows.Count < trackCount && rows[^1]?.Str("playQueueItemID") is { Length: > 0 } last)
            {
                var page = await api.Call(centered ? path + "&center=" + E(last) : path, ct: timeout.Token);
                if (page.Str("playQueueID") is { Length: > 0 } returned && returned != id) break;
                int before = rows.Count;
                foreach (var item in page.Items("Metadata").SkipWhile(t => t.Str("playQueueItemID") != last).Skip(1))
                {
                    // The same recording can legitimately occur at different queue positions.
                    if (item.Str("playQueueItemID") is not { Length: > 0 } key || !seen.Add(key)) continue;
                    rows.Add(item.DeepClone());
                    if (rows.Count == trackCount) break;
                }
                if (centered && rows.Count == before) break;
                centered = true;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or System.Text.Json.JsonException)
        {
            // Keep the playable prefix; playback can retry continuation at its end.
        }
        return queue;
    }

    public Task<JsonNode> StationQueue(string key, int trackCount = 50) =>
        CreateRadioQueue(ServerUri(key), trackCount);

    public async Task<JsonNode> ContinueQueue(string id, string last, int trackCount = 50)
    {
        var queue = await api.Call($"/playQueues/{E(id)}?center={E(last)}&window={Store.CheckTrackCount(trackCount)}");
        if (queue["Metadata"] is JsonArray rows && rows.Count > trackCount)
        {
            // Some servers ignore window. Keep the cursor so callers can resume after it.
            int cursor = rows.ToList().FindIndex(row => row?.Str("playQueueItemID") == last);
            int start = Math.Clamp(cursor, 0, rows.Count - trackCount);
            queue["Metadata"] = new JsonArray(rows.Skip(start).Take(trackCount).Select(row => row?.DeepClone()).ToArray());
        }
        return queue;
    }

    public async Task<List<JsonNode>> Playlists(CancellationToken ct=default) =>
        (await api.Call("/playlists?playlistType=audio",ct:ct)).Items("Metadata").ToList();

    public sealed record PlaylistPage(List<Track> Tracks,int End,int? Total,bool More,List<int> Missing)
    {
        public int Skipped => Missing.Count;
    }

    public async Task<PlaylistPage> PlaylistTracks(string id,int offset,CancellationToken ct=default,int size=SongPage.Size)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var page=await api.Call($"/playlists/{E(id)}/items?X-Plex-Container-Start={offset}&X-Plex-Container-Size={size}",ct:ct,window:(offset,size)).ConfigureAwait(false);
        if(page is not JsonObject)throw new IOException("Plex returned an unreadable playlist.");
        int? Count(string key) => page[key]==null ? null :
            int.TryParse(page.Str(key),out var n) && n>=0 ? n : throw new IOException("Plex returned an invalid playlist range.");
        var start=Count("offset");
        var total=Count("totalSize");
        if(start!=null && start!=offset)throw new IOException("Plex returned a different playlist range. Reopen the playlist.");
        var rows=page["Metadata"];
        int count=rows switch {
            JsonArray array=>array.Count, JsonObject=>1, null when page.Num("size")==0=>0,
            _=>throw new IOException("Plex returned an unreadable playlist entry list.")
        };
        int end=checked(offset+count);
        // Unpaged responses (no range or total) contain the full playlist, even when its size is a multiple of the requested size.
        bool more=total.HasValue ? end<total : start.HasValue && count>=size;
        if(total.HasValue && end>total || count==0 && more || offset>0 && start==null && total==null)
            throw new IOException("The playlist changed or Plex returned an incomplete range. Reopen the playlist.");
        var tracks=new List<Track>(count);
        var missing=new List<int>();
        for(int i=0;i<count;i++)
        {
            var row=rows is JsonArray entries ? entries[i] : rows;
            if(row is not JsonObject || row.Str("type") is not ("" or "track") || string.IsNullOrWhiteSpace(row.Str("ratingKey")))
            {missing.Add(i);continue;}
            tracks.Add(Track.Read(row));
        }
        return new(tracks,end,total,more,missing);
    }

    public Task<JsonNode> AddToPlaylist(string? id, string name, Track track)
    {
        var uri = ServerUri("/library/metadata/" + track.Id);
        return id == null
            ? api.Call($"/playlists?type=audio&smart=0&title={E(name)}&uri={uri}", HttpMethod.Post)
            : api.Call($"/playlists/{E(id)}/items?uri={uri}", HttpMethod.Put);
    }

    public Task<JsonNode> CreatePlaylist(string name) =>
        api.Call($"/playlists?type=audio&smart=0&title={E(name)}", HttpMethod.Post);

    public Task<JsonNode> DeletePlaylist(string id) =>
        api.Call($"/playlists/{E(id)}", HttpMethod.Delete);

    public Task<JsonNode> Move(string id, string entry, string after) =>
        api.Call($"/playlists/{E(id)}/items/{E(entry)}/move?after={E(after)}", HttpMethod.Put);

    public Task<JsonNode> Remove(string id, string entry) =>
        api.Call($"/playlists/{E(id)}/items/{E(entry)}", HttpMethod.Delete);
}
