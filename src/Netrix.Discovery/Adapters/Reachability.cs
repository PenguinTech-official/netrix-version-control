using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Netrix.Discovery.Native;

namespace Netrix.Discovery.Adapters;

/// <summary>Decides whether an address that isn't on this PC's own networks is reached through a router or VPN.</summary>
public static class Reachability
{
    private static readonly int[] Ports = [80, 443, 554, 8000, 37777];

    /// <summary>10.x, 172.16-31.x, 192.168.x and 169.254.x: addresses a device can have on a local cable.</summary>
    public static bool IsPrivate(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254));
    }

    /// <summary>True for a public address, one that Windows has its own route to (VPN), or one that already answers.</summary>
    public static async Task<bool> IsRoutedAsync(IPAddress ip)
    {
        if (!IsPrivate(ip)) return true;
        if (IpHelper.HasSpecificRoute(ip)) return true;
        try
        {
            using var ping = new Ping();
            if ((await ping.SendPingAsync(ip, 1000).ConfigureAwait(false)).Status == IPStatus.Success) return true;
        }
        catch (PingException) { }
        return (await Task.WhenAll(Ports.Select(p => OpensAsync(ip, p))).ConfigureAwait(false)).Any(open => open);
    }

    /// <summary>True when something on the local cable answers ARP for <paramref name="ip"/> (needs an address on its network).</summary>
    public static bool AnswersArp(IPAddress ip)
    {
        for (var i = 0; i < 2; i++)
            if (IpHelper.ResolveMac(ip, null) is not null) return true;
        return false;
    }

    private static async Task<bool> OpensAsync(IPAddress ip, int port)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var timeout = new CancellationTokenSource(1500);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(ip, port), timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException) { return false; }
    }
}
