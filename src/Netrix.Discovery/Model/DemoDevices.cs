using System.Net;
using Netrix.Core.Models;

namespace Netrix.Discovery.Model;

/// <summary>Sample devices for "Netrix --demo": one of each kind Netrix handles, so every page can be tried without a site.</summary>
public static class DemoDevices
{
    public static IReadOnlyList<DiscoveredDevice> Create()
    {
        const DiscoverySource arp = DiscoverySource.ArpProbe;
        (string Ip, string Mac, string? Vendor, string? Brand, string? Model, DeviceKind Kind, string? Host, long? Ms, int[] Ports, string? Serial, string? Fw, DiscoverySource Src)[] rows =
        [
            ("192.168.1.1", "1C:BF:CE:1D:6F:44", "TP-Link", "TP-Link", "ER605", DeviceKind.Router, "gateway", 1, [53, 80, 443], null, null, arp | DiscoverySource.Ping),
            ("192.168.1.2", "00:0D:B9:4A:11:20", "Fortinet", "Fortinet", "FortiGate 60F", DeviceKind.Firewall, null, 1, [22, 80, 443, 8443], "FGT60FTK2209", "v7.2.8", arp | DiscoverySource.Http),
            ("192.168.1.3", "B4:FB:E4:22:90:0A", "Ubiquiti", "Ubiquiti", "UniFi U6 Lite", DeviceKind.AccessPoint, "U6-Lite-Lobby", 2, [22, 443], null, "6.6.77", arp),
            ("192.168.1.4", "5C:A6:E6:10:4B:01", "TP-Link", "TP-Link", "TL-SG2210P", DeviceKind.Switch, null, 1, [80], null, null, arp),
            ("192.168.1.20", "70:85:C2:6A:01:9B", "ASRock", null, null, DeviceKind.Computer, "RECEPTION-PC", 1, [135, 139, 445, 3389], null, null, arp | DiscoverySource.Ping),
            ("192.168.1.30", "00:26:73:11:2C:40", "Ricoh", "Ricoh", "MP 2014", DeviceKind.Printer, null, 3, [21, 80, 443, 515, 631, 9100], null, null, arp),
            ("192.168.1.40", "00:1D:94:0A:22:51", "Texecom", "Texecom", "SmartCom / ComIP", DeviceKind.AlarmPanel, null, 6, [10001], null, null, arp),
            ("192.168.1.57", "D8:1F:12:3A:88:01", "Tuya Smart", "Ravoz", "4 Gang Switch Module", DeviceKind.IotDevice, "ESP-3A8801", 9, [6668], null, null, arp | DiscoverySource.Passive),
            ("192.168.1.64", "BC:AD:28:00:00:01", "Hikvision", "Hikvision", "DS-2CD2143G2-I", DeviceKind.IpCamera, null, 3, [80, 554, 8000], "G12345678", "V5.7.15", DiscoverySource.Sadp | DiscoverySource.Onvif),
            ("192.168.1.77", "1E:26:9B:60:D0:77", null, null, null, DeviceKind.Unknown, null, null, [], null, null, DiscoverySource.ArpTable),
            ("192.168.1.109", "3C:EF:8C:00:00:01", "Dahua", "CP Plus", "CP-UVR-0801E1", DeviceKind.Dvr, null, 2, [80, 554, 37777], "7K0A1B2C3D", "4.001.0000000.3", DiscoverySource.DahuaDiscovery),
            ("192.168.1.110", "24:28:FD:00:00:09", "Hikvision", "Prama", "PT-NR108", DeviceKind.Nvr, null, 2, [80, 443, 554, 8000], "PRN0820231", "V4.74.105", DiscoverySource.Sadp),
            ("192.168.1.201", "00:17:61:10:A2:3F", "ZKTeco", "eSSL", "X990", DeviceKind.Biometric, null, 4, [80, 4370], "CKJT204960012", "Ver 6.60", arp | DiscoverySource.Ping),
            ("192.168.1.108", "3C:EF:8C:2A:10:4E", "Dahua", "CP Plus", "CP-UNC-TA21PL3", DeviceKind.IpCamera, null, 3, [80, 554, 37777], "8L0C2D4E6F", "2.800.0000000.13", DiscoverySource.DahuaDiscovery),
            ("192.168.0.64", "BC:AD:28:00:00:07", "Hikvision", "Hikvision", "DS-2CD1023G0-I", DeviceKind.IpCamera, null, null, [], "G87654321", "V5.6.3", DiscoverySource.Sadp),
        ];
        return [.. rows.Select(r =>
        {
            var d = new DiscoveredDevice(IPAddress.Parse(r.Ip))
            {
                Mac = r.Mac, MacVendor = r.Vendor, Brand = r.Brand,
                Family = r.Brand is null ? Netrix.Core.Brands.BrandFamily.Unknown : Netrix.Core.Brands.BrandCatalog.Resolve(r.Brand).Family, Model = r.Model, Kind = r.Kind, Hostname = r.Host,
                IsOnLocalSubnet = r.Ip.StartsWith("192.168.1.", StringComparison.Ordinal), LatencyMs = r.Ms,
                SerialNumber = r.Serial, Firmware = r.Fw, Sources = r.Src,
            };
            if (r.Ip == "192.168.0.64") d.Notes.Add("Not activated (set a password with SADP / Netrix)");
            if (r.Ip == "192.168.1.108") d.Notes.Add("Not initialised");
            foreach (var p in r.Ports) d.OpenPorts.Add(p);
            return d;
        })];
    }

    /// <summary>The demo's 10-port PoE switch at 192.168.1.4, wired to the demo devices.</summary>
    public static Netrix.Discovery.Switches.SwitchReport SampleSwitch()
    {
        Netrix.Discovery.Switches.SwitchPort P(int n, bool up, long? speed, bool? poe, params string[] macs) =>
            new(n, n, $"GigabitEthernet1/0/{n}", null, up, speed, n == 6 ? 42 : 0, poe, macs, null);
        var uplink = new Netrix.Discovery.Switches.SwitchPort(10, 10, "GigabitEthernet1/0/10", "Uplink to router", true, 1000, 0, null,
            ["1C:BF:CE:1D:6F:44", "00:0D:B9:4A:11:20", "70:85:C2:6A:01:9B", "00:26:73:11:2C:40", "1C:BF:CE:1D:6F:45"],
            new("ER605", "LAN1", "1C:BF:CE:1D:6F:44", null));
        Netrix.Discovery.Switches.SwitchPort[] ports =
        [
            P(1, true, 100, true, "BC:AD:28:00:00:01"),
            P(2, true, 100, true, "3C:EF:8C:2A:10:4E"),
            P(3, true, 100, true, "BC:AD:28:00:00:07"),
            P(4, true, 1000, false, "24:28:FD:00:00:09"),
            P(5, true, 1000, false, "3C:EF:8C:00:00:01"),
            P(6, true, 100, true, "00:17:61:10:A2:3F"),
            P(7, true, 1000, true, "B4:FB:E4:22:90:0A", "D8:1F:12:3A:88:01", "1E:26:9B:60:D0:77", "6A:11:22:33:44:55"),
            P(8, false, null, false),
            P(9, true, 100, false, "00:1D:94:0A:22:51"),
            uplink,
        ];
        return new(System.Net.IPAddress.Parse("192.168.1.4"), "PoE-Switch-Rack1", "TP-Link JetStream 10-Port Gigabit PoE+ (demo)", ports, 116, 38, []);
    }
}
