using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Mixamp.Core;

namespace Mixamp;

sealed class PlexSignInRequired(string message) : IOException(message);

sealed record PlexDiscovery(string AccountId, JsonNode[] Servers, Action? Remember = null);

sealed class Account(Store store, Func<string[], int> chooseProfile, Func<string> enterPin, Func<string?>? readLogin = null, Action<string?>? writeLogin = null, Func<string?>? readProfile = null, Action<string?>? writeProfile = null)
{
    const string Global = "installation";
    public string Identifier { get; } = StableId(store);

    static string StableId(Store store)
    {
        var id = store.Get(Global, "client");
        if (id != null)
            return id;
        id = Guid.NewGuid().ToString();
        store.Set(Global, "client", id);
        return id;
    }

    public async Task<PlexDiscovery> Discover(CancellationToken ct, bool interactive = true,bool freshLogin = false)
    {
        string? savedProfile = !interactive ? ReadSecret("profileLogin", readProfile) : null;
        if (!string.IsNullOrEmpty(savedProfile))
        {
            using var profile = new Plex(new Uri("https://plex.tv"), Identifier, savedProfile);
            try
            {
                var identity = await profile.Call("/api/v2/user", ct: ct);
                if (identity["homeAdmin"] == null && identity.Str("home").ToLowerInvariant() is not ("0" or "false") && identity.Str("id").Length > 0)
                {
                    using var home = new Plex(new Uri("https://plex.tv"), Identifier, savedProfile, requestXml:true);
                    try
                    {
                        var members = (await home.Call("/api/home/users", ct:ct)).Items("User");
                        var member = members.FirstOrDefault(p => p.Str("id") == identity.Str("id"));
                        identity["homeAdmin"] = member?.Str("admin");
                    }
                    catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.NotFound)
                    { /* A profile without access to the Home roster can still browse. */ }
                }
                return new(identity.Str("id"), await Servers(profile, identity, ct));
            }
            catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                SaveSecret("profileLogin", null, writeProfile);
                throw new PlexSignInRequired("Plex expired the saved profile. Reconnect to select it again.");
            }
        }
        string? token = freshLogin ? null : ReadSecret("login", readLogin);
        bool signingIn = token == null;
        using var cloud = new Plex(new Uri("https://plex.tv"), Identifier);
        if (token == null)
        {
            if (!interactive) throw new PlexSignInRequired("Connect to Plex to resume syncing.");
            var pin = await cloud.Call("/api/v2/pins?strong=true", HttpMethod.Post, ct);
            var code = Plex.E(pin.Str("code"));
            var id = Plex.E(pin.Str("id"));
            Process.Start(
                new ProcessStartInfo(
                    $"https://app.plex.tv/auth#?clientID={Identifier}&code={code}&context%5Bdevice%5D%5Bproduct%5D=Mixamp"
                )
                {
                    UseShellExecute = true,
                }
            );
            var expiry = DateTimeOffset.TryParse(pin.Str("expiresAt"), out var at)
                ? at
                : DateTimeOffset.UtcNow.AddMinutes(5);
            while (string.IsNullOrEmpty(token) && DateTimeOffset.UtcNow < expiry)
            {
                await Task.Delay(1500, ct);
                token = (await cloud.Call($"/api/v2/pins/{id}?code={code}", ct: ct)).Str(
                    "authToken"
                );
            }
            if (string.IsNullOrEmpty(token))
                throw new TimeoutException("Plex sign-in expired.");
        }
        using var auth = new Plex(new Uri("https://plex.tv"), Identifier, token);
        bool validatedLogin = false;
        try
        {
            var user = await auth.Call("/api/v2/user", ct: ct);
            validatedLogin = true;
            JsonNode? selectedProfile = null;
            string profileToken = token!;
            if (user.Str("home").ToLowerInvariant() is not ("false" or "0"))
            {
                using var home = new Plex(new Uri("https://plex.tv"), Identifier, token, requestXml: true);
                var profiles = (await home.Call("/api/home/users", ct: ct)).Items("User").ToArray();
                if (profiles.Length == 0) throw new IOException("Plex returned no Home profiles.");
                if (!interactive) throw new PlexSignInRequired("Choose your Plex Home profile to connect.");
                selectedProfile = profiles[chooseProfile(profiles.Select(p => p.Str("title")).ToArray())];
                var selectedId = selectedProfile.Str("id");
                if (string.IsNullOrEmpty(selectedId)) throw new IOException("Missing Plex Home profile ID.");
                bool locked = selectedProfile.Str("protected").ToLowerInvariant() is "true" or "1";
                string pin = locked ? "?pin=" + Plex.E(enterPin()) : "";
                var switched = await home.Call("/api/home/users/" + Plex.E(selectedId) + "/switch" + pin, HttpMethod.Post, ct);
                profileToken = switched.Str("authenticationToken");
                if (profileToken.Length == 0) throw new IOException("Plex did not authorize the selected profile.");
            }
            using var profileApi = new Plex(new Uri("https://plex.tv"), Identifier, profileToken);
            if (selectedProfile != null)
            {
                user = await profileApi.Call("/api/v2/user", ct: ct);
                if (user.Str("id") != selectedProfile.Str("id")) throw new IOException("Plex returned a different Home profile.");
                if(user["homeAdmin"]==null)user["homeAdmin"]=selectedProfile.Str("admin");
            }
            var servers = await Servers(profileApi, user, ct);
            return new(user.Str("id"), servers, () => {
                if (signingIn) SaveSecret("login", token, writeLogin);
                if (interactive) SaveSecret("profileLogin", selectedProfile == null ? null : profileToken, writeProfile);
            });
        }
        catch (HttpRequestException ex)
            when (!signingIn && !validatedLogin && ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            if (writeLogin == null) store.Set(Global, "login", ""); else writeLogin(null);
            throw new PlexSignInRequired("Plex revoked this sign-in. Connect again.");
        }
    }

    public async Task<PlexDiscovery> DiscoverSaved(Scope saved, bool prompt, CancellationToken ct)
    {
        PlexDiscovery discovery;
        try { discovery=await Discover(ct,interactive:false); }
        catch(PlexSignInRequired) when(prompt) { discovery=await Discover(ct); }
        if(discovery.AccountId!=saved.Account)
            throw new PlexSignInRequired("This library belongs to a different Plex profile. Switch account or change library.");
        return discovery;
    }

    public bool RemoteOnly(string server) => store.Get("server/"+server,"route")=="remote";
    public void SaveRoute(string server,bool remote) => store.Set("server/"+server,"route",remote?"remote":"auto");

    string? ReadSecret(string key, Func<string?>? read)
    {
        if (read != null) return read();
        var saved = store.Get(Global, key);
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(saved)) return null;
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(saved), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            store.Set(Global, key, "");
            return null;
        }
    }

    void SaveSecret(string key, string? token, Action<string?>? write)
    {
        if (write != null) write(token);
        else if (OperatingSystem.IsWindows()) store.Set(Global, key, token == null ? "" :
            Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser)));
    }

    static async Task<JsonNode[]> Servers(Plex profile, JsonNode identity, CancellationToken ct)
    {
        var resources = (JsonArray)await profile.Call("/api/v2/resources?includeHttps=1&includeRelay=1", ct: ct);
        var servers = resources.OfType<JsonObject>().Where(s => s.Str("provides").Split(',').Contains("server")).ToArray();
        foreach (var server in servers)
            server["canDelete"] = Deletion.CanDeleteTracks(identity,server);
        return servers;
    }

    public async Task<Plex> Connect(JsonNode server, CancellationToken ct, bool? remoteOnly = null)
    {
        if (string.IsNullOrWhiteSpace(server.Str("accessToken")))
            throw new IOException("Plex did not issue a server token for this profile.");
        string scope = "server/" + server.Str("clientIdentifier");
        string? previous = store.Get(scope,"lastEndpoint");
        bool remote = remoteOnly ?? RemoteOnly(server.Str("clientIdentifier"));
        foreach (
            var c in server
                .Items("connections")
                .Where(c => c.Str("protocol") == "https" && (!remote || c["local"]?.GetValue<bool>() == false))
                .OrderBy(c => c["relay"]?.GetValue<bool>() == true)
                .ThenByDescending(c => string.Equals(c.Str("uri").TrimEnd('/'),previous,StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(c => c["local"]?.GetValue<bool>() == true)
        )
        {
            if (!Uri.TryCreate(c.Str("uri"), UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo.Length != 0) continue;
            var api = new Plex(endpoint, Identifier, server.Str("accessToken"));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(remote ? 12 : 4));
            try
            {
                if (
                    (await api.Call("/identity", ct: timeout.Token)).Str("machineIdentifier")
                    == server.Str("clientIdentifier")
                )
                {
                    string origin = endpoint.GetLeftPart(UriPartial.Authority);
                    if (previous != origin) store.Set(scope,"lastEndpoint",origin);
                    api.IsRelay = c["relay"]?.GetValue<bool>() == true;
                    return api;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or
                System.Text.Json.JsonException or System.Xml.XmlException or InvalidDataException)
            {
            }
            api.Dispose();
            ct.ThrowIfCancellationRequested();
        }
        throw new IOException(remote ? "No secure remote connection reached this server. Check Remote Access in Plex Media Server and try again." : "No reachable secure connection matched the selected server.");
    }
}
