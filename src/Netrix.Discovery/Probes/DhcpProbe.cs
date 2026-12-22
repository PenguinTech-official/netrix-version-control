using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Netrix.Discovery.Model;

namespace Netrix.Discovery.Probes;

/// <summary>
/// Broadcasts a DHCP DISCOVER and records every server that offers an address.
/// More than one server on the same network is a classic cause of "random" IP problems.
/// No lease is taken: we never send a DHCP REQUEST.
/// </summary>
public sealed class DhcpProbe : IScanProbe
{
    public string Name => "DHCP server check";

    public async Task RunAsync(ScanContext context, CancellationToken ct)
    {
        var adapter = context.Options.Adapter;
        if (adapter.Mac is null || adapter.PrimaryAddress is null) return;

        var macBytes = Convert.FromHexString(adapter.Mac.Replace(":", ""));
        var xid = (uint)RandomNumberGenerator.GetInt32(int.MaxValue);
        var discover = BuildDiscover(macBytes, xid);

        context.Status("Looking for DHCP servers…");
        try
        {
            await MulticastListener.ListenAsync(adapter.PrimaryAddress, 68, true, null, [new IPEndPoint(IPAddress.Broadcast, 67)], discover,
                TimeSpan.FromSeconds(4),
                (from, data) =>
                {
                    var offer = ParseOffer(data, xid);
                    if (offer is null) return;
                    var server = offer.ServerIp.Equals(IPAddress.Any) ? from.Address : offer.ServerIp;
                    context.ReportDhcpServer(offer with { ServerIp = server });
                    context.Report(new Observation(server, DiscoverySource.Dhcp) { Note = "DHCP server" });
                }, ct).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            context.Warn($"DHCP check could not open port 68 ({ex.SocketErrorCode}). With Npcap installed, DHCP servers are still detected passively.");
        }
    }

    /// <summary>DHCP servers that answer on this adapter within 3 seconds (empty when none do, or port 68 is taken).</summary>
    public static async Task<IReadOnlyList<IPAddress>> FindServersAsync(Adapters.NetworkAdapterInfo adapter, CancellationToken ct = default)
    {
        if (adapter.Mac is null || adapter.PrimaryAddress is null) return [];
        var xid = (uint)RandomNumberGenerator.GetInt32(int.MaxValue);
        var found = new System.Collections.Concurrent.ConcurrentDictionary<IPAddress, byte>();
        try
        {
            await MulticastListener.ListenAsync(adapter.PrimaryAddress, 68, true, null, [new IPEndPoint(IPAddress.Broadcast, 67)],
                BuildDiscover(Convert.FromHexString(adapter.Mac.Replace(":", "")), xid), TimeSpan.FromSeconds(3),
                (from, data) =>
                {
                    if (ParseOffer(data, xid) is { } offer) found.TryAdd(offer.ServerIp.Equals(IPAddress.Any) ? from.Address : offer.ServerIp, 0);
                }, ct).ConfigureAwait(false);
        }
        catch (SocketException) { }
        return [.. found.Keys];
    }

    internal static byte[] BuildDiscover(byte[] mac, uint xid)
    {
        var p = new byte[300];
        p[0] = 1; // BOOTREQUEST
        p[1] = 1; // Ethernet
        p[2] = 6;
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(4), xid);
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(10), 0x8000); // ask for broadcast replies
        mac.CopyTo(p, 28);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(236), 0x63825363); // magic cookie
        var i = 240;
        p[i++] = 53; p[i++] = 1; p[i++] = 1;          // DHCPDISCOVER
        p[i++] = 55; p[i++] = 3; p[i++] = 1; p[i++] = 3; p[i++] = 6; // mask, router, dns
        p[i] = 255;
        return p;
    }

    internal static DhcpServerInfo? ParseOffer(byte[] p, uint xid)
    {
        if (p.Length < 240 || p[0] != 2) return null;
        if (BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(4)) != xid) return null;
        if (BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(236)) != 0x63825363) return null;

        var offered = new IPAddress(p.AsSpan(16, 4));
        IPAddress server = new(p.AsSpan(20, 4)); // siaddr, replaced by option 54 when present
        IPAddress? mask = null, router = null;
        var type = 0;

        for (var i = 240; i < p.Length;)
        {
            var code = p[i++];
            if (code == 0) continue;
            if (code == 255 || i >= p.Length) break;
            var len = p[i++];
            if (i + len > p.Length) break;
            var value = p.AsSpan(i, len);
            switch (code)
            {
                case 53 when len == 1: type = value[0]; break;
                case 54 when len == 4: server = new IPAddress(value); break;
                case 1 when len == 4: mask = new IPAddress(value); break;
                case 3 when len >= 4: router = new IPAddress(value[..4]); break;
            }
            i += len;
        }

        return type == 2 ? new DhcpServerInfo(server, null, offered, mask, router) : null; // 2 = OFFER
    }
}
