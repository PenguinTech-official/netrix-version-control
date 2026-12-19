using System.Net;
using Netrix.Core.Networking;
using Netrix.Discovery.Adapters;
using Netrix.Discovery.Model;
using Netrix.Discovery.Probes;

namespace Netrix.Discovery.Conflicts;

public enum ConflictKind
{
    DuplicateIp,
    DuplicateMac,
    MultipleDhcpServers,
    LinkLocal,
    GatewayOutsideSubnet,
    NotActivated,
}

public enum ConflictSeverity { Info, Warning, Critical }

public sealed record Conflict(ConflictKind Kind, ConflictSeverity Severity, string Title, string Detail, IReadOnlyList<IPAddress> Addresses);

/// <summary>A subnet (IP series) seen during the scan.</summary>
public sealed record SeenSubnet(Ipv4Subnet Subnet, int DeviceCount, bool IsLocal, bool HasDhcpServer, bool IsLinkLocal);

public static class ConflictDetector
{
    private static readonly Ipv4Subnet LinkLocalRange = Ipv4Subnet.Parse("169.254.0.0/16");

    public static IReadOnlyList<Conflict> Detect(
        IReadOnlyList<DiscoveredDevice> devices,
        IReadOnlyCollection<DhcpServerInfo> dhcpServers,
        NetworkAdapterInfo adapter)
    {
        var conflicts = new List<Conflict>();

        // Same IP answered by different MACs.
        foreach (var group in devices.Where(d => d.Mac is not null).GroupBy(d => d.IpValue))
        {
            var macs = group.Select(d => d.Mac!).Distinct().ToList();
            if (macs.Count < 2) continue;
            var ip = group.First().Ip;
            var names = string.Join(", ", group.Select(d => $"{d.Mac} ({d.Brand ?? d.MacVendor ?? "unknown"} {d.Model})".Trim()));
            conflicts.Add(new Conflict(ConflictKind.DuplicateIp, ConflictSeverity.Critical,
                $"Duplicate IP {ip}",
                $"{macs.Count} devices answer: {names}. Often factory-default cameras — change one of them.",
                [ip]));
        }

        // Same MAC on several IPs: one device with several addresses, or a router doing proxy ARP.
        var gateways = adapter.Gateways.Select(Ipv4Subnet.ToUInt32).ToHashSet();
        foreach (var group in devices.Where(d => d.Mac is not null).GroupBy(d => d.Mac))
        {
            var ips = group.Select(d => d.Ip).DistinctBy(Ipv4Subnet.ToUInt32).ToList();
            if (ips.Count < 2) continue;
            var viaGateway = ips.Any(ip => gateways.Contains(Ipv4Subnet.ToUInt32(ip)));
            conflicts.Add(new Conflict(ConflictKind.DuplicateMac, ConflictSeverity.Info,
                $"One MAC on {ips.Count} IPs ({group.Key})",
                viaGateway
                    ? "The router answers for several addresses (proxy ARP or secondary IPs)."
                    : $"Same device answers on {string.Join(", ", ips)} — it has more than one IP, or two devices share a MAC.",
                ips));
        }

        // More than one DHCP server.
        var servers = dhcpServers.DistinctBy(s => s.ServerIp.ToString()).ToList();
        if (servers.Count > 1)
        {
            conflicts.Add(new Conflict(ConflictKind.MultipleDhcpServers, ConflictSeverity.Critical,
                $"{servers.Count} DHCP servers on this network",
                string.Join("; ", servers.Select(s => $"{s.ServerIp} offers {s.OfferedIp}/{s.Mask}")) +
                ". Usually an ISP router or Wi-Fi access point left in router mode.",
                servers.Select(s => s.ServerIp).ToList()));
        }

        foreach (var d in devices)
        {
            if (LinkLocalRange.Contains(d.Ip))
            {
                conflicts.Add(new Conflict(ConflictKind.LinkLocal, ConflictSeverity.Warning,
                    $"Link-local device {d.Ip}",
                    "It didn't get an address from DHCP and has no static IP.", [d.Ip]));
            }

            if (d.ReportedMask is not null && d.ReportedGateway is not null && !d.ReportedGateway.Equals(IPAddress.Any))
            {
                var prefix = MaskToPrefix(d.ReportedMask);
                if (prefix is not null && !new Ipv4Subnet(d.Ip, prefix.Value).Contains(d.ReportedGateway))
                {
                    conflicts.Add(new Conflict(ConflictKind.GatewayOutsideSubnet, ConflictSeverity.Warning,
                        $"Wrong gateway on {d.Ip}",
                        $"Gateway {d.ReportedGateway} is outside its subnet ({d.Ip}/{prefix}). Remote viewing won't work.", [d.Ip]));
                }
            }

            if (d.Notes.Any(n => n.StartsWith("Not activated", StringComparison.OrdinalIgnoreCase) || n.StartsWith("Not initialised", StringComparison.OrdinalIgnoreCase)))
            {
                conflicts.Add(new Conflict(ConflictKind.NotActivated, ConflictSeverity.Info,
                    $"{d.Brand} {d.Model} at {d.Ip} is not activated",
                    "Set an admin password before it can be used.", [d.Ip]));
            }
        }

        return conflicts.OrderByDescending(c => c.Severity).ToList();
    }

    /// <summary>Groups devices into the IP series they live on.</summary>
    public static IReadOnlyList<SeenSubnet> Subnets(
        IReadOnlyList<DiscoveredDevice> devices,
        IReadOnlyCollection<DhcpServerInfo> dhcpServers,
        NetworkAdapterInfo adapter)
    {
        var local = adapter.Subnets.ToList();
        Ipv4Subnet SubnetOf(IPAddress ip, IPAddress? reportedMask)
        {
            var own = local.FirstOrDefault(s => s.Contains(ip));
            if (own != default) return own;
            if (LinkLocalRange.Contains(ip)) return LinkLocalRange;
            var prefix = reportedMask is null ? null : MaskToPrefix(reportedMask);
            return new Ipv4Subnet(ip, prefix is >= 8 and <= 30 ? prefix.Value : 24);
        }

        var groups = devices
            .GroupBy(d => SubnetOf(d.Ip, d.ReportedMask))
            .ToDictionary(g => g.Key, g => g.Select(d => d.IpValue).Distinct().Count());

        foreach (var s in dhcpServers)
            groups.TryAdd(SubnetOf(s.ServerIp, s.Mask), 0);
        foreach (var s in local)
            groups.TryAdd(s, 0);

        return groups
            .Select(kv => new SeenSubnet(kv.Key, kv.Value, local.Contains(kv.Key),
                dhcpServers.Any(s => kv.Key.Contains(s.ServerIp)), kv.Key == LinkLocalRange))
            .OrderByDescending(s => s.IsLocal)
            .ThenBy(s => s.Subnet.Network)
            .ToList();
    }

    internal static int? MaskToPrefix(IPAddress mask) =>
        Ipv4Subnet.TryParse($"0.0.0.0 {mask}", out var s) ? s.Value.PrefixLength : null;
}
