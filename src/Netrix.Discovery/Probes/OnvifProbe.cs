using System.Net;
using System.Text;
using System.Xml.Linq;
using Netrix.Core.Models;
using Netrix.Core.Networking;
using Netrix.Discovery.Model;

namespace Netrix.Discovery.Probes;

/// <summary>ONVIF WS-Discovery: finds ONVIF cameras/NVRs of any brand (Tapo, Hikvision, Dahua, CP Plus…).</summary>
public sealed class OnvifProbe : IScanProbe
{
    private static readonly IPEndPoint Group = new(IPAddress.Parse("239.255.255.250"), 3702);

    public string Name => "ONVIF discovery";

    public async Task RunAsync(ScanContext context, CancellationToken ct)
    {
        var local = context.Options.Adapter.PrimaryAddress;
        if (local is null) return;

        context.Status("ONVIF discovery…");
        var request = Encoding.UTF8.GetBytes(BuildProbe(Guid.NewGuid()));
        await MulticastListener.ListenAsync(local, 0, false, null, [Group], request, context.Options.ListenDuration,
            (from, data) =>
            {
                foreach (var obs in Parse(Encoding.UTF8.GetString(data), from.Address))
                    context.Report(obs);
            }, ct).ConfigureAwait(false);
    }

    internal static string BuildProbe(Guid messageId) =>
        $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <e:Envelope xmlns:e="http://www.w3.org/2003/05/soap-envelope" xmlns:w="http://schemas.xmlsoap.org/ws/2004/08/addressing" xmlns:d="http://schemas.xmlsoap.org/ws/2005/04/discovery" xmlns:dn="http://www.onvif.org/ver10/network/wsdl">
          <e:Header>
            <w:MessageID>uuid:{messageId}</w:MessageID>
            <w:To e:mustUnderstand="true">urn:schemas-xmlsoap-org:ws:2005:04:discovery</w:To>
            <w:Action e:mustUnderstand="true">http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe</w:Action>
          </e:Header>
          <e:Body>
            <d:Probe><d:Types>dn:NetworkVideoTransmitter</d:Types></d:Probe>
          </e:Body>
        </e:Envelope>
        """;

    /// <summary>Parses a WS-Discovery ProbeMatches reply.</summary>
    internal static IEnumerable<Observation> Parse(string xml, IPAddress sender)
    {
        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch (System.Xml.XmlException) { yield break; }

        foreach (var match in doc.Descendants().Where(e => e.Name.LocalName == "ProbeMatch"))
        {
            var xaddrs = Value(match, "XAddrs");
            var scopes = (Value(match, "Scopes") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);

            var ip = sender;
            var firstUrl = xaddrs?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (firstUrl is not null && Uri.TryCreate(firstUrl, UriKind.Absolute, out var uri)
                && IPAddress.TryParse(uri.Host, out var hostIp))
                ip = hostIp;

            string? Scope(string key) => scopes
                .Select(s => Uri.UnescapeDataString(s))
                .FirstOrDefault(s => s.StartsWith($"onvif://www.onvif.org/{key}/", StringComparison.OrdinalIgnoreCase))
                ?.Split('/', 5)[^1];

            var hardware = Scope("hardware");
            var name = Scope("name");
            var type = Scope("type") ?? "";
            var mac = MacAddressFormat.Normalize(Scope("MAC") ?? Scope("mac"));

            yield return new Observation(ip, DiscoverySource.Onvif)
            {
                Mac = mac,
                Model = hardware,
                Brand = name,
                Kind = type.Contains("NVR", StringComparison.OrdinalIgnoreCase) || type.Contains("recorder", StringComparison.OrdinalIgnoreCase)
                    ? DeviceKind.Nvr
                    : DeviceKind.IpCamera,
                Note = "ONVIF supported",
            };
        }
    }

    private static string? Value(XElement parent, string localName) =>
        parent.Descendants().FirstOrDefault(e => e.Name.LocalName == localName)?.Value.Trim();
}
