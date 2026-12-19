using System.Net;
using Netrix.Core.Brands;
using Netrix.Core.Models;

namespace Netrix.Discovery.Model;

/// <summary>Everything the scan currently knows about one device (one IP + MAC pair).</summary>
public sealed class DiscoveredDevice
{
    public DiscoveredDevice(IPAddress ip) => Ip = ip;

    public IPAddress Ip { get; }
    public string? Mac { get; internal set; }
    /// <summary>Organisation that owns the MAC prefix (from the IEEE list).</summary>
    public string? MacVendor { get; internal set; }

    public string? Brand { get; internal set; }
    public BrandFamily Family { get; internal set; }
    public DeviceKind Kind { get; internal set; }
    public string? Model { get; internal set; }
    public string? SerialNumber { get; internal set; }
    public string? Firmware { get; internal set; }
    public string? Hostname { get; internal set; }

    public IPAddress? ReportedMask { get; internal set; }
    public IPAddress? ReportedGateway { get; internal set; }

    public SortedSet<int> OpenPorts { get; } = [];
    public string? HttpServer { get; internal set; }
    public string? HttpTitle { get; internal set; }
    public string? HttpRealm { get; internal set; }
    public List<string> Notes { get; } = [];
    public long? LatencyMs { get; internal set; }

    public DiscoverySource Sources { get; internal set; }

    /// <summary>True when the device's IP is inside one of the scanning adapter's subnets.</summary>
    public bool IsOnLocalSubnet { get; internal set; }

    public DateTimeOffset FirstSeen { get; } = DateTimeOffset.Now;
    public DateTimeOffset LastSeen { get; internal set; } = DateTimeOffset.Now;

    /// <summary>"0.0.0.0" style key used to group and sort.</summary>
    public uint IpValue => Core.Networking.Ipv4Subnet.ToUInt32(Ip);

    public override string ToString() => $"{Ip} {Mac} {Brand} {Model}";
}
