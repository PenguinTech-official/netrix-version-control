using System.Net;
using System.Net.Sockets;

namespace Netrix.Discovery.Probes;

/// <summary>
/// Sends one UDP request (multicast and/or broadcast) out of a specific adapter and
/// collects every reply for a while. Vendor "search tool" protocols reply even from
/// devices on a different IP series, which is what makes them so useful.
/// </summary>
internal static class MulticastListener
{
    public static async Task ListenAsync(
        IPAddress localAddress,
        int localPort,
        bool bindToLocalAddress,
        IPAddress? joinGroup,
        IReadOnlyList<IPEndPoint> destinations,
        byte[] request,
        TimeSpan duration,
        Action<IPEndPoint, byte[]> onReply,
        CancellationToken ct)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        socket.EnableBroadcast = true;

        // Usually bind to the wildcard address so multicast replies are delivered; binding to the
        // adapter address instead makes limited broadcasts (DHCP) leave through that adapter.
        // Outgoing multicast is always steered through the chosen adapter.
        socket.Bind(new IPEndPoint(bindToLocalAddress ? localAddress : IPAddress.Any, localPort));
        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, localAddress.GetAddressBytes());
        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);
        if (joinGroup is not null)
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(joinGroup, localAddress));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(duration);

        var receive = ReceiveLoopAsync(socket, onReply, timeout.Token);

        // Send a few times: UDP gets lost and some devices answer only every other probe.
        for (var attempt = 0; attempt < 3 && !timeout.IsCancellationRequested; attempt++)
        {
            foreach (var destination in destinations)
            {
                try
                {
                    await socket.SendToAsync(request, SocketFlags.None, destination, timeout.Token).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    // e.g. broadcast not permitted on this adapter: keep listening anyway
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            try { await Task.Delay(TimeSpan.FromMilliseconds(700), timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }

        await receive.ConfigureAwait(false);
    }

    private static async Task ReceiveLoopAsync(Socket socket, Action<IPEndPoint, byte[]> onReply, CancellationToken ct)
    {
        var buffer = new byte[65535];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, ct).ConfigureAwait(false);
                onReply((IPEndPoint)result.RemoteEndPoint, buffer.AsSpan(0, result.ReceivedBytes).ToArray());
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException)
            {
                // ICMP port-unreachable etc. on Windows surface as ConnectionReset; keep going.
            }
        }
    }
}
