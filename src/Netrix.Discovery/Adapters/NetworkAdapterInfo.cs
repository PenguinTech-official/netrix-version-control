using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Netrix.Core.Networking;

namespace Netrix.Discovery.Adapters;

/// <summary>An IPv4-capable network adapter on this PC.</summary>
public sealed record NetworkAdapterInfo(
    string Id,
    string Name,
    string Description,
    int InterfaceIndex,
    string? Mac,
    IReadOnlyList<AdapterAddress> Addresses,
    IReadOnlyList<IPAddress> Gateways,
    bool DhcpEnabled,
    NetworkInterfaceType Type,
    bool IsUp,
    IReadOnlyList<IPAddress> DnsServers)
{
    public IEnumerable<Ipv4Subnet> Subnets => Addresses.Select(a => a.Subnet).Distinct();

    public IPAddress? PrimaryAddress => Addresses.FirstOrDefault()?.Address;

    public bool IsOnLink(IPAddress ip) => Addresses.Any(a => a.Subnet.Contains(ip));

    public string DisplayName =>
        $"{Name} · {(Addresses.Count > 0 ? string.Join(", ", Addresses.Select(a => $"{a.Address}/{a.Subnet.PrefixLength}")) : "no IPv4")} · {Description}";

    public override string ToString() => DisplayName;
}

public sealed record AdapterAddress(IPAddress Address, Ipv4Subnet Subnet);

public static class NetworkAdapters
{
    /// <summary>Physical-ish IPv4 adapters (Ethernet, Wi-Fi, USB), up ones first.</summary>
    public static IReadOnlyList<NetworkAdapterInfo> List()
    {
        var result = new List<NetworkAdapterInfo>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;

            IPInterfaceProperties props;
            IPv4InterfaceProperties? v4;
            try
            {
                props = nic.GetIPProperties();
                v4 = props.GetIPv4Properties();
            }
            catch (NetworkInformationException)
            {
                continue;
            }
            if (v4 is null) continue;

            var addresses = props.UnicastAddresses
                .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(u => new AdapterAddress(u.Address, new Ipv4Subnet(u.Address, u.PrefixLength)))
                .ToList();

            var gateways = props.GatewayAddresses
                .Select(g => g.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any))
                .ToList();

            var mac = nic.GetPhysicalAddress().GetAddressBytes();
            result.Add(new NetworkAdapterInfo(
                nic.Id, nic.Name, nic.Description, v4.Index,
                mac.Length == 6 ? Convert.ToHexString(mac).Chunk(2).Select(c => new string(c)).Aggregate((a, b) => a + ":" + b) : null,
                addresses, gateways, v4.IsDhcpEnabled, nic.NetworkInterfaceType,
                nic.OperationalStatus == OperationalStatus.Up,
                props.DnsAddresses.Where(d => d.AddressFamily == AddressFamily.InterNetwork).ToList()));
        }

        return result
            .OrderByDescending(a => a.IsUp)
            .ThenByDescending(a => a.Gateways.Count > 0)
            .ThenBy(a => a.Name)
            .ToList();
    }
}
