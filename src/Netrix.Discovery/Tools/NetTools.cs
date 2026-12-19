using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Netrix.Core.Networking;

namespace Netrix.Discovery.Tools;

/// <summary>Running ping statistics (like the summary at the end of ping.exe).</summary>
public sealed class PingStats
{
    private long _total;

    public int Sent { get; private set; }
    public int Received { get; private set; }
    public long? Min { get; private set; }
    public long? Max { get; private set; }
    public double? Average => Received == 0 ? null : (double)_total / Received;
    public double LossPercent => Sent == 0 ? 0 : 100.0 * (Sent - Received) / Sent;

    public void Add(long? roundTripMs)
    {
        Sent++;
        if (roundTripMs is not { } rtt) return;
        Received++;
        _total += rtt;
        Min = Min is null ? rtt : Math.Min(Min.Value, rtt);
        Max = Max is null ? rtt : Math.Max(Max.Value, rtt);
    }

    public override string ToString() =>
        $"Sent {Sent} · Received {Received} · Lost {LossPercent:0}%" +
        (Received > 0 ? $" · Min {Min} ms · Avg {Average:0} ms · Max {Max} ms" : "");
}

public sealed record TraceHop(int Hop, IPAddress? Address, long? RoundTripMs, bool IsDestination, string? HostName = null);

public sealed record SubnetDetails(
    Ipv4Subnet Subnet, IPAddress? Host, IPAddress Mask, IPAddress Wildcard, IPAddress Broadcast,
    IPAddress? FirstHost, IPAddress? LastHost, long UsableHosts, bool IsPrivate);

public static class NetTools
{
    /// <summary>Resolves a host name or IPv4 text to an IPv4 address.</summary>
    public static async Task<IPAddress> ResolveAsync(string host, CancellationToken ct = default)
    {
        host = host.Trim();
        if (IpProfile.IsIpv4(host, out var ip)) return ip;
        var addresses = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct).ConfigureAwait(false);
        return addresses.FirstOrDefault() ?? throw new SocketException((int)SocketError.HostNotFound);
    }

    /// <summary>Traceroute using ICMP with rising TTL. One probe per hop keeps it quick on site.</summary>
    public static async IAsyncEnumerable<TraceHop> TraceAsync(
        IPAddress target, int maxHops = 30, int timeoutMs = 1500, [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var ping = new Ping();
        var buffer = new byte[32];
        for (var ttl = 1; ttl <= maxHops; ttl++)
        {
            ct.ThrowIfCancellationRequested();
            var started = Environment.TickCount64;
            PingReply? reply;
            try
            {
                reply = await ping.SendPingAsync(target, TimeSpan.FromMilliseconds(timeoutMs), buffer, new PingOptions(ttl, true), ct)
                    .ConfigureAwait(false);
            }
            catch (PingException)
            {
                reply = null;
            }
            if (reply is null)
            {
                yield return new TraceHop(ttl, null, null, false);
                continue;
            }

            var elapsed = Environment.TickCount64 - started;
            switch (reply.Status)
            {
                case IPStatus.Success:
                    yield return new TraceHop(ttl, reply.Address, reply.RoundtripTime, true);
                    yield break;
                case IPStatus.TtlExpired or IPStatus.TimeExceeded:
                    // RoundtripTime is 0 for TTL-expired replies; use our own timing.
                    yield return new TraceHop(ttl, reply.Address, elapsed, false);
                    break;
                default:
                    yield return new TraceHop(ttl, null, null, false);
                    break;
            }
        }
    }

    /// <summary>True when a TCP connection to the port succeeds within the timeout.</summary>
    public static async Task<bool> IsPortOpenAsync(IPAddress host, int port, int timeoutMs = 1500, CancellationToken ct = default)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        try
        {
            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>Parses "80, 443, 8000-8010" into a sorted list of ports.</summary>
    public static bool TryParsePorts(string? text, out IReadOnlyList<int> ports, int maxPorts = 1024)
    {
        var set = new SortedSet<int>();
        ports = [];
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var part in text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var range = part.Split('-', 2);
            if (!int.TryParse(range[0], NumberStyles.None, CultureInfo.InvariantCulture, out var from)) return false;
            var to = from;
            if (range.Length == 2 && !int.TryParse(range[1], NumberStyles.None, CultureInfo.InvariantCulture, out to)) return false;
            if (from is < 1 or > 65535 || to is < 1 or > 65535 || to < from) return false;
            for (var p = from; p <= to; p++)
            {
                set.Add(p);
                if (set.Count > maxPorts) return false;
            }
        }
        ports = set.ToList();
        return ports.Count > 0;
    }

    /// <summary>Wake-on-LAN magic packet: 6 × 0xFF then the MAC 16 times.</summary>
    public static byte[] BuildMagicPacket(string mac)
    {
        var normalized = MacAddressFormat.Normalize(mac)
                         ?? throw new ArgumentException($"'{mac}' isn't a MAC address.", nameof(mac));
        var macBytes = normalized.Split(':').Select(h => byte.Parse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray();
        var packet = new byte[6 + 16 * 6];
        for (var i = 0; i < 6; i++) packet[i] = 0xFF;
        for (var r = 0; r < 16; r++) macBytes.CopyTo(packet, 6 + r * 6);
        return packet;
    }

    /// <summary>Sends the magic packet to the global broadcast and each adapter's subnet broadcast, on ports 7 and 9.</summary>
    public static async Task<int> WakeAsync(string mac, IEnumerable<IPAddress> extraBroadcasts, CancellationToken ct = default)
    {
        var packet = BuildMagicPacket(mac);
        var targets = new HashSet<IPAddress> { IPAddress.Broadcast };
        foreach (var b in extraBroadcasts) targets.Add(b);

        using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        var sent = 0;
        foreach (var target in targets)
        foreach (var port in new[] { 9, 7 })
        {
            try
            {
                await udp.SendAsync(packet, new IPEndPoint(target, port), ct).ConfigureAwait(false);
                sent++;
            }
            catch (SocketException)
            {
                // Unreachable broadcast on a down adapter; the others still go.
            }
        }
        return sent;
    }

    /// <summary>Subnet calculator: accepts "192.168.1.10/24", "192.168.1.10 255.255.255.0" or "192.168.1.0/24".</summary>
    public static bool TryDescribeSubnet(string? text, out SubnetDetails? details)
    {
        details = null;
        if (!Ipv4Subnet.TryParse(text, out var parsed)) return false;
        var subnet = parsed.Value;
        var hostText = text!.Trim().Split(['/', ' '], 2, StringSplitOptions.RemoveEmptyEntries)[0];
        var host = IPAddress.Parse(hostText);
        var hostValue = Ipv4Subnet.ToUInt32(host);
        var isNetworkAddress = hostValue == subnet.Network && subnet.PrefixLength < 31;

        IPAddress? first, last;
        if (subnet.PrefixLength >= 31)
        {
            first = Ipv4Subnet.FromUInt32(subnet.Network);
            last = Ipv4Subnet.FromUInt32(subnet.Broadcast);
        }
        else
        {
            first = Ipv4Subnet.FromUInt32(subnet.Network + 1);
            last = Ipv4Subnet.FromUInt32(subnet.Broadcast - 1);
        }

        var n = subnet.Network;
        var isPrivate = (n & 0xFF000000) == 0x0A000000 || (n & 0xFFF00000) == 0xAC100000 || (n & 0xFFFF0000) == 0xC0A80000;

        details = new SubnetDetails(
            subnet, isNetworkAddress ? null : host, subnet.SubnetMask, Ipv4Subnet.FromUInt32(~subnet.Mask),
            subnet.BroadcastAddress, first, last, subnet.UsableHostCount, isPrivate);
        return true;
    }
}
