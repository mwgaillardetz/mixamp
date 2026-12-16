using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Mixamp.Core;

public sealed record NavPlaylist(string Id,string Name);

public sealed class Navidrome
{
    static readonly HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false });
    readonly Uri root;
    readonly string password;
    public string Username { get; }
    public string Address => root.AbsoluteUri;
    public string Prefix { get; }

    public Navidrome(string address, string username, string password)
    {
        if (!Uri.TryCreate(address.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http") || uri.Host.Length == 0 || uri.UserInfo.Length != 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new IOException("Enter the HTTP or HTTPS address of your Navidrome server.");
        if (string.IsNullOrWhiteSpace(username) || password.Length == 0) throw new IOException("Enter your Navidrome username and password.");
        root = uri;
        Username = username.Trim();
        this.password = password;
        Prefix = "nav:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Address + "\n" + Username)))[..24] + ":";
    }

    string NativeId(string id) => id.StartsWith(Prefix, StringComparison.Ordinal) ? id[Prefix.Length..] : throw new IOException("This item belongs to a different music source.");
    Uri Endpoint(string method, IEnumerable<KeyValuePair<string,string>> parameters)
    {
        string salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        var fields = new Dictionary<string,string> { ["u"]=Username, ["s"]=salt,
            ["t"]=Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(password + salt))).ToLowerInvariant(),
            ["c"]="Mixamp", ["v"]="1.16.1", ["f"]="json" };
        foreach (var pair in parameters) fields.Add(pair.Key,pair.Value);
        return new Uri(root,"rest/" + method + ".view?" + string.Join("&",fields.Select(p=>Uri.EscapeDataString(p.Key)+"="+Uri.EscapeDataString(p.Value))));
    }
    async Task<JsonNode> Read(string method, Dictionary<string,string> fields, CancellationToken ct)
    {
        using var response = await client.GetAsync(Endpoint(method,fields),ct);
        if (!response.IsSuccessStatusCode) throw new IOException($"Navidrome returned HTTP {(int)response.StatusCode}.");
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        var data = (await JsonNode.ParseAsync(stream,cancellationToken:ct))?["subsonic-response"];
        if (data?.Str("status") != "ok") throw new IOException(data?["error"]?.Str("message") ?? "Invalid Navidrome response.");
        return data;
    }
    public Task Ping(CancellationToken ct) => Read("ping",[],ct);
    internal async Task<string> Lyrics(string id,CancellationToken ct)
    {
        var data = await Read("getLyricsBySongId",new(){["id"]=NativeId(id)},ct);
        var lyrics = data["lyricsList"]?.Objects("structuredLyrics").FirstOrDefault();
        return lyrics == null ? "" : string.Join("\n",lyrics.Objects("line").Select(line=>line.Str("value"))).Trim();
    }

    string Id(JsonNode n,string key) => n.Str(key) is {Length:>0} id ? Prefix+id : "";
    Track Song(JsonNode n) => new(Id(n,"id"),n.Str("title"),n.Str("artist"),n.Str("artist"),n.Str("album"),
        Id(n,"albumId"),Id(n,"artistId"),(int)n.Num("discNumber"),(int)n.Num("track"),(int)n.Num("year"),
        n.Num("duration")*1000,n.Str("genre"),n.Str("suffix"),(int)n.Num("bitRate"),"",
        n.Str("path")!="" || n.Num("size")>0 ? [new("","",n.Str("path"),n.Num("size"),n.Str("suffix"))] : [],Thumb:Id(n,"coverArt"))
        { PlayCount=n.Num("playCount"), AddedAt=DateTimeOffset.TryParse(n.Str("created"),System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal,out var created) ? created.ToUnixTimeSeconds() : null };
    public async Task<Track[]> Songs(CancellationToken ct)
    {
        const int size=500;
        var songs=new List<Track>();
        var seen=new HashSet<string>();
        for(int offset=0;;){
            var data=await Read("search3",new(){["query"]="",["artistCount"]="0",["albumCount"]="0",["songCount"]=size.ToString(),["songOffset"]=offset.ToString()},ct);
            var page=data["searchResult3"]?.Objects("song").ToArray() ?? [];
            if(page.Length==0)break;
            int before=songs.Count;
            songs.AddRange(page.Select(Song).Where(t=>seen.Add(t.Id)));
            if(songs.Count==before)break;
            offset+=page.Length;
        }
        return songs.ToArray();
    }
    public async Task<Track[]> Tracks(string id,bool playlist,CancellationToken ct)
    {
        var data=await Read(playlist?"getPlaylist":"getAlbum",new(){["id"]=NativeId(id)},ct);
        return data[playlist?"playlist":"album"]?.Objects(playlist?"entry":"song").Select(Song).ToArray() ?? [];
    }
    public async Task<NavPlaylist[]> Playlists(CancellationToken ct) =>
        (await Read("getPlaylists",[],ct))["playlists"]?.Objects("playlist").Select(n=>new NavPlaylist(Id(n,"id"),n.Str("name"))).ToArray() ?? [];
    public async Task<ArtistOverview> Artist(string id,CancellationToken ct)
    {
        var data=await Read("getArtist",new(){["id"]=NativeId(id)},ct);
        var albums=data["artist"]?.Objects("album").ToArray() ?? [];
        var tracks=new List<Track>();
        var releases=new List<ArtistRelease>();
        foreach(var album in albums){
            string key=Id(album,"id");
            releases.Add(new(key,album.Str("name"),(int)album.Num("year"),"Album",Id(album,"coverArt")));
            tracks.AddRange(await Tracks(key,false,ct));
        }
        return new(tracks.ToArray(),[],releases.ToArray());
    }
    public async Task<(string Id,string Name,Uri Url)[]> Stations(CancellationToken ct)
    {
        var data=await Read("getInternetRadioStations",[],ct);
        var stations=new List<(string,string,Uri)>();
        foreach(var station in data["internetRadioStations"]?.Objects("internetRadioStation") ?? []){
            if(Uri.TryCreate(station.Str("streamUrl"),UriKind.Absolute,out var url) && url.Scheme is "http" or "https")
                stations.Add((Id(station,"id"),station.Str("name"),url));
        }
        return stations.ToArray();
    }
    public Uri StreamUri(string id) => Endpoint("stream",new Dictionary<string,string>{{"id",NativeId(id)}});

    public async Task<HttpResponseMessage> Media(string id,bool cover,string? range,bool head,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(head?HttpMethod.Head:HttpMethod.Get,Endpoint(cover?"getCoverArt":"stream",new Dictionary<string,string>{{"id",NativeId(id)}}));
        if(RangeHeaderValue.TryParse(range,out var parsed))request.Headers.Range=parsed;
        return await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
    }
}
