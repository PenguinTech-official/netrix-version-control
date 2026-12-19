using System.Net;
using System.Net.NetworkInformation;
using Netrix.Core.Networking;
using Netrix.Discovery.Model;
using PacketDotNet;
using SharpPcap;
using SharpPcap.LibPcap;

namespace Netrix.Discovery.Probes;

/// <summary>
/// Needs Npcap. Listens on the wire for ARP and local broadcasts from devices on any
/// IP series, and ARP-probes ranges outside your subnet (most devices answer an ARP
/// request for their own IP even when the asker is on another series).
/// </summary>
public sealed class NpcapProbe : IScanProbe
{
    public string Name => "Passive listen + ARP probe (Npcap)";

    /// <summary>True when Npcap (wpcap.dll) is installed and usable.</summary>
    public static bool IsAvailable()
    {
        try
        {
            return CaptureDeviceList.Instance.Count > 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or PcapException or TypeInitializationException or BadImageFormatException)
        {
            return false;
        }
    }

    public async Task RunAsync(ScanContext context, CancellationToken ct)
    {
        if (!IsAvailable())
        {
            context.Warn("Npcap is not installed: passive listening and ARP probing of other IP series were skipped.");
            return;
        }

        var adapter = context.Options.Adapter;
        var device = CaptureDeviceList.Instance.OfType<LibPcapLiveDevice>()
            .FirstOrDefault(d => d.Name.Contains(adapter.Id, StringComparison.OrdinalIgnoreCase));
        if (device is null || adapter.Mac is null || adapter.PrimaryAddress is null)
        {
            context.Warn($"Npcap can't open adapter '{adapter.Name}'.");
            return;
        }

        var ownMac = PhysicalAddress.Parse(adapter.Mac.Replace(":", "-"));
        var ownIp = adapter.PrimaryAddress;

        device.Open(new DeviceConfiguration { Mode = DeviceModes.Promiscuous, ReadTimeout = 250 });
        try
        {
            device.Filter = "arp or (udp and (port 67 or port 68 or port 5353 or port 1900 or port 137 or port 37020 or port 37810 or port 3702))";
            device.OnPacketArrival += (_, e) => Handle(context, e.GetPacket(), ownMac);
            device.StartCapture();

            var targets = BuildProbeTargets(context);
            if (targets.Count > 0)
            {
                context.Status($"ARP-probing {targets.Count} addresses on other IP series…");
                foreach (var target in targets)
                {
                    if (ct.IsCancellationRequested) break;
                    device.SendPacket(BuildArpRequest(ownMac, ownIp, target));
                    // ~1000 packets/s: gentle enough for small switches and cheap PoE units.
                    if (target.GetAddressBytes()[3] % 16 == 0)
                        await Task.Delay(15, ct).ConfigureAwait(false);
                }
            }

            context.Status("Listening for devices on the wire…");
            await Task.Delay(context.Options.ListenDuration, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            try { device.StopCapture(); } catch (PcapException) { }
            device.Close();
        }
    }

    private static List<IPAddress> BuildProbeTargets(ScanContext context)
    {
        var options = context.Options;
        var ranges = options.ExtraRanges.ToList();
        if (options.IncludeCommonDefaults) ranges.AddRange(ScanOptions.CommonDefaultRanges);

        return ranges
            .Distinct()
            .Where(r => r.UsableHostCount <= options.MaxSweepHosts)
            .Where(r => !options.Adapter.Subnets.Contains(r)) // own subnet is covered by SendARP
            .SelectMany(r => r.Hosts())
            .Distinct()
            .ToList();
    }

    private static Packet BuildArpRequest(PhysicalAddress ownMac, IPAddress ownIp, IPAddress target)
    {
        var broadcast = PhysicalAddress.Parse("FF-FF-FF-FF-FF-FF");
        var arp = new ArpPacket(ArpOperation.Request, PhysicalAddress.Parse("00-00-00-00-00-00"), target, ownMac, ownIp);
        return new EthernetPacket(ownMac, broadcast, EthernetType.Arp) { PayloadPacket = arp };
    }

    private static void Handle(ScanContext context, RawCapture raw, PhysicalAddress ownMac)
    {
        Packet packet;
        try { packet = raw.GetPacket(); }
        catch (Exception) { return; }

        if (packet is not EthernetPacket eth || eth.SourceHardwareAddress.Equals(ownMac)) return;

        if (eth.PayloadPacket is ArpPacket arp)
        {
            var ip = arp.SenderProtocolAddress;
            if (ip.Equals(IPAddress.Any)) return; // ARP probe from a device still choosing its IP
            context.Report(new Observation(ip, arp.Operation == ArpOperation.Response ? DiscoverySource.ArpProbe : DiscoverySource.Passive)
            {
                Mac = MacAddressFormat.Normalize(arp.SenderHardwareAddress.ToString()),
            });
            return;
        }

        if (eth.PayloadPacket is IPv4Packet ipv4 && ipv4.PayloadPacket is UdpPacket udp)
        {
            var mac = MacAddressFormat.Normalize(eth.SourceHardwareAddress.ToString());
            if (udp.SourcePort == 67 && udp.DestinationPort == 68)
            {
                var offer = DhcpProbe.ParseOffer(udp.PayloadData, xid: ReadXid(udp.PayloadData));
                if (offer is not null)
                    context.ReportDhcpServer(offer with { ServerIp = ipv4.SourceAddress, ServerMac = mac });
                context.Report(new Observation(ipv4.SourceAddress, DiscoverySource.Dhcp) { Mac = mac, Note = "DHCP server" });
                return;
            }

            // Unicast packets from other subnets carry the router's MAC, so only link-local
            // broadcast/multicast traffic tells us a device's real MAC.
            if (!ipv4.SourceAddress.Equals(IPAddress.Any) && IsBroadcastOrMulticast(ipv4.DestinationAddress))
                context.Report(new Observation(ipv4.SourceAddress, DiscoverySource.Passive) { Mac = mac });
        }
    }

    private static bool IsBroadcastOrMulticast(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b[0] is >= 224 and <= 239 || b[3] == 255;
    }

    // Passive offers belong to other clients' transactions: accept whatever xid they carry.
    private static uint ReadXid(byte[] p) =>
        p.Length >= 8 ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(4)) : 0;
}
