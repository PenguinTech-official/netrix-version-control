using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using static Netrix.Devices.Tuya.TuyaProtocol;

namespace Netrix.Devices.Tuya;

/// <summary>A Tuya Wi-Fi device (or Zigbee gateway) announcing itself on the LAN.</summary>
public sealed record TuyaBeacon(string Ip, string Id, string? ProductKey, string Version, bool Encrypted);

/// <summary>
/// Listens for Tuya broadcasts: UDP 6666 (3.1, plain), 6667 (3.3/3.4, AES-ECB) and 7000 (3.5, AES-GCM).
/// Newer 3.5 devices only answer when asked, so Netrix also broadcasts a discovery request on 7000.
/// </summary>
public static class TuyaDiscovery
{
    public static async Task<IReadOnlyList<TuyaBeacon>> ListenAsync(TimeSpan duration, Action<TuyaBeacon>? found = null, CancellationToken ct = default)
    {
        var results = new Dictionary<string, TuyaBeacon>();
        var sockets = new List<UdpClient>();
        var problems = new List<int>();
        foreach (var port in new[] { 6666, 6667, 7000 })
        {
            try
            {
                var u = new UdpClient { EnableBroadcast = true, ExclusiveAddressUse = false };
                u.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                u.Client.Bind(new IPEndPoint(IPAddress.Any, port));
                sockets.Add(u);
            }
            catch (SocketException)
            {
                problems.Add(port);
            }
        }
        if (sockets.Count == 0) throw new TuyaException("Couldn't listen on UDP 6666/6667/7000. Another program (Smart Life for PC, Home Assistant) may be using them.");

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(duration);
        var listeners = sockets.Select(s => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                UdpReceiveResult r;
                try { r = await s.ReceiveAsync(stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { continue; }
                if (Parse(r.Buffer, r.RemoteEndPoint.Address) is not { } b) continue;
                lock (results)
                {
                    if (results.ContainsKey(b.Id)) continue;
                    results[b.Id] = b;
                }
                found?.Invoke(b);
            }
        })).ToList();

        var ask = sockets.FirstOrDefault(s => ((IPEndPoint)s.Client.LocalEndPoint!).Port == 7000);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (ask is not null) await SendRequestsAsync(ask).ConfigureAwait(false);
                try { await Task.Delay(TimeSpan.FromSeconds(5), stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
            await Task.WhenAll(listeners).ConfigureAwait(false);
        }
        finally
        {
            foreach (var s in sockets) s.Dispose();
        }
        ct.ThrowIfCancellationRequested();
        return results.Values.OrderBy(b => b.Ip, StringComparer.Ordinal).ToList();
    }

    private static async Task SendRequestsAsync(UdpClient socket)
    {
        foreach (var (ip, broadcast) in LocalSubnets())
        {
            var json = Encoding.UTF8.GetBytes(new JsonObject { ["from"] = "app", ["ip"] = ip.ToString() }.ToJsonString());
            try { await socket.SendAsync(Pack66(0, Cmd.ReqDevInfo, json, UdpKey), new IPEndPoint(broadcast, 7000)).ConfigureAwait(false); }
            catch (SocketException) { /* interface without broadcast */ }
        }
    }

    private static IEnumerable<(IPAddress Ip, IPAddress Broadcast)> LocalSubnets()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var u in nic.GetIPProperties().UnicastAddresses)
            {
                if (u.Address.AddressFamily != AddressFamily.InterNetwork || u.PrefixLength is < 8 or > 30) continue;
                var ip = BinaryPrimitives.ReadUInt32BigEndian(u.Address.GetAddressBytes());
                var mask = uint.MaxValue << (32 - u.PrefixLength);
                var bc = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(bc, ip | ~mask);
                yield return (u.Address, new IPAddress(bc));
            }
        }
    }

    /// <summary>Decodes one broadcast; null for anything that isn't a device announcement (including Netrix's own request).</summary>
    internal static TuyaBeacon? Parse(byte[] data, IPAddress from)
    {
        try
        {
            byte[] json;
            if (data.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(data) == Prefix66)
            {
                json = Unpack66(data, UdpKey).Payload;
            }
            else
            {
                var payload = Unpack55(data, null).Payload;
                json = payload.Length > 0 && payload[0] == (byte)'{' ? payload : EcbDecrypt(UdpKey, payload);
            }
            var node = JsonNode.Parse(Encoding.UTF8.GetString(json).TrimEnd('\0'));
            var id = node?["gwId"]?.GetValue<string>() ?? node?["devId"]?.GetValue<string>();
            if (id is null || node?["from"] is not null) return null;
            var ip = node?["ip"]?.GetValue<string>() ?? from.ToString();
            var version = node?["version"]?.ToString() ?? "3.1";
            var encrypted = node?["encrypt"]?.GetValueKind() == System.Text.Json.JsonValueKind.True;
            return new TuyaBeacon(ip, id, node?["productKey"]?.GetValue<string>(), version, encrypted);
        }
        catch (Exception ex) when (ex is TuyaException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
