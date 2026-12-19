using System.Net;
using System.Text;
using System.Xml.Linq;
using Netrix.Core.Models;
using Netrix.Core.Networking;
using Netrix.Discovery.Model;

namespace Netrix.Discovery.Probes;

/// <summary>
/// Hikvision SADP discovery (also Prama and other Hikvision OEMs). Devices answer on
/// multicast whatever their IP series, with model, serial, firmware and network settings.
/// </summary>
public sealed class SadpProbe : IScanProbe
{
    private static readonly IPAddress GroupAddress = IPAddress.Parse("239.255.255.250");
    private const int Port = 37020;

    public string Name => "Hikvision / Prama SADP";

    public async Task RunAsync(ScanContext context, CancellationToken ct)
    {
        var local = context.Options.Adapter.PrimaryAddress;
        if (local is null) return;

        context.Status("Hikvision / Prama discovery (SADP)…");
        var request = Encoding.UTF8.GetBytes(BuildProbe(Guid.NewGuid()));
        try
        {
            await MulticastListener.ListenAsync(local, Port, false, GroupAddress, [new IPEndPoint(GroupAddress, Port)], request,
                context.Options.ListenDuration,
                (_, data) =>
                {
                    var obs = Parse(Encoding.UTF8.GetString(data));
                    if (obs is not null) context.Report(obs);
                }, ct).ConfigureAwait(false);
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            context.Warn($"SADP discovery unavailable (port {Port} busy? is the Hikvision SADP tool open?): {ex.Message}");
        }
    }

    internal static string BuildProbe(Guid id) =>
        $"<?xml version=\"1.0\" encoding=\"utf-8\"?><Probe><Uuid>{id.ToString().ToUpperInvariant()}</Uuid><Types>inquiry</Types></Probe>";

    /// <summary>Parses a SADP ProbeMatch. Our own probe (echoed back by multicast loopback) returns null.</summary>
    internal static Observation? Parse(string xml)
    {
        XElement root;
        try { root = XElement.Parse(xml); }
        catch (System.Xml.XmlException) { return null; }

        if (root.Name.LocalName != "ProbeMatch") return null;

        string? V(string name) => root.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() is { Length: > 0 } s ? s : null;

        if (!IPAddress.TryParse(V("IPv4Address"), out var ip)) return null;

        var model = V("DeviceDescription") ?? V("DeviceType");
        var analog = int.TryParse(V("AnalogChannelNum"), out var a) ? a : 0;
        var digital = int.TryParse(V("DigitalChannelNum"), out var d) ? d : 0;

        var kind = (analog, digital) switch
        {
            ( > 0, _) => DeviceKind.Dvr,
            (_, > 1) => DeviceKind.Nvr,
            _ => DeviceKind.IpCamera,
        };

        var version = string.Join(' ', new[] { V("SoftwareVersion"), V("DSPVersion") }.Where(x => x is not null));
        var notes = new List<string>();
        if (string.Equals(V("Activated"), "false", StringComparison.OrdinalIgnoreCase))
            notes.Add("Not activated (set a password with SADP / Netrix)");
        if (string.Equals(V("DHCP"), "true", StringComparison.OrdinalIgnoreCase))
            notes.Add("DHCP on");

        IPAddress.TryParse(V("IPv4SubnetMask"), out var mask);
        IPAddress.TryParse(V("IPv4Gateway"), out var gateway);

        return new Observation(ip, DiscoverySource.Sadp)
        {
            Mac = MacAddressFormat.Normalize(V("MAC")),
            Brand = "Hikvision",
            Model = model,
            SerialNumber = V("DeviceSN"),
            Firmware = version.Length > 0 ? version : null,
            Kind = kind,
            ReportedMask = mask,
            ReportedGateway = gateway,
            Note = notes.Count > 0 ? string.Join("; ", notes) : null,
        };
    }
}
