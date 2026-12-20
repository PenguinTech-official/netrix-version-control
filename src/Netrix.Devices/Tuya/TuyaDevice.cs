using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Netrix.Devices.Tuya.TuyaProtocol;

namespace Netrix.Devices.Tuya;

/// <summary>How to reach one Tuya device. For a Zigbee device, Ip/Id/LocalKey are the gateway's and Cid is the child's node id.</summary>
public sealed record TuyaEndpoint(string Ip, string Id, string LocalKey, string Version, string? Cid = null, string? ChildId = null, int Port = 6668)
{
    public bool IsNewProtocol => Version is "3.4" or "3.5";
}

/// <summary>
/// One short session with a Tuya device over its LAN port (6668). Tuya devices accept very few
/// connections at once, so Netrix connects, does the job and closes.
/// </summary>
public sealed class TuyaDevice : IAsyncDisposable
{
    private readonly TuyaEndpoint _ep;
    private readonly byte[] _localKey;
    private readonly TcpClient _tcp = new() { NoDelay = true };
    private NetworkStream? _stream;
    private byte[] _key;
    private uint _seq;

    internal TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(5);

    private TuyaDevice(TuyaEndpoint ep)
    {
        _ep = ep;
        if (ep.LocalKey.Length != 16) throw new TuyaException("The local key must be 16 characters (get it from the Tuya cloud).");
        _localKey = Encoding.UTF8.GetBytes(ep.LocalKey);
        _key = _localKey;
    }

    public static async Task<TuyaDevice> ConnectAsync(TuyaEndpoint ep, CancellationToken ct = default)
    {
        var d = new TuyaDevice(ep);
        try
        {
            using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
            t.CancelAfter(d.Timeout);
            try
            {
                await d._tcp.ConnectAsync(ep.Ip, ep.Port, t.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw new TuyaException(ex is SocketException { SocketErrorCode: SocketError.ConnectionRefused }
                    ? $"{ep.Ip} refused port {ep.Port}. The device may already have the maximum number of connections (close the app on other phones), or it isn't a Tuya Wi-Fi device."
                    : $"No answer from {ep.Ip}:{ep.Port}. Check the device is powered and on this network.", ex);
            }
            d._stream = d._tcp.GetStream();
            if (ep.IsNewProtocol) await d.NegotiateAsync(ct).ConfigureAwait(false);
            return d;
        }
        catch
        {
            await d.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // ---- Public operations ---------------------------------------------------------------

    /// <summary>Reads all data points (DPs) of the device, or of the Zigbee child when Cid is set.</summary>
    public async Task<Dictionary<string, JsonNode?>> GetStatusAsync(CancellationToken ct = default)
    {
        uint cmd;
        JsonObject body;
        if (_ep.IsNewProtocol)
        {
            cmd = Cmd.DpQueryNew;
            body = _ep.Cid is null ? [] : new JsonObject { ["cid"] = _ep.Cid };
        }
        else
        {
            cmd = Cmd.DpQuery;
            body = new JsonObject
            {
                ["gwId"] = _ep.Id, ["devId"] = _ep.ChildId ?? _ep.Id, ["uid"] = _ep.ChildId ?? _ep.Id,
                ["t"] = _ep.Cid is null ? Now().ToString() : Now(),
            };
            if (_ep.Cid is not null) body["cid"] = _ep.Cid;
        }
        await SendAsync(cmd, body, ct).ConfigureAwait(false);
        var reply = await ReceiveDpsAsync(ct).ConfigureAwait(false);
        if (reply is null && !_ep.IsNewProtocol)
        {
            // Some 3.3 devices ("device22") ignore DP_QUERY and want CONTROL_NEW with the DPs listed.
            await SendAsync(Cmd.ControlNew, new JsonObject
            {
                ["devId"] = _ep.Id, ["uid"] = _ep.Id, ["t"] = Now().ToString(), ["dps"] = new JsonObject { ["1"] = null },
            }, ct).ConfigureAwait(false);
            reply = await ReceiveDpsAsync(ct).ConfigureAwait(false);
        }
        return reply ?? throw new TuyaException("The device didn't report its status.");
    }

    /// <summary>Sets data points, e.g. {"1": true} turns switch 1 on.</summary>
    public async Task<Dictionary<string, JsonNode?>?> SetAsync(IReadOnlyDictionary<string, JsonNode?> dps, CancellationToken ct = default)
    {
        var map = new JsonObject();
        foreach (var (k, v) in dps) map[k] = v?.DeepClone();
        JsonObject body;
        uint cmd;
        if (_ep.IsNewProtocol)
        {
            cmd = Cmd.ControlNew;
            var data = new JsonObject();
            if (_ep.Cid is not null)
            {
                data["cid"] = _ep.Cid;
                data["ctype"] = 0;
            }
            data["dps"] = map;
            body = new JsonObject { ["protocol"] = 5, ["t"] = Now(), ["data"] = data };
        }
        else
        {
            cmd = Cmd.Control;
            body = new JsonObject
            {
                ["devId"] = _ep.ChildId ?? _ep.Id, ["uid"] = _ep.ChildId ?? _ep.Id, ["t"] = _ep.Cid is null ? Now().ToString() : Now(), ["dps"] = map,
            };
            if (_ep.Cid is not null) body["cid"] = _ep.Cid;
        }
        await SendAsync(cmd, body, ct).ConfigureAwait(false);
        return await ReceiveDpsAsync(ct, acceptAck: true).ConfigureAwait(false);
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    // ---- Session negotiation (3.4 / 3.5) -------------------------------------------------

    private async Task NegotiateAsync(CancellationToken ct)
    {
        var local = RandomNumberGenerator.GetBytes(16);
        await WriteAsync(EncodeRaw(Cmd.SessStart, local), ct).ConfigureAwait(false);
        var reply = await ReadMessageAsync(ct).ConfigureAwait(false);
        if (reply.Cmd != Cmd.SessResp) throw new TuyaException("The device didn't start a session. Check the protocol version.");
        var body = _ep.Version == "3.4" ? EcbDecrypt(_localKey, reply.Payload) : reply.Payload;
        if (body.Length < 48) throw new TuyaException("Unexpected session reply from the device.");
        var remote = body[..16];
        if (!CryptographicOperations.FixedTimeEquals(body.AsSpan(16, 32), HMACSHA256.HashData(_localKey, local)))
            throw new TuyaException("Wrong local key: the device rejected the session. Fetch the keys again from the Tuya cloud (re-pairing a device changes its key).");
        await WriteAsync(EncodeRaw(Cmd.SessFinish, HMACSHA256.HashData(_localKey, remote)), ct).ConfigureAwait(false);
        var mix = new byte[16];
        for (var i = 0; i < 16; i++) mix[i] = (byte)(local[i] ^ remote[i]);
        byte[] session;
        if (_ep.Version == "3.4")
        {
            session = EcbEncrypt(_localKey, mix, pad: false);
        }
        else
        {
            session = new byte[16];
            using var gcm = new AesGcm(_localKey, 16);
            gcm.Encrypt(local.AsSpan(0, 12), mix, session, new byte[16]);
        }
        _key = session;
    }

    /// <summary>Session-negotiation frames: encrypted with the local key, no version header.</summary>
    private byte[] EncodeRaw(uint cmd, byte[] payload) => _ep.Version == "3.5"
        ? Pack66(++_seq, cmd, payload, _localKey)
        : Pack55(++_seq, cmd, EcbEncrypt(_localKey, payload), _localKey);

    // ---- Send / receive ------------------------------------------------------------------

    private Task SendAsync(uint cmd, JsonObject json, CancellationToken ct) =>
        WriteAsync(Encode(cmd, Encoding.UTF8.GetBytes(json.ToJsonString())), ct);

    internal byte[] Encode(uint cmd, byte[] json)
    {
        var header = NoHeader(cmd) ? [] : VersionHeader(_ep.Version);
        switch (_ep.Version)
        {
            case "3.1":
                if (cmd != Cmd.Control) return Pack55(++_seq, cmd, json, null);
                var b64 = Convert.ToBase64String(EcbEncrypt(_localKey, json));
                var sig = Convert.ToHexStringLower(MD5.HashData(Encoding.ASCII.GetBytes($"data={b64}||lpv=3.1||{_ep.LocalKey}")))[8..24];
                return Pack55(++_seq, cmd, Encoding.ASCII.GetBytes("3.1" + sig + b64), null);
            case "3.4":
                return Pack55(++_seq, cmd, EcbEncrypt(_key, [.. header, .. json]), _key);
            case "3.5":
                return Pack66(++_seq, cmd, [.. header, .. json], _key);
            default: // 3.2 / 3.3
                return Pack55(++_seq, cmd, [.. header, .. EcbEncrypt(_localKey, json)], null);
        }
    }

    internal Message Decode(byte[] frame)
    {
        if (BinaryPrimitives.ReadUInt32BigEndian(frame) == Prefix66) return Unpack66(frame, _key);
        var m = Unpack55(frame, _ep.Version == "3.4" ? _key : null);
        if (m.Payload.Length == 0) return m;
        byte[] plain;
        switch (_ep.Version)
        {
            case "3.4":
                plain = m.Cmd is Cmd.SessResp ? m.Payload : EcbDecrypt(_key, m.Payload);
                break;
            case "3.1":
                var p = m.Payload.AsSpan();
                if (p.Length > 0 && p[0] == (byte)'{') { plain = m.Payload; break; }
                if (p.StartsWith("3.1"u8)) p = p[19..];
                plain = EcbDecrypt(_localKey, Convert.FromBase64String(Encoding.ASCII.GetString(p)));
                break;
            default:
                var body = StripVersionHeader(m.Payload);
                plain = body.Length > 0 && body[0] == (byte)'{' ? body.ToArray() : EcbDecrypt(_localKey, body);
                break;
        }
        return m with { Payload = StripVersionHeader(plain).ToArray() };
    }

    private async Task<Dictionary<string, JsonNode?>?> ReceiveDpsAsync(CancellationToken ct, bool acceptAck = false)
    {
        var until = DateTime.UtcNow + Timeout;
        var sawAck = false;
        while (DateTime.UtcNow < until)
        {
            Message m;
            try
            {
                m = await ReadMessageAsync(ct, until - DateTime.UtcNow).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                break;
            }
            if (m.RetCode is > 0 && m.Payload.Length == 0) throw new TuyaException($"The device refused the command (code {m.RetCode}).");
            var payload = StripVersionHeader(m.Payload);
            if (payload.Length == 0)
            {
                sawAck = true;
                continue;
            }
            var text = Encoding.UTF8.GetString(payload);
            if (text.Contains("data unvalid", StringComparison.OrdinalIgnoreCase)) return null;
            JsonNode? node;
            try { node = JsonNode.Parse(text); }
            catch (JsonException) { continue; }
            var dps = (node?["dps"] ?? node?["data"]?["dps"]) as JsonObject;
            if (dps is null) continue;
            var cid = node?["cid"]?.GetValue<string>() ?? node?["data"]?["cid"]?.GetValue<string>();
            if (_ep.Cid is not null && cid is not null && cid != _ep.Cid) continue; // another Zigbee child's update
            return dps.ToDictionary(p => p.Key, p => p.Value?.DeepClone());
        }
        if (acceptAck && sawAck) return null;
        throw new TuyaException(sawAck ? "The device accepted the command but sent no status." : "The device didn't answer. Check the protocol version and local key.");
    }

    private async Task WriteAsync(byte[] frame, CancellationToken ct)
    {
        try { await _stream!.WriteAsync(frame, ct).ConfigureAwait(false); }
        catch (IOException ex) { throw new TuyaException("The device closed the connection (often a wrong local key or protocol version).", ex); }
    }

    private async Task<Message> ReadMessageAsync(CancellationToken ct, TimeSpan? wait = null)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(wait ?? Timeout);
        try
        {
            var head = new byte[18];
            await _stream!.ReadExactlyAsync(head.AsMemory(0, 16), t.Token).ConfigureAwait(false);
            var prefix = BinaryPrimitives.ReadUInt32BigEndian(head);
            if (prefix == Prefix66) await _stream.ReadExactlyAsync(head.AsMemory(16, 2), t.Token).ConfigureAwait(false);
            else if (prefix != Prefix55) throw new TuyaException("The device sent something that isn't a Tuya frame.");
            var total = FrameLength(head);
            if (total > 64 * 1024 || total < 20) throw new TuyaException("The device sent a malformed frame.");
            var headLen = prefix == Prefix66 ? 18 : 16;
            var frame = new byte[total];
            head.AsSpan(0, headLen).CopyTo(frame);
            await _stream.ReadExactlyAsync(frame.AsMemory(headLen), t.Token).ConfigureAwait(false);
            return Decode(frame);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException)
        {
            throw new TuyaException("The device closed the connection (often a wrong local key or protocol version).", ex);
        }
    }

    public ValueTask DisposeAsync()
    {
        _tcp.Dispose();
        return ValueTask.CompletedTask;
    }
}
