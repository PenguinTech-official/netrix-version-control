using System.Windows.Media;
using Netrix.Core.Models;

namespace Netrix.App.ViewModels;

/// <summary>Tile in the scanner's device drawer: a key the scanner or main view model acts on, a title, a hint and an icon.</summary>
public sealed record DeviceAction(string Key, string Title, string Hint, Geometry Icon, bool Primary = false)
{
    private static Geometry G(string path)
    {
        var g = Geometry.Parse(path);
        g.Freeze();
        return g;
    }

    private static readonly Geometry Ping = G("M3,12 H7 L10,5 L14,19 L17,12 H21");
    private static readonly Geometry Ports = G("M4,4 H10 V10 H4 Z M14,4 H20 V10 H14 Z M4,14 H10 V20 H4 Z M14,14 H20 V20 H14 Z");
    private static readonly Geometry Web = G("M3,5 H21 V19 H3 Z M3,9 H21 M6,7 H6.1 M9,7 H9.1");
    private static readonly Geometry Watch = G("M2,12 C5,6 9,4 12,4 C15,4 19,6 22,12 C19,18 15,20 12,20 C9,20 5,18 2,12 Z M9,12 A3,3 0 1 0 15,12 A3,3 0 1 0 9,12");
    private static readonly Geometry Trace = G("M5,5 A2,2 0 1 0 5,9 A2,2 0 1 0 5,5 M19,15 A2,2 0 1 0 19,19 A2,2 0 1 0 19,15 M7,7 H15 A3,3 0 0 1 15,13 H9 A3,3 0 0 0 9,19 H17");
    private static readonly Geometry Dns = G("M4,4 H20 V10 H4 Z M4,14 H20 V20 H4 Z M7,7 H7.1 M7,17 H7.1");
    private static readonly Geometry Rdp = G("M3,4 H21 V16 H3 Z M8,20 H16 M12,16 V20");
    private static readonly Geometry Ssh = G("M3,4 H21 V20 H3 Z M7,9 L10,12 L7,15 M12,15 H17");
    private static readonly Geometry Wol = G("M12,3 V11 M6.3,6.3 A8,8 0 1 0 17.7,6.3");
    private static readonly Geometry Camera = G("M3,7 H15 V17 H3 Z M15,10 L21,7 V17 L15,14");
    private static readonly Geometry Finger = G("M12,11 V14 M8,9 A4,4 0 0 1 16,9 V13 M5,10 A7,7 0 0 1 19,10 V13 M9,13 V15 A3,3 0 0 0 15,15");
    private static readonly Geometry Stream = G("M3,5 H21 V19 H3 Z M10,9 L15,12 L10,15 Z");
    private static readonly Geometry Snmp = G("M3,12 H6 M18,12 H21 M6,8 H18 V16 H6 Z M9,11 H9.1 M12,11 H12.1 M15,11 H15.1");
    private static readonly Geometry Packet = G("M4,12 L20,4 L14,20 L11,13 Z M11,13 L20,4");
    private static readonly Geometry Bell = G("M6,16 V11 A6,6 0 0 1 18,11 V16 L20,18 H4 Z M10,21 H14");

    /// <summary>Actions that make sense for this device: the matching Netrix page first, then the general tools.</summary>
    public static IEnumerable<DeviceAction> For(DeviceRow row)
    {
        var d = row.Device;
        var ports = d.OpenPorts;
        switch (d.Kind)
        {
            case DeviceKind.IpCamera or DeviceKind.Nvr or DeviceKind.Dvr:
                yield return new("cameras", "Open in Cameras", "Live view, settings, users", Camera, true);
                break;
            case DeviceKind.Biometric:
                yield return new("biometrics", "Open in Biometrics", "Users, logs, backup", Finger, true);
                break;
            case DeviceKind.AlarmPanel:
                yield return new("alarm", "Open in Alarm", "Zones, arming, event log", Bell, true);
                break;
        }
        if (d.Kind is DeviceKind.IpCamera or DeviceKind.Nvr or DeviceKind.Dvr || ports.Contains(554))
            yield return new("stream", "Find stream", "RTSP address, play, snapshot", Stream);
        yield return new("ping", "Ping", "Live latency", Ping);
        yield return new("ports", "Port check", "Ports and what they say", Ports);
        if (row.WebUrl is not null) yield return new("web", "Open web page", row.WebUrl.TrimEnd('/'), Web);
        yield return new("watch", "Watch", "Add to Network monitor", Watch);
        yield return new("trace", "Traceroute", "Path to host", Trace);
        yield return new("dns", "DNS lookup", "Reverse name", Dns);
        if (d.Kind is DeviceKind.Switch or DeviceKind.Router or DeviceKind.AccessPoint or DeviceKind.Firewall or DeviceKind.Printer or DeviceKind.Nvr or DeviceKind.Dvr)
            yield return new("snmp", "SNMP", "System info, ports, supplies", Snmp);
        yield return new("packet", "Send packet", "TCP / UDP test", Packet);
        if (ports.Contains(3389) || d.Kind == DeviceKind.Computer)
            yield return new("rdp", "Remote Desktop", $"mstsc {row.Ip}", Rdp);
        if (ports.Contains(22)) yield return new("ssh", "SSH", "Opens a terminal", Ssh);
        if (ports.Contains(23)) yield return new("telnet", "Telnet", "Opens a terminal", Ssh);
        if (d.Mac is not null && !row.IsThisComputer) yield return new("wol", "Wake-on-LAN", d.Mac, Wol);
    }
}
