using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Netrix.Core.Models;
using Netrix.Discovery.Model;

namespace Netrix.Discovery.Probes;

/// <summary>
/// UPnP / SSDP search. Routers, many NVRs, smart TVs, printers and media boxes answer with a
/// description URL; the description gives the maker, model, serial and a friendly name.
/// </summary>
public sealed partial class SsdpProbe : IScanProbe
{
    private static readonly IPEndPoint Group = new(IPAddress.Parse("239.255.255.250"), 1900);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    public string Name => "UPnP search";

    public async Task RunAsync(ScanContext context, CancellationToken ct)
    {
        var local = context.Options.Adapter.PrimaryAddress;
        if (local is null) return;
        context.Status("UPnP search…");

        var locations = new Dictionary<string, (IPAddress Ip, string? Server)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await MulticastListener.ListenAsync(local, 0, true, null, [Group], BuildRequest(), TimeSpan.FromSeconds(4),
                (from, data) =>
                {
                    var reply = ParseReply(Encoding.UTF8.GetString(data));
                    if (reply is null) return;
                    lock (locations) locations.TryAdd(reply.Value.Location, (from.Address, reply.Value.Server));
                }, ct).ConfigureAwait(false);
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            context.Warn($"UPnP search unavailable: {ex.Message}");
            return;
        }

        // One description per device is enough.
        foreach (var group in locations.GroupBy(l => l.Value.Ip))
        {
            Observation? best = null;
            foreach (var (location, (ip, server)) in group.Take(3))
            {
                var obs = await DescribeAsync(location, ip, server, ct).ConfigureAwait(false);
                if (obs is not null && (best is null || obs.Model is not null)) best = obs;
                if (best?.Model is not null) break;
            }
            context.Report(best ?? new Observation(group.Key, DiscoverySource.Ssdp));
        }
    }

    internal static byte[] BuildRequest() => Encoding.ASCII.GetBytes(
        "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: ssdp:all\r\n\r\n");

    internal static (string Location, string? Server)? ParseReply(string text)
    {
        if (!text.StartsWith("HTTP/1.1 200", StringComparison.OrdinalIgnoreCase) && !text.StartsWith("NOTIFY", StringComparison.OrdinalIgnoreCase))
            return null;
        var location = Header(text, "LOCATION");
        return location is null || !Uri.TryCreate(location, UriKind.Absolute, out _) ? null : (location, Header(text, "SERVER"));
    }

    private static string? Header(string text, string name)
    {
        var m = Regex.Match(text, $@"^{name}\s*:\s*(.+?)\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static async Task<Observation?> DescribeAsync(string location, IPAddress ip, string? server, CancellationToken ct)
    {
        try
        {
            var xml = await Http.GetStringAsync(location, ct).ConfigureAwait(false);
            return ParseDescription(xml, ip, server);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
        {
            return new Observation(ip, DiscoverySource.Ssdp) { HttpServer = server };
        }
    }

    internal static Observation? ParseDescription(string xml, IPAddress ip, string? server)
    {
        var doc = XDocument.Parse(xml);
        var device = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "device");
        if (device is null) return null;
        string? V(string name) => device.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() is { Length: > 0 } s ? s : null;

        var type = V("deviceType") ?? "";
        DeviceKind? kind = type.Contains("InternetGatewayDevice", StringComparison.OrdinalIgnoreCase) ? DeviceKind.Router
            : type.Contains("Printer", StringComparison.OrdinalIgnoreCase) ? DeviceKind.Printer
            : null;
        var model = V("modelNumber") is { } number && V("modelName") is { } name && !name.Contains(number, StringComparison.OrdinalIgnoreCase)
            ? $"{name} {number}" : V("modelName") ?? V("modelNumber");

        return new Observation(ip, DiscoverySource.Ssdp)
        {
            Brand = V("manufacturer"),
            Model = model,
            SerialNumber = V("serialNumber"),
            Hostname = V("friendlyName"),
            Kind = kind,
            HttpServer = server,
        };
    }
}
