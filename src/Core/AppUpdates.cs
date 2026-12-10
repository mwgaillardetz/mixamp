using System.Security.Cryptography;
using System.Text.Json;

namespace Mixamp.Core;

public static class AppUpdates
{
    static readonly HttpClient Client=new() { Timeout=TimeSpan.FromSeconds(10) };
    static readonly Version Installed=typeof(AppUpdates).Assembly.GetName().Version!;

    static async Task<JsonElement> LatestRelease(CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,"https://api.github.com/repos/mwgaillardetz/mixamp/releases/latest");
        request.Headers.UserAgent.ParseAdd($"Mixamp/{Installed.ToString(3)}");
        using var response=await Client.SendAsync(request,ct);
        response.EnsureSuccessStatusCode();
        using var release=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return release.RootElement.Clone();
    }

    static Version ReleaseVersion(JsonElement release)
    {
        var tag=release.GetProperty("tag_name").GetString();
        if(tag==null || !Version.TryParse(tag.TrimStart('v'),out var latest) || latest.Build<0)
            throw new IOException("The latest Mixamp release has an unrecognized version.");
        return latest;
    }

    public static async Task<(string Installed,string Latest,bool Available)> Check(CancellationToken ct=default)
    {
        var latest=ReleaseVersion(await LatestRelease(ct));
        return (Installed.ToString(3),latest.ToString(),latest>Installed);
    }

    public static async Task Download(string version,string assetName,string destination,CancellationToken ct=default)
    {
        var release=await LatestRelease(ct);
        var latest=ReleaseVersion(release);
        if(latest<=Installed || latest.ToString()!=version)
            throw new IOException("The available release changed. Check for updates again.");
        var asset=release.GetProperty("assets").EnumerateArray().FirstOrDefault(a=>a.GetProperty("name").GetString()==assetName);
        if(asset.ValueKind!=JsonValueKind.Object || !asset.TryGetProperty("digest",out var hash) ||
            hash.GetString() is not {} digest || !digest.StartsWith("sha256:",StringComparison.Ordinal) || digest.Length!=71)
            throw new IOException("Verified download is not available for this release.");
        var tag=Uri.EscapeDataString(release.GetProperty("tag_name").GetString()!);
        var url=$"https://github.com/mwgaillardetz/mixamp/releases/download/{tag}/{assetName}";
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        using var response=await Client.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
        response.EnsureSuccessStatusCode();
        await using var file=new FileStream(destination,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
        await response.Content.CopyToAsync(file,deadline.Token);
        file.Position=0;
        if(file.Length!=asset.GetProperty("size").GetInt64() ||
            !Convert.ToHexString(await SHA256.HashDataAsync(file,deadline.Token)).Equals(digest[7..],StringComparison.OrdinalIgnoreCase))
            throw new IOException("The downloaded update failed verification. Your installation has not changed.");
    }
}
