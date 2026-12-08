using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace Mixamp;

static class ShareDiscoveryWindows
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ShareInfo { public string Name; public uint Type; public string Remark; }
    [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)]
    static extern int NetShareEnum(string server, int level, out nint buffer, int size, out int read, out int total, ref int resume);
    [DllImport("Netapi32.dll")]
    static extern int NetApiBufferFree(nint buffer);
    [DllImport("mpr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int WNetGetConnectionW(string drive, StringBuilder remote, ref int length);

    static IEnumerable<string> ConnectedShares()
    {
        foreach (var drive in Environment.GetLogicalDrives())
        {
            var remote = new StringBuilder(32768);
            int length = remote.Capacity;
            if (WNetGetConnectionW(drive.TrimEnd('\\'), remote, ref length) == 0)
                yield return remote.ToString();
        }
    }

    static IEnumerable<string> Shares(string host, CancellationToken ct)
    {
        int resume = 0, status;
        do
        {
            ct.ThrowIfCancellationRequested();
            status = NetShareEnum(@"\\" + host, 1, out var buffer, 65536, out int count, out _, ref resume);
            try
            {
                if (status is not (0 or 234)) yield break;
                for (int i = 0; i < count; i++)
                {
                    var share = Marshal.PtrToStructure<ShareInfo>(buffer + i * Marshal.SizeOf<ShareInfo>());
                    if (share.Type == 0 && !share.Name.EndsWith('$')) yield return @"\\" + host + "\\" + share.Name;
                }
            }
            finally { if (buffer != 0) NetApiBufferFree(buffer); }
        } while (status == 234);
    }

    static bool LocalAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;
        var bytes = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork &&
            (bytes[0] == 10 || bytes[0] == 192 && bytes[1] == 168 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31);
    }

    public static async Task<Mapping[]> Find(string root, Track[] tracks, Plex? api)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        try
        {
            return await Task.Run(() =>
            {
                var shares = ConnectedShares().ToList();
                if (api is { IsRelay: false })
                {
                    // Never send Windows SMB credentials to a public/relay Plex address.
                    try
                    {
                        var address = Dns.GetHostAddresses(api.Origin.DnsSafeHost).FirstOrDefault(LocalAddress);
                        if (address != null) shares.AddRange(Shares(address.ToString(), ct));
                    }
                    catch (SocketException) { /* Connected drives can still identify the music folder. */ }
                }
                var matches = new List<Mapping>();
                foreach (var map in ShareDiscovery.Candidates(root, shares))
                {
                    ct.ThrowIfCancellationRequested();
                    if (ShareDiscovery.Matches(map, tracks)) matches.Add(map);
                }
                return matches.ToArray();
            }, ct).WaitAsync(ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException or UnauthorizedAccessException)
        { return []; }
    }
}
