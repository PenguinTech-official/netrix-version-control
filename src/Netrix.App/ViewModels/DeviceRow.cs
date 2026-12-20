using CommunityToolkit.Mvvm.ComponentModel;
using Netrix.Core.Models;
using Netrix.Discovery.Model;

namespace Netrix.App.ViewModels;

public enum RowState { Normal, OtherSeries, Warning, Conflict }

/// <summary>One line in the scanner's device table.</summary>
public sealed partial class DeviceRow(DiscoveredDevice device) : ObservableObject
{
    public DiscoveredDevice Device { get; } = device;

    [ObservableProperty]
    private RowState _state;

    /// <summary>Second line under the IP ("Duplicate IP", "Other series", "Gateway"…).</summary>
    [ObservableProperty]
    private string? _tag;

    public DeviceKind Kind => Device.Kind;
    public string? Hostname => string.IsNullOrWhiteSpace(Device.Hostname) ? null : Device.Hostname;
    public string LatencyText => Device.LatencyMs is { } ms ? (ms < 1 ? "<1 ms" : $"{ms} ms") : "—";
    public long LatencySort => Device.LatencyMs ?? long.MaxValue;
    /// <summary>Open ports with their usual service ("554 RTSP"); at most three, then "+N".</summary>
    public IReadOnlyList<string> PortChips
    {
        get
        {
            var all = Device.OpenPorts.Select(p => Services.TryGetValue(p, out var name) ? $"{p} {name}" : p.ToString()).ToList();
            return all.Count <= 3 ? all : [.. all.Take(2), $"+{all.Count - 2}"];
        }
    }
    public IReadOnlyList<string> SourceChips => FoundVia.Length == 0 ? [] : FoundVia.Split(" · ");

    private static readonly Dictionary<int, string> Services = new()
    {
        [21] = "FTP", [22] = "SSH", [23] = "Telnet", [53] = "DNS", [80] = "HTTP", [443] = "HTTPS", [445] = "SMB",
        [554] = "RTSP", [3389] = "RDP", [4370] = "ZK", [4444] = "Sophos", [5000] = "SDK", [8000] = "Hik SDK",
        [8080] = "HTTP", [8443] = "HTTPS", [8899] = "ONVIF", [9100] = "Print", [10001] = "Texecom", [10443] = "HTTPS",
        [37777] = "Dahua", [6668] = "Tuya", [1883] = "MQTT", [161] = "SNMP", [139] = "NetBIOS", [3306] = "MySQL",
    };

    /// <summary>True for the PC running Netrix.</summary>
    public bool IsThisComputer { get; init; }

    /// <summary>NAME column: model, else hostname (the PC running Netrix shows as "This computer").</summary>
    public string NameText => IsThisComputer ? "This computer"
        : !string.IsNullOrWhiteSpace(Device.Model) ? Device.Model!
        : Hostname ?? "–";
    /// <summary>Hostname shown muted after the model, when both are known.</summary>
    public string? NameExtra => IsThisComputer ? Hostname : !string.IsNullOrWhiteSpace(Device.Model) && Hostname is { } h ? h : null;

    /// <summary>Phones and laptops use random ("locally administered") MACs for privacy: bit 2 of the first byte.</summary>
    public bool IsRandomMac => Device.Mac is { Length: >= 2 } m && byte.TryParse(m[..2], System.Globalization.NumberStyles.HexNumber, null, out var b) && (b & 0x02) != 0;

    /// <summary>MANUFACTURER column: brand, else MAC vendor, else a note about random MACs.</summary>
    public string Manufacturer => !string.IsNullOrWhiteSpace(Device.Brand) ? Device.Brand!
        : !string.IsNullOrWhiteSpace(Device.MacVendor) ? Device.MacVendor!
        : IsRandomMac ? "Private (randomized MAC)" : "–";

    /// <summary>What the drawer's detail rows don't already show: web page title, server, the device's own mask/gateway and notes.</summary>
    public string ExtraDetails => string.Join("\n", new[]
    {
        Device.HttpTitle is null ? null : $"Web page: {Device.HttpTitle}",
        Device.HttpServer is null ? null : $"Web server: {Device.HttpServer}",
        Device.ReportedMask is null ? null : $"Device mask: {Device.ReportedMask}",
        Device.ReportedGateway is null ? null : $"Device gateway: {Device.ReportedGateway}",
        Notes.Length > 0 ? Notes : null,
    }.Where(s => s is not null));

    /// <summary>Up to three port chips for the list (number only), then "+N".</summary>
    public IReadOnlyList<string> PortNumbers
    {
        get
        {
            var all = Device.OpenPorts.Select(p => p.ToString()).ToList();
            return all.Count <= 3 ? all : [.. all.Take(2), $"+{all.Count - 2}"];
        }
    }

    /// <summary>LATENCY column: ping time, or "arp" when the device only answered ARP (blocks ping).</summary>
    public string LatencyCell => Device.LatencyMs is { } ms ? (ms < 1 ? "<1 ms" : $"{ms} ms") : "arp";
    public bool LatencyIsArp => Device.LatencyMs is null;

    public string? FirmwareText => string.IsNullOrWhiteSpace(Device.Firmware) ? null : Device.Firmware;

    /// <summary>Open ports with service names for the details drawer ("554 RTSP · 8000 Hik SDK").</summary>
    public string PortsLong => Device.OpenPorts.Count == 0 ? "None found"
        : string.Join(" · ", Device.OpenPorts.Select(p => Services.TryGetValue(p, out var n) ? $"{p} {n}" : p.ToString()));

    public string Ip => Device.Ip.ToString();
    public uint IpSort => Device.IpValue;
    public string Mac => Device.Mac ?? "—";
    public string? MacVendor => Device.MacVendor;
    public string BrandModel => string.Join(" ", new[] { Device.Brand, Device.Model }.Where(s => !string.IsNullOrWhiteSpace(s))) is { Length: > 0 } s ? s : "Unknown";
    /// <summary>Main line in the list: brand and model, else the hostname, else the MAC vendor.</summary>
    public string Title => BrandModel != "Unknown" ? BrandModel : Hostname ?? (string.IsNullOrWhiteSpace(Device.MacVendor) ? "Unknown device" : $"{Device.MacVendor} device");
    /// <summary>Second line: type, plus the hostname when it isn't already the title.</summary>
    public string SubLine => Hostname is { } h && h != Title ? $"{KindLabel(Device.Kind)} · {h}" : KindLabel(Device.Kind);
    public string KindText => Device.Kind == DeviceKind.Unknown ? Device.MacVendor ?? "Unknown" : KindLabel(Device.Kind);

    public static string KindLabel(DeviceKind kind) => kind switch
    {
        DeviceKind.IpCamera => "IP camera",
        DeviceKind.Nvr => "NVR",
        DeviceKind.Dvr => "DVR / XVR",
        DeviceKind.Biometric => "Biometric",
        DeviceKind.Firewall => "Firewall",
        DeviceKind.Router => "Router / gateway",
        DeviceKind.Switch => "Switch",
        DeviceKind.AccessPoint => "Access point",
        DeviceKind.AlarmPanel => "Alarm panel",
        DeviceKind.IotDevice => "IoT device",
        DeviceKind.Computer => "Computer",
        DeviceKind.Printer => "Printer",
        _ => "Unknown",
    };
    public string Serial => Device.SerialNumber ?? "—";
    public string? Firmware => Device.Firmware;
    public string Ports => Device.OpenPorts.Count == 0 ? "—" : string.Join(" ", Device.OpenPorts);
    public string FoundVia => Describe(Device.Sources);
    public string Notes => string.Join("\n", Device.Notes);
    public bool HasNotes => Device.Notes.Count > 0;
    public string Details => string.Join("\n", new[]
    {
        Device.HttpTitle is null ? null : $"Web page: {Device.HttpTitle}",
        Device.HttpServer is null ? null : $"Web server: {Device.HttpServer}",
        Device.ReportedMask is null ? null : $"Device mask: {Device.ReportedMask}",
        Device.ReportedGateway is null ? null : $"Device gateway: {Device.ReportedGateway}",
        Device.LatencyMs is null ? null : $"Ping: {Device.LatencyMs} ms",
        FoundVia.Length > 0 ? $"Found via: {FoundVia}" : null,
        Device.OpenPorts.Count > 0 ? $"Open ports: {Ports}" : null,
        Notes.Length > 0 ? Notes : null,
    }.Where(s => s is not null));

    /// <summary>Best URL to open the device's web page, or null if no web port is open.</summary>
    public string? WebUrl
    {
        get
        {
            var p = Device.OpenPorts;
            if (p.Contains(80)) return $"http://{Ip}/";
            if (p.Contains(443)) return $"https://{Ip}/";
            if (p.Contains(8080)) return $"http://{Ip}:8080/";
            if (p.Contains(8443)) return $"https://{Ip}:8443/";
            if (p.Contains(4444)) return $"https://{Ip}:4444/";
            if (p.Contains(10443)) return $"https://{Ip}:10443/";
            return null;
        }
    }

    public void Refresh() => OnPropertyChanged(string.Empty);

    public Device ToEntity() => new()
    {
        IpAddress = Ip,
        MacAddress = Device.Mac,
        Kind = Device.Kind,
        Brand = Device.Brand,
        Family = Device.Family,
        Model = Device.Model,
        SerialNumber = Device.SerialNumber,
        Firmware = Device.Firmware,
        OpenPorts = Device.OpenPorts.Count > 0 ? string.Join(",", Device.OpenPorts) : null,
        DisplayName = Device.Hostname,
    };

    private static string Describe(DiscoverySource s)
    {
        var parts = new List<string>();
        if (s.HasFlag(DiscoverySource.Sadp)) parts.Add("SADP");
        if (s.HasFlag(DiscoverySource.DahuaDiscovery)) parts.Add("Dahua search");
        if (s.HasFlag(DiscoverySource.Onvif)) parts.Add("ONVIF");
        if (s.HasFlag(DiscoverySource.Ssdp)) parts.Add("UPnP");
        if (s.HasFlag(DiscoverySource.ArpProbe) || s.HasFlag(DiscoverySource.ArpTable)) parts.Add("ARP");
        if (s.HasFlag(DiscoverySource.Passive)) parts.Add("Passive");
        if (s.HasFlag(DiscoverySource.Ping)) parts.Add("Ping");
        if (s.HasFlag(DiscoverySource.Dhcp)) parts.Add("DHCP");
        if (s.HasFlag(DiscoverySource.Http)) parts.Add("Web");
        return string.Join(" · ", parts);
    }
}
