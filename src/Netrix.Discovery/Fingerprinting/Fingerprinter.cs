using Netrix.Core.Brands;
using Netrix.Core.Models;
using Netrix.Discovery.Model;

namespace Netrix.Discovery.Fingerprinting;

/// <summary>
/// Turns everything observed about a device into brand, protocol family, model and kind.
/// Stronger signals win: vendor discovery replies &gt; ONVIF &gt; web page &gt; MAC vendor &gt; open ports.
/// </summary>
public static class Fingerprinter
{
    private static readonly DiscoverySource[] Priority =
    [
        DiscoverySource.Sadp, DiscoverySource.DahuaDiscovery, DiscoverySource.Onvif,
        DiscoverySource.Http, DiscoverySource.Ssdp, DiscoverySource.PortScan, DiscoverySource.Dhcp,
        DiscoverySource.ArpProbe, DiscoverySource.ArpTable, DiscoverySource.Passive, DiscoverySource.Ping,
    ];

    public static void Apply(DiscoveredDevice device, IReadOnlyList<Observation> observations, OuiDatabase oui, bool isGateway)
    {
        var ordered = observations.OrderBy(o => Array.IndexOf(Priority, o.Source) is var i and >= 0 ? i : 99).ToList();

        device.Sources = observations.Aggregate(DiscoverySource.None, (acc, o) => acc | o.Source);
        device.Model = ordered.Select(o => o.Model).FirstOrDefault(Has);
        device.SerialNumber = ordered.Select(o => o.SerialNumber).FirstOrDefault(Has);
        device.Firmware = ordered.Select(o => o.Firmware).FirstOrDefault(Has);
        device.Hostname = ordered.Select(o => o.Hostname).FirstOrDefault(Has);
        device.ReportedMask = ordered.Select(o => o.ReportedMask).FirstOrDefault(m => m is not null);
        device.ReportedGateway = ordered.Select(o => o.ReportedGateway).FirstOrDefault(m => m is not null);
        device.HttpServer = ordered.Select(o => o.HttpServer).FirstOrDefault(Has);
        device.HttpTitle = ordered.Select(o => o.HttpTitle).FirstOrDefault(Has);
        device.HttpRealm = ordered.Select(o => o.HttpRealm).FirstOrDefault(Has);
        device.LatencyMs = observations.Select(o => o.LatencyMs).LastOrDefault(l => l is not null) ?? device.LatencyMs;
        device.MacVendor = oui.Lookup(device.Mac);

        device.OpenPorts.Clear();
        foreach (var p in observations.Where(o => o.OpenPorts is not null).SelectMany(o => o.OpenPorts!))
            device.OpenPorts.Add(p);

        device.Notes.Clear();
        device.Notes.AddRange(observations.Select(o => o.Note).Where(Has).Distinct()!);

        var (brand, family) = DetectBrand(device, ordered);
        device.Brand = brand;
        device.Family = family;
        device.Kind = DetectKind(device, ordered, isGateway);
    }

    internal static (string? Brand, BrandFamily Family) DetectBrand(DiscoveredDevice d, IReadOnlyList<Observation> ordered)
    {
        // 1. Model naming beats everything: OEM units report the maker's protocol but their own model codes.
        var fromModel = BrandFromModel(d.Model);
        if (fromModel is not null) return fromModel.Value;

        // 2. Brand stated by a discovery protocol (SADP, Dahua, ONVIF "name" scope).
        foreach (var reported in ordered.Where(o => o.Source is DiscoverySource.Sadp or DiscoverySource.DahuaDiscovery or DiscoverySource.Onvif or DiscoverySource.Ssdp)
                     .Select(o => o.Brand).Where(Has))
        {
            var info = BrandCatalog.Resolve(reported);
            if (info.Family != BrandFamily.Unknown) return (info.Name, info.Family);
        }

        // 3. Web page text.
        var web = $"{d.HttpTitle} {d.HttpServer} {d.HttpRealm}";
        var fromWeb = BrandFromText(web);
        if (fromWeb is not null) return fromWeb.Value;
        if (Contains(d.HttpServer, "App-webs") || Contains(d.HttpServer, "DNVRS-Webs") || Contains(d.HttpServer, "Hikvision-Webs"))
            return ("Hikvision", BrandFamily.Hikvision);
        // FortiGate admin pages hide the server name behind this fixed placeholder.
        if (d.HttpServer == "xxxxxxxx-xxxxx") return ("Fortinet", BrandFamily.Fortinet);

        // 4. MAC vendor.
        var fromMac = BrandFromText(d.MacVendor);
        if (fromMac is not null) return fromMac.Value;

        // 5. Port signature (weakest).
        var ports = d.OpenPorts;
        if (ports.Contains(37777)) return ("Dahua family", BrandFamily.Dahua);
        if (ports.Contains(4370)) return ("ZKTeco family", BrandFamily.ZkTeco);
        if (ports.Contains(2020) && ports.Contains(554)) return ("TP-Link / Tapo", BrandFamily.TpLink);
        if (ports.Contains(8000) && ports.Contains(554)) return ("Hikvision family", BrandFamily.Hikvision);
        if (ports.Contains(6668)) return ("Tuya", BrandFamily.Tuya);
        if (ports.Contains(4444)) return ("Sophos", BrandFamily.Sophos);
        // Texecom SmartCom / ComIP: the Connect/UDL port with no web or video service beside it.
        if (ports.Contains(10001) && !ports.Overlaps([80, 443, 554, 8000, 37777])) return ("Texecom (SmartCom / ComIP)", BrandFamily.Texecom);

        // Fall back to whatever ONVIF/other reported, even if unknown to the catalog.
        var anyReported = ordered.Select(o => o.Brand).FirstOrDefault(Has);
        return (anyReported ?? ShortVendor(d.MacVendor), BrandFamily.Unknown);
    }

    internal static (string, BrandFamily)? BrandFromModel(string? model)
    {
        if (!Has(model)) return null;
        var m = model!.Trim().ToUpperInvariant();
        if (m.StartsWith("CP-")) return ("CP Plus", BrandFamily.Dahua);
        if (m.StartsWith("DS-") || m.StartsWith("IDS-")) return ("Hikvision", BrandFamily.Hikvision);
        // Prama model codes begin "PT-" (Prama Hikvision India). Verify against more units.
        if (m.StartsWith("PT-")) return ("Prama", BrandFamily.Hikvision);
        if (m.StartsWith("DH-") || m.StartsWith("DHI-")) return ("Dahua", BrandFamily.Dahua);
        if (m.StartsWith("TAPO")) return ("Tapo", BrandFamily.TpLink);
        return null;
    }

    internal static (string, BrandFamily)? BrandFromText(string? text)
    {
        if (!Has(text)) return null;
        if (Contains(text, "CP PLUS") || Contains(text, "CP-PLUS") || Contains(text, "CPPLUS") || Contains(text, "Aditya Infotech")) return ("CP Plus", BrandFamily.Dahua);
        if (Contains(text, "Prama")) return ("Prama", BrandFamily.Hikvision);
        if (Contains(text, "Hikvision")) return ("Hikvision", BrandFamily.Hikvision);
        if (Contains(text, "Dahua")) return ("Dahua", BrandFamily.Dahua);
        if (Contains(text, "Tapo")) return ("Tapo", BrandFamily.TpLink);
        if (Contains(text, "TP-LINK") || Contains(text, "TP-Link")) return ("TP-Link", BrandFamily.TpLink);
        if (Contains(text, "ZKTeco") || Contains(text, "ZKSoftware") || Contains(text, "ZK Technology")) return ("ZKTeco", BrandFamily.ZkTeco);
        if (Contains(text, "eSSL")) return ("eSSL", BrandFamily.ZkTeco);
        if (Contains(text, "Sophos")) return ("Sophos", BrandFamily.Sophos);
        if (Contains(text, "Fortinet") || Contains(text, "FortiGate")) return ("Fortinet", BrandFamily.Fortinet);
        if (Contains(text, "Texecom")) return ("Texecom", BrandFamily.Texecom);
        if (Contains(text, "Tuya")) return ("Tuya", BrandFamily.Tuya);
        return null;
    }

    internal static DeviceKind DetectKind(DiscoveredDevice d, IReadOnlyList<Observation> ordered, bool isGateway)
    {
        var model = (d.Model ?? "").ToUpperInvariant();
        if (d.Family is BrandFamily.Sophos or BrandFamily.Fortinet) return DeviceKind.Firewall;
        if (d.Family == BrandFamily.ZkTeco || d.OpenPorts.Contains(4370)) return DeviceKind.Biometric;

        // Model-code conventions (more reliable than channel counts).
        if (model.StartsWith("CP-UNR") || model.StartsWith("DS-76") || model.StartsWith("DS-77") || model.StartsWith("DS-96") || model.Contains("NVR"))
            return DeviceKind.Nvr;
        if (model.StartsWith("CP-UVR") || model.StartsWith("DS-71") || model.StartsWith("DS-72") || model.StartsWith("DS-73")
            || model.StartsWith("IDS-72") || model.Contains("XVR") || model.Contains("DVR") || model.Contains("HCVR"))
            return DeviceKind.Dvr;
        if (model.StartsWith("CP-UNC") || model.StartsWith("DS-2CD") || model.StartsWith("DS-2DE") || model.StartsWith("IPC-"))
            return DeviceKind.IpCamera;

        var reported = ordered.Select(o => o.Kind).FirstOrDefault(k => k is not null && k != DeviceKind.Unknown);
        if (reported is not null) return reported.Value;

        if (d.Family == BrandFamily.Tuya || Contains(d.MacVendor, "Espressif")) return DeviceKind.IotDevice;
        if (d.Family == BrandFamily.Texecom) return DeviceKind.AlarmPanel;
        if (isGateway) return DeviceKind.Router;
        if (d.OpenPorts.Contains(9100)) return DeviceKind.Printer;
        if (d.OpenPorts.Contains(3389) || d.OpenPorts.Contains(445) && d.OpenPorts.Contains(135)) return DeviceKind.Computer;
        if (d.OpenPorts.Contains(554) || d.OpenPorts.Contains(34567)) return DeviceKind.IpCamera;
        return DeviceKind.Unknown;
    }

    private static string? ShortVendor(string? vendor)
    {
        if (!Has(vendor)) return null;
        var cut = vendor!.IndexOfAny([',', '(']);
        return (cut > 0 ? vendor[..cut] : vendor).Trim();
    }

    private static bool Has(string? s) => !string.IsNullOrWhiteSpace(s);

    private static bool Contains(string? text, string value) =>
        text?.Contains(value, StringComparison.OrdinalIgnoreCase) == true;
}
