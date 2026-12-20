using Netrix.Core.Networking;
using Netrix.Discovery.Adapters;

namespace Netrix.Discovery.Model;

[Flags]
public enum ScanMethods
{
    None = 0,
    /// <summary>ARP resolution of every address in the adapter's own subnets (no Npcap needed).</summary>
    ArpSweep = 1 << 0,
    /// <summary>Ping sweep (finds routed devices that answer ICMP).</summary>
    Ping = 1 << 1,
    /// <summary>ONVIF WS-Discovery multicast.</summary>
    Onvif = 1 << 2,
    /// <summary>Hikvision / Prama SADP and Dahua / CP Plus discovery multicast.</summary>
    VendorDiscovery = 1 << 3,
    /// <summary>TCP port fingerprint + HTTP banner.</summary>
    PortScan = 1 << 4,
    /// <summary>Look for DHCP servers (finds a second / rogue DHCP).</summary>
    Dhcp = 1 << 5,
    /// <summary>Npcap: listen to traffic and ARP-probe other IP series. Ignored if Npcap is missing.</summary>
    Passive = 1 << 6,
    /// <summary>UPnP / SSDP search: routers, NVRs, smart TVs, printers and media boxes announce themselves.</summary>
    Upnp = 1 << 7,

    Default = ArpSweep | Ping | Onvif | VendorDiscovery | PortScan | Dhcp | Passive | Upnp,
}

public sealed class ScanOptions
{
    public required NetworkAdapterInfo Adapter { get; init; }

    /// <summary>Extra ranges to probe besides the adapter's own subnets (e.g. 192.168.100.0/24).</summary>
    public IReadOnlyList<Ipv4Subnet> ExtraRanges { get; init; } = [];

    /// <summary>Also ARP-probe common factory-default ranges (needs Npcap for ranges outside your subnet).</summary>
    public bool IncludeCommonDefaults { get; init; } = true;

    public ScanMethods Methods { get; init; } = ScanMethods.Default;

    /// <summary>How long to listen for multicast / passive replies.</summary>
    public TimeSpan ListenDuration { get; init; } = TimeSpan.FromSeconds(6);

    public TimeSpan PortTimeout { get; init; } = TimeSpan.FromMilliseconds(700);

    /// <summary>Largest subnet that will be swept host-by-host (protects against /8 sweeps).</summary>
    public int MaxSweepHosts { get; init; } = 4096;

    /// <summary>Ranges technicians most often meet as factory defaults.</summary>
    public static IReadOnlyList<Ipv4Subnet> CommonDefaultRanges { get; } =
    [
        Ipv4Subnet.Parse("192.168.0.0/24"),
        Ipv4Subnet.Parse("192.168.1.0/24"),   // Hikvision .64, Dahua/CP Plus .108, ZKTeco/eSSL .201
        Ipv4Subnet.Parse("192.168.100.0/24"),
        Ipv4Subnet.Parse("192.168.226.0/24"), // older Hikvision NVR PoE ports
        Ipv4Subnet.Parse("192.168.254.0/24"), // Hikvision NVR internal PoE network
        Ipv4Subnet.Parse("10.0.0.0/24"),
        Ipv4Subnet.Parse("10.1.1.0/24"),
        Ipv4Subnet.Parse("172.16.0.0/24"),
    ];
}

/// <summary>Port list probed on every live host; chosen to fingerprint the brands Netrix supports.</summary>
public static class FingerprintPorts
{
    public static IReadOnlyList<int> All { get; } =
    [
        21, 22, 23, 80, 443, 554, 2020, 3389, 445, 135, 139, 4370, 4444, 5000, 6668,
        8000, 8080, 8443, 8899, 9000, 9100, 37777, 37778, 34567, 10443, 10001,
    ];
}
