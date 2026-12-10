using System.Diagnostics;
using System.Text.Json;

namespace Mixamp.Core;

public static class AppUpdates
{
    const string ReleasePage="https://github.com/mwgaillardetz/mixamp/releases/latest";
    static readonly HttpClient Client=new() { Timeout=TimeSpan.FromSeconds(10) };
    static readonly Version Installed=typeof(AppUpdates).Assembly.GetName().Version!;

    public static async Task<(string Installed,string Latest,bool Available)> Check(CancellationToken ct=default)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,"https://api.github.com/repos/mwgaillardetz/mixamp/releases/latest");
        request.Headers.UserAgent.ParseAdd($"Mixamp/{Installed.ToString(3)}");
        using var response=await Client.SendAsync(request,ct);
        response.EnsureSuccessStatusCode();
        using var release=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var tag=release.RootElement.GetProperty("tag_name").GetString();
        if(tag==null || !Version.TryParse(tag.TrimStart('v'),out var latest) || latest.Build<0)
            throw new IOException("The latest Mixamp release has an unrecognized version.");
        return (Installed.ToString(3),latest.ToString(),latest>Installed);
    }

    public static void OpenReleasePage()
    {
        using var browser=Process.Start(new ProcessStartInfo(ReleasePage){UseShellExecute=true});
    }
}
