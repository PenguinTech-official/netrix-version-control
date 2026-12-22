using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Netrix.Core.Networking;

namespace Netrix.Discovery.Servers;

/// <summary>Settings for the built-in DHCP server.</summary>
public sealed record DhcpServerOptions(IPAddress ServerIp, IPAddress PoolStart, IPAddress PoolEnd, IPAddress Mask,
    IPAddress? Gateway, IPAddress? Dns, int LeaseMinutes = 60)
{
    /// <summary>A plain-English problem, or null when the settings can be used.</summary>
    public string? Validate()
    {
        var subnet = new Ipv4Subnet(ServerIp, Ipv4Subnet.PrefixFromMask(Mask));
        if (!subnet.Contains(PoolStart) || !subnet.Contains(PoolEnd)) return $"The pool must be inside {subnet}, the laptop's own subnet.";
        if (Ipv4Subnet.ToUInt32(PoolStart) > Ipv4Subnet.ToUInt32(PoolEnd)) return "The pool start must come before the pool end.";
        if (Ipv4Subnet.ToUInt32(PoolEnd) - Ipv4Subnet.ToUInt32(PoolStart) > 1000) return "Keep the pool under 1000 addresses.";
        if (Gateway is not null && !subnet.Contains(Gateway)) return "The gateway must be inside the laptop's subnet.";
        return null;
    }
}

/// <summary>A lease the server handed out.</summary>
public sealed record DhcpLease(string Mac, IPAddress Ip, string? Hostname, DateTime Expires);

/// <summary>
/// A small DHCP server for the bench: gives IPs to factory-reset cameras, NVRs and switches that
/// expect DHCP, on an isolated cable or switch. Only answers on the chosen adapter address.
/// </summary>
public sealed class DhcpServer : IAsyncDisposable
{
    private readonly DhcpServerOptions _o;
    private readonly Dictionary<string, DhcpLease> _leases = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _cts = new();
    private Socket? _socket;
    private Task? _loop;

    public DhcpServer(DhcpServerOptions options) => _o = options;

    /// <summary>True when another device already answers on an address (IP, the asking client's MAC). Replaced in tests.</summary>
    internal Func<IPAddress, string, bool> IsTaken { get; init; } = (ip, mac) =>
    {
        // A device on this cable answers ARP within milliseconds; don't keep the client waiting for silence.
        var ask = Task.Run(() => Native.IpHelper.ResolveMac(ip, null));
        return ask.Wait(500) && ask.Result is { } owner && !owner.Equals(mac, StringComparison.OrdinalIgnoreCase);
    };

    public event Action<string>? Log;
    public event Action<DhcpLease>? Leased;

    public IReadOnlyCollection<DhcpLease> Leases { get { lock (_leases) return [.. _leases.Values]; } }

    public void Start()
    {
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
        _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _socket.Bind(new IPEndPoint(_o.ServerIp, 67));
        _loop = Task.Run(() => LoopAsync(_cts.Token));
        Log?.Invoke($"DHCP server started on {_o.ServerIp}, handing out {_o.PoolStart} – {_o.PoolEnd}.");
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var buffer = new byte[1500];
        var errors = 0;
        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult r;
            try { r = await _socket!.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (SocketException ex)
            {
                // A device's "port unreachable" lands here too; only a run of errors means the adapter is gone.
                if (++errors < 20) { await Task.Delay(100, CancellationToken.None).ConfigureAwait(false); continue; }
                Log?.Invoke($"DHCP server stopped: the network adapter isn't available any more ({ex.SocketErrorCode}).");
                break;
            }
            catch (ObjectDisposedException) { break; }
            errors = 0;

            try
            {
                var reply = Handle(buffer.AsSpan(0, r.ReceivedBytes).ToArray());
                if (reply is not null)
                    await _socket!.SendToAsync(reply, SocketFlags.None, new IPEndPoint(IPAddress.Broadcast, 68), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or ArgumentException or IndexOutOfRangeException)
            {
                Log?.Invoke($"Ignored a bad request: {ex.Message}");
            }
        }
    }

    /// <summary>Builds the reply to one client packet, or null when there is nothing to say.</summary>
    internal byte[]? Handle(byte[] p)
    {
        if (p.Length < 240 || p[0] != 1 || BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(236)) != 0x63825363) return null;
        var options = ParseOptions(p);
        if (!options.TryGetValue(53, out var type) || type.Length != 1) return null;
        var mac = string.Join(":", p.AsSpan(28, 6).ToArray().Select(b => b.ToString("X2")));
        var hostname = options.TryGetValue(12, out var h) ? Encoding.ASCII.GetString(h).TrimEnd('\0') : null;

        switch (type[0])
        {
            case 1: // DISCOVER
            {
                var ip = Allocate(mac, options.TryGetValue(50, out var want) && want.Length == 4 ? new IPAddress(want) : null);
                // At most 4 checks (2 s), or the client gives up; it asks again and carries on from here.
                for (var i = 0; i < 4 && ip is not null && IsTaken(ip, mac); i++)
                {
                    Log?.Invoke($"Skipped {ip}: another device already uses it.");
                    lock (_leases)
                    {
                        _leases.Remove(mac);
                        _leases[$"in-use-{ip}"] = new DhcpLease("in use", ip, null, DateTime.Now.AddMinutes(10));
                    }
                    ip = i == 3 ? null : Allocate(mac, null);
                    if (i == 3) return null;
                }
                if (ip is null) { Log?.Invoke($"Pool full: no address for {mac}."); return null; }
                Log?.Invoke($"Offer {ip} to {mac}{(hostname is null ? "" : $" ({hostname})")}.");
                return Build(p, 2, ip);
            }
            case 3: // REQUEST
            {
                if (options.TryGetValue(54, out var sid) && sid.Length == 4 && !new IPAddress(sid).Equals(_o.ServerIp)) return null; // chose another server
                var requested = options.TryGetValue(50, out var req) && req.Length == 4 ? new IPAddress(req) : new IPAddress(p.AsSpan(12, 4));
                var ip = Allocate(mac, requested);
                if (ip is null || !ip.Equals(requested))
                {
                    Log?.Invoke($"Refused {requested} for {mac}.");
                    return Build(p, 6, IPAddress.Any);
                }
                var lease = new DhcpLease(mac, ip, hostname, DateTime.Now.AddMinutes(_o.LeaseMinutes));
                lock (_leases) _leases[mac] = lease;
                Log?.Invoke($"Leased {ip} to {mac}{(hostname is null ? "" : $" ({hostname})")}.");
                Leased?.Invoke(lease);
                return Build(p, 5, ip);
            }
            case 7: // RELEASE
                lock (_leases) _leases.Remove(mac);
                Log?.Invoke($"{mac} released its address.");
                return null;
            case 4: // DECLINE: someone already uses it
                var declined = options.TryGetValue(50, out var d) && d.Length == 4 ? new IPAddress(d) : null;
                Log?.Invoke($"{mac} found {declined} already in use (IP conflict on this network).");
                if (declined is not null) lock (_leases) _leases[$"in-use-{declined}"] = new DhcpLease("in use", declined, null, DateTime.Now.AddMinutes(10));
                lock (_leases) _leases.Remove(mac);
                return null;
            default:
                return null;
        }
    }

    private IPAddress? Allocate(string mac, IPAddress? wanted)
    {
        lock (_leases)
        {
            foreach (var key in _leases.Where(l => l.Value.Expires < DateTime.Now).Select(l => l.Key).ToList()) _leases.Remove(key);
            if (_leases.TryGetValue(mac, out var existing)) return existing.Ip;

            bool Free(IPAddress ip) => !ip.Equals(_o.ServerIp) && !ip.Equals(_o.Gateway) && _leases.Values.All(l => !l.Ip.Equals(ip));
            uint start = Ipv4Subnet.ToUInt32(_o.PoolStart), end = Ipv4Subnet.ToUInt32(_o.PoolEnd);
            if (wanted is not null && Ipv4Subnet.ToUInt32(wanted) is var w && w >= start && w <= end && Free(wanted)) return wanted;
            for (var v = start; v <= end; v++)
            {
                var ip = Ipv4Subnet.FromUInt32(v);
                if (Free(ip)) return ip;
            }
            return null;
        }
    }

    internal static Dictionary<byte, byte[]> ParseOptions(byte[] p)
    {
        var result = new Dictionary<byte, byte[]>();
        for (var i = 240; i < p.Length;)
        {
            var code = p[i++];
            if (code == 255) break;
            if (code == 0) continue;
            if (i >= p.Length) break;
            var len = p[i++];
            if (i + len > p.Length) break;
            result[code] = p.AsSpan(i, len).ToArray();
            i += len;
        }
        return result;
    }

    private byte[] Build(byte[] request, byte type, IPAddress yiaddr)
    {
        var r = new byte[240];
        r[0] = 2; r[1] = 1; r[2] = 6;
        request.AsSpan(4, 4).CopyTo(r.AsSpan(4));   // xid
        request.AsSpan(10, 2).CopyTo(r.AsSpan(10)); // flags
        yiaddr.GetAddressBytes().CopyTo(r, 16);
        _o.ServerIp.GetAddressBytes().CopyTo(r, 20);
        request.AsSpan(24, 4).CopyTo(r.AsSpan(24)); // giaddr
        request.AsSpan(28, 16).CopyTo(r.AsSpan(28)); // chaddr
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(236), 0x63825363);

        var o = new List<byte> { 53, 1, type, 54, 4 };
        o.AddRange(_o.ServerIp.GetAddressBytes());
        if (type != 6)
        {
            var lease = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(lease, (uint)(_o.LeaseMinutes * 60));
            o.AddRange([51, 4, .. lease]);
            o.AddRange([1, 4, .. _o.Mask.GetAddressBytes()]);
            if (_o.Gateway is not null) o.AddRange([3, 4, .. _o.Gateway.GetAddressBytes()]);
            if (_o.Dns is not null) o.AddRange([6, 4, .. _o.Dns.GetAddressBytes()]);
        }
        o.Add(255);
        while ((240 + o.Count) < 300) o.Add(0);
        return [.. r, .. o];
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _socket?.Dispose();
        if (_loop is not null) await _loop.ConfigureAwait(false);
        _cts.Dispose();
        Log?.Invoke("DHCP server stopped.");
    }
}
