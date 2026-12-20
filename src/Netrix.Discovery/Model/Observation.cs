using System.Net;
using Netrix.Core.Models;

namespace Netrix.Discovery.Model;

/// <summary>Where a piece of information about a device came from.</summary>
[Flags]
public enum DiscoverySource
{
    None = 0,
    ArpTable = 1 << 0,
    ArpProbe = 1 << 1,
    Ping = 1 << 2,
    Passive = 1 << 3,
    Onvif = 1 << 4,
    Sadp = 1 << 5,
    DahuaDiscovery = 1 << 6,
    PortScan = 1 << 7,
    Http = 1 << 8,
    Dhcp = 1 << 9,
    NetBios = 1 << 10,
    Ssdp = 1 << 11,
}

/// <summary>
/// One fact (or a set of facts) a probe learned about one device. The scan
/// engine merges observations into <see cref="DiscoveredDevice"/>s.
/// </summary>
public sealed record Observation(IPAddress Ip, DiscoverySource Source)
{
    /// <summary>Normalised MAC (AA:BB:CC:DD:EE:FF) when known.</summary>
    public string? Mac { get; init; }
    public string? Brand { get; init; }
    public string? Model { get; init; }
    public string? SerialNumber { get; init; }
    public string? Firmware { get; init; }
    public string? Hostname { get; init; }
    public DeviceKind? Kind { get; init; }
    /// <summary>Subnet mask the device reports for itself (from SADP / Dahua replies).</summary>
    public IPAddress? ReportedMask { get; init; }
    public IPAddress? ReportedGateway { get; init; }
    public IReadOnlyCollection<int>? OpenPorts { get; init; }
    public string? HttpServer { get; init; }
    public string? HttpTitle { get; init; }
    public string? HttpRealm { get; init; }
    /// <summary>Extra text shown in device details (e.g. "Not activated").</summary>
    public string? Note { get; init; }
    /// <summary>Round-trip time from ping, in ms.</summary>
    public long? LatencyMs { get; init; }
}
