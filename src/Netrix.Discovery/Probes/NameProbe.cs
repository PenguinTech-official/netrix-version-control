using System.Net;
using System.Net.Sockets;
using System.Text;
using Netrix.Discovery.Model;

namespace Netrix.Discovery.Probes;

/// <summary>
/// Second stage: finds names for devices that didn't give one. Asks Windows PCs, NAS boxes and printers
/// for their NetBIOS name (UDP 137, the name shown in File Explorer), then tries reverse DNS.
/// </summary>
public sealed class NameProbe : IScanProbe
{
    public string Name => "Device names";

    public async Task RunAsync(ScanContext context, CancellationToken ct)
    {
        var targets = context.Devices.Where(d => string.IsNullOrWhiteSpace(d.Hostname)).Select(d => d.Ip).Distinct().ToList();
        if (targets.Count == 0) return;
        context.Status($"Looking up names of {targets.Count} devices…");
        using var gate = new SemaphoreSlim(64);
        await Task.WhenAll(targets.Select(async ip =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var name = await NetBiosNameAsync(ip, TimeSpan.FromMilliseconds(900), ct).ConfigureAwait(false)
                           ?? await ReverseDnsAsync(ip, TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);
                if (name is not null) context.Report(new Observation(ip, DiscoverySource.NetBios) { Hostname = name });
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException) { }
            finally { gate.Release(); }
        })).ConfigureAwait(false);
    }

    public static async Task<string?> NetBiosNameAsync(IPAddress ip, TimeSpan timeout, CancellationToken ct)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        var request = BuildNodeStatusRequest((ushort)Random.Shared.Next(1, ushort.MaxValue));
        await udp.SendAsync(request, new IPEndPoint(ip, 137), ct).ConfigureAwait(false);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            var reply = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
            return reply.RemoteEndPoint.Address.Equals(ip) ? ParseNodeStatus(reply.Buffer) : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>NetBIOS "node status" (NBSTAT) query for the wildcard name "*".</summary>
    internal static byte[] BuildNodeStatusRequest(ushort id)
    {
        var p = new byte[50];
        p[0] = (byte)(id >> 8); p[1] = (byte)id;
        p[5] = 1;                       // one question
        p[12] = 0x20;                   // encoded name length
        var name = new byte[16];
        name[0] = (byte)'*';
        for (var i = 0; i < 16; i++)
        {
            p[13 + i * 2] = (byte)('A' + (name[i] >> 4));
            p[14 + i * 2] = (byte)('A' + (name[i] & 0x0F));
        }
        // p[45] = 0 terminator; type NBSTAT (0x21), class IN (1)
        p[47] = 0x21;
        p[49] = 0x01;
        return p;
    }

    /// <summary>The machine name from a node status reply: the first unique name with suffix 0x00.</summary>
    internal static string? ParseNodeStatus(byte[] r)
    {
        if (r.Length < 57) return null;
        var i = 12;
        while (i < r.Length && r[i] != 0)
        {
            if ((r[i] & 0xC0) == 0xC0) { i++; break; }
            i += r[i] + 1;
        }
        i++;                            // name terminator (or second pointer byte)
        i += 2 + 2 + 4 + 2;             // type, class, TTL, data length
        if (i >= r.Length) return null;
        int count = r[i++];
        string? fallback = null;
        for (var n = 0; n < count && i + 18 <= r.Length; n++, i += 18)
        {
            var text = Encoding.ASCII.GetString(r, i, 15).TrimEnd(' ', '\0');
            var suffix = r[i + 15];
            var group = (r[i + 16] & 0x80) != 0;
            if (text.Length == 0 || text.Any(char.IsControl)) continue;
            if (suffix == 0x00 && !group) return text;
            if (suffix == 0x20 && !group) fallback ??= text;
        }
        return fallback;
    }

    private static async Task<string?> ReverseDnsAsync(IPAddress ip, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            var entry = await Dns.GetHostEntryAsync(ip.ToString(), AddressFamily.InterNetwork, cts.Token).ConfigureAwait(false);
            var host = entry.HostName;
            // Windows echoes the IP back when there's no PTR record.
            if (string.IsNullOrWhiteSpace(host) || IPAddress.TryParse(host, out _)) return null;
            var dot = host.IndexOf('.');
            return dot > 0 && !host.EndsWith(".in-addr.arpa", StringComparison.OrdinalIgnoreCase) ? host[..dot] : host;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException)
        {
            return null;
        }
    }
}
