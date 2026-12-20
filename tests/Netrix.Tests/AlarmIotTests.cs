using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Netrix.Devices.Alarm.Texecom;
using Netrix.Devices.Cameras;
using Netrix.Devices.Tuya;
using Xunit;

namespace Netrix.Tests;

/// <summary>A simulated Texecom Premier Elite 48 behind a SmartCom, speaking the Connect protocol on loopback.</summary>
public sealed class FakeTexecom : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private NetworkStream? _client;
    private byte _msgSeq;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string Password { get; set; } = "1234";
    public string Identity { get; set; } = "Elite 48 0 V5.02.01LS1";
    public byte[] ZoneStates { get; } = new byte[48];
    public List<(byte Cmd, byte[] Args)> Received { get; } = [];
    public byte AreaFlagsArmed { get; set; }
    public bool RefuseArm { get; set; }
    public DateTime Clock { get; set; } = new(2026, 12, 20, 9, 30, 0);
    public ushort LogPointer { get; set; } = 3;

    public static readonly string[] ZoneNames = ["Front door", "Hall PIR", "Lounge PIR", "Kitchen glass break"];
    public static readonly byte[] ZoneTypes = [1, 3, 3, 4];

    public FakeTexecom()
    {
        _listener.Start();
        _ = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                _client = tcp.GetStream();
                var loggedIn = false;
                var head = new byte[4];
                while (true)
                {
                    try { await _client.ReadExactlyAsync(head, _stop.Token); }
                    catch (Exception) { break; }
                    var rest = new byte[head[2] - 4];
                    await _client.ReadExactlyAsync(rest, _stop.Token);
                    byte[] frame = [.. head, .. rest];
                    Assert.Equal(TexecomPanel.Crc8(frame.AsSpan(0, frame.Length - 1)), frame[^1]);
                    var cmd = frame[4];
                    var args = frame[5..^1];
                    lock (Received) Received.Add((cmd, args));
                    byte[]? reply = cmd switch
                    {
                        1 => [(loggedIn = Encoding.ASCII.GetString(args) == Password) ? (byte)6 : (byte)0x15],
                        _ when !loggedIn => [0x15],
                        2 => ZoneStates.Skip(args[0] - 1).Take(args[1]).ToArray(),
                        3 => Zone(args[0]),
                        6 => [RefuseArm ? (byte)0x15 : (byte)6],
                        8 or 9 or 24 or 37 => [6],
                        11 => args[0] == 0 ? [0] : [0, 0, 0, 0, 0, AreaFlagsArmed, AreaFlagsArmed, 0],
                        13 => Pad("  Premier Elite    09:30 Sun 20 ", 32),
                        15 => [(byte)LogPointer, (byte)(LogPointer >> 8)],
                        16 => Log(BitConverter.ToUInt16(args, 0), args[2]),
                        22 => Pad(Identity, 32),
                        23 => [(byte)Clock.Day, (byte)Clock.Month, (byte)(Clock.Year - 2000), (byte)Clock.Hour, (byte)Clock.Minute, (byte)Clock.Second],
                        25 => [130, 135, 131, 20, 2],
                        35 => [args[0], .. Pad(args[0] == 1 ? "House" : $"Area {args[0]}", 16), 30, 0, 30, 0, 45, 0, 0, 0],
                        _ => null,
                    };
                    if (reply is null) continue;
                    await _client.WriteAsync(TexecomPanel.Frame((byte)'R', head[3], [cmd, .. reply]));
                }
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested)
        {
        }
    }

    private static byte[] Zone(int n) =>
        [n <= ZoneTypes.Length ? ZoneTypes[n - 1] : (byte)0, 1, .. Pad(n <= ZoneNames.Length ? ZoneNames[n - 1] : "", 32)];

    private static byte[] Pad(string s, int n) => Encoding.ASCII.GetBytes(s.PadRight(n, '\0')[..n]);

    public static uint Stamp(DateTime t) =>
        (uint)(t.Second | t.Minute << 6 | t.Month << 12 | t.Hour << 16 | t.Day << 21 | (t.Year - 2000) << 26);

    private byte[] Log(int index, int count)
    {
        var all = new List<byte>();
        for (var i = 0; i < count; i++)
        {
            var at = (index + i) % 500;
            if (at >= LogPointer) { all.AddRange(new byte[8]); continue; }
            var entry = new byte[8];
            entry[0] = (byte)(at == 2 ? 37 : 31); // Open/Close (armed) or User Code
            entry[1] = (byte)(at == 2 ? 16 : 26);
            entry[2] = 1;
            entry[3] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(4), Stamp(new DateTime(2026, 12, 20, 9, 0, at)));
            all.AddRange(entry);
        }
        return all.ToArray();
    }

    /// <summary>Pushes a zone event like the panel does when a detector trips.</summary>
    public Task PushZoneAsync(int zone, byte state)
    {
        ZoneStates[zone - 1] = state;
        return _client!.WriteAsync(TexecomPanel.Frame((byte)'M', ++_msgSeq, [1, (byte)zone, state])).AsTask();
    }

    public Task PushAreaAsync(int area, byte state) => _client!.WriteAsync(TexecomPanel.Frame((byte)'M', ++_msgSeq, [2, (byte)area, state])).AsTask();

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        return ValueTask.CompletedTask;
    }
}

public class TexecomTests
{
    private static Task<TexecomPanel> Connect(FakeTexecom fake, string password = "1234") =>
        TexecomPanel.ConnectAsync("127.0.0.1", fake.Port, password, loginDelay: TimeSpan.Zero);

    [Fact]
    public void Frame_layout_and_crc()
    {
        var f = TexecomPanel.Frame((byte)'C', 7, [22]);
        Assert.Equal(new byte[] { (byte)'t', (byte)'C', 6, 7, 22 }, f[..5]);
        Assert.Equal(TexecomPanel.Crc8(f.AsSpan(0, 5)), f[5]);
        Assert.NotEqual(TexecomPanel.Crc8([1, 2, 3]), TexecomPanel.Crc8([1, 2, 4]));
    }

    [Theory]
    [InlineData("Elite 48 0 V5.02.01LS1", "Premier Elite 48", 48, "V5.02.01LS1", 4, 1, 500)]
    [InlineData("Elite 168 0 V6.06.03", "Premier Elite 168", 168, "V6.06.03", 16, 2, 2000)]
    [InlineData("Elite 640 0 V5.01", "Premier Elite 640", 640, "V5.01", 64, 8, 0)]
    public void Identity_parsing(string raw, string model, int zones, string fw, int areas, int bitmap, int log)
    {
        var id = PanelIdentity.Parse(raw);
        Assert.Equal((model, zones, fw, areas, bitmap, log), (id.Model, id.Zones, id.Firmware, id.Areas, id.AreaBitmapBytes, id.LogCapacity));
    }

    [Fact]
    public async Task Login_identity_zones_and_area_control()
    {
        await using var fake = new FakeTexecom();
        fake.ZoneStates[1] = 1; // Hall PIR active
        fake.ZoneStates[2] = 0x22; // tamper + omitted
        await using var panel = await Connect(fake);

        Assert.Equal("Premier Elite 48", panel.Identity.Model);
        Assert.Contains(fake.Received, r => r.Cmd == 37 && r.Args.SequenceEqual(new byte[] { 0x3E, 0 }));

        var hall = await panel.GetZoneAsync(2);
        Assert.Equal(("Hall PIR", "Interior", 1UL), (hall.Name, hall.TypeText, hall.Areas));
        var states = await panel.GetZoneStatesAsync(1, 48);
        Assert.Equal(ZoneCondition.Active, states[1].Condition);
        Assert.Equal("Tamper · Omitted", states[2].Text);

        Assert.Equal(new DateTime(2026, 12, 20, 9, 30, 0), await panel.GetClockAsync());
        var power = await panel.GetPowerAsync();
        Assert.Equal(14.05, power.SystemVolts);
        Assert.Equal("House", (await panel.GetAreaAsync(1)).Name);

        fake.AreaFlagsArmed = 0b10;
        var areas = await panel.GetAreaStatesAsync();
        Assert.Equal([AreaCondition.Disarmed, AreaCondition.Armed, AreaCondition.Disarmed, AreaCondition.Disarmed], areas);

        await panel.ArmAsync([1, 3], 2);
        Assert.Equal(new byte[] { 2, 0b101 }, fake.Received.Last(r => r.Cmd == 6).Args);
        await panel.DisarmAsync([1]);
        fake.RefuseArm = true;
        await Assert.ThrowsAsync<DeviceException>(() => panel.ArmAsync([1], 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => panel.AreaBitmap([5]));
    }

    [Fact]
    public async Task Wrong_password_is_an_auth_failure()
    {
        await using var fake = new FakeTexecom();
        var ex = await Assert.ThrowsAsync<DeviceException>(() => Connect(fake, "9999"));
        Assert.True(ex.IsAuthFailure);
    }

    [Fact]
    public async Task Live_zone_and_area_events()
    {
        await using var fake = new FakeTexecom();
        await using var panel = await Connect(fake);
        var zone = new TaskCompletionSource<(int, ZoneState)>();
        var area = new TaskCompletionSource<AreaEvent>();
        panel.ZoneChanged += (n, s) => zone.TrySetResult((n, s));
        panel.AreaChanged += a => area.TrySetResult(a);
        await fake.PushZoneAsync(3, 1);
        await fake.PushAreaAsync(1, 1);
        var (n, s) = await zone.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal((3, ZoneCondition.Active), (n, s.Condition));
        Assert.Equal(new AreaEvent(1, AreaCondition.InExit), await area.Task.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task Stored_log_newest_first()
    {
        await using var fake = new FakeTexecom();
        await using var panel = await Connect(fake);
        var log = await panel.GetLogAsync(3);
        Assert.Equal(3, log.Count);
        Assert.Equal("Open/Close (away armed)", log[0].TypeText);
        Assert.Equal("Armed", log[0].GroupText);
        Assert.Equal(new DateTime(2026, 12, 20, 9, 0, 2), log[0].Time);
        Assert.Equal(new DateTime(2026, 12, 20, 9, 0, 0), log[2].Time);
    }
}

/// <summary>A simulated Tuya Wi-Fi device (device side of the LAN protocol) on loopback.</summary>
public sealed class FakeTuya : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly byte[] _key;
    public string Version { get; }
    public string Key { get; }
    public Dictionary<string, JsonNode?> Dps { get; } = new() { ["1"] = false, ["2"] = true, ["9"] = 0 };
    public Dictionary<string, Dictionary<string, JsonNode?>> Children { get; } = [];
    public List<string> Requests { get; } = [];
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public FakeTuya(string version, string key = "0123456789abcdef")
    {
        Version = version;
        Key = key;
        _key = Encoding.UTF8.GetBytes(key);
        _listener.Start();
        _ = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                var s = tcp.GetStream();
                var session = _key;
                byte[]? deviceNonce = null, clientNonce = null;
                uint seq = 100;
                while (true)
                {
                    byte[] frame;
                    try { frame = await ReadFrame(s); }
                    catch (Exception) { break; }
                    var is66 = BinaryPrimitives.ReadUInt32BigEndian(frame) == 0x00006699;
                    var cmd = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(is66 ? 10 : 8));
                    var plain = Open(frame, is66, cmd, session);
                    if (cmd == 3)
                    {
                        clientNonce = plain;
                        deviceNonce = RandomNumberGenerator.GetBytes(16);
                        await Send(s, ++seq, 4, [.. deviceNonce, .. HMACSHA256.HashData(_key, clientNonce)], _key, raw: true);
                        continue;
                    }
                    if (cmd == 5)
                    {
                        Assert.Equal(HMACSHA256.HashData(_key, deviceNonce!), plain);
                        var mix = clientNonce!.Zip(deviceNonce!, (a, b) => (byte)(a ^ b)).ToArray();
                        if (Version == "3.4")
                        {
                            using var aes = Aes.Create();
                            aes.Key = _key;
                            session = aes.EncryptEcb(mix, PaddingMode.None);
                        }
                        else
                        {
                            session = new byte[16];
                            using var gcm = new AesGcm(_key, 16);
                            gcm.Encrypt(clientNonce.AsSpan(0, 12), mix, session, new byte[16]);
                        }
                        continue;
                    }
                    var text = Encoding.UTF8.GetString(plain.Length >= 15 && plain[0] == (byte)'3' && plain[1] == (byte)'.' ? plain[15..] : plain);
                    lock (Requests) Requests.Add($"{cmd}:{text}");
                    var json = JsonNode.Parse(text)!;
                    var cid = json["cid"]?.ToString() ?? json["data"]?["cid"]?.ToString();
                    var target = cid is null ? Dps : Children[cid];
                    var dps = json["dps"] as JsonObject ?? json["data"]?["dps"] as JsonObject;
                    if (cmd is 7 or 13 && dps is not null)
                    {
                        foreach (var (k, v) in dps) target[k] = v?.DeepClone();
                        await Send(s, ++seq, cmd, [], session); // empty ack first
                    }
                    var reply = new JsonObject { ["devId"] = "dev1", ["dps"] = new JsonObject(target.Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))) };
                    if (cid is not null) reply["cid"] = cid;
                    await Send(s, ++seq, cmd is 7 or 13 ? 8u : cmd, Encoding.UTF8.GetBytes(reply.ToJsonString()), session, header: cmd is 7 or 13);
                }
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested)
        {
        }
    }

    private static async Task<byte[]> ReadFrame(NetworkStream s)
    {
        var head = new byte[16];
        await s.ReadExactlyAsync(head);
        if (BinaryPrimitives.ReadUInt32BigEndian(head) == 0x00006699)
        {
            var more = new byte[2];
            await s.ReadExactlyAsync(more);
            head = [.. head, .. more];
            var len = (int)BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(14));
            var rest = new byte[len + 4];
            await s.ReadExactlyAsync(rest);
            return [.. head, .. rest];
        }
        var l = (int)BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(12));
        var body = new byte[l];
        await s.ReadExactlyAsync(body);
        return [.. head, .. body];
    }

    private byte[] Open(byte[] f, bool is66, uint cmd, byte[] key)
    {
        if (is66)
        {
            var len = (int)BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(14));
            var ct = f.AsSpan(30, len - 28);
            var pt = new byte[ct.Length];
            using var gcm = new AesGcm(key, 16);
            gcm.Decrypt(f.AsSpan(18, 12), ct, f.AsSpan(30 + ct.Length, 16), pt, f.AsSpan(4, 14));
            return pt;
        }
        var trailer = Version == "3.4" ? 32 : 4;
        var payload = f.AsSpan(16, f.Length - 16 - trailer - 4);
        if (Version == "3.4")
            Assert.Equal(HMACSHA256.HashData(key, f.AsSpan(0, f.Length - 36)), f.AsSpan(f.Length - 36, 32).ToArray());
        if (Version == "3.3" && payload.Length > 15 && payload[0] == (byte)'3') payload = payload[15..];
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptEcb(payload, PaddingMode.PKCS7);
    }

    private async Task Send(NetworkStream s, uint seq, uint cmd, byte[] payload, byte[] key, bool raw = false, bool header = false)
    {
        byte[] ret = [0, 0, 0, 0];
        byte[] hdr = header ? [.. Encoding.ASCII.GetBytes(Version), .. new byte[12]] : [];
        byte[] frame;
        if (Version == "3.5")
        {
            frame = Pack66(seq, cmd, [.. ret, .. hdr, .. payload], key);
        }
        else
        {
            using var aes = Aes.Create();
            aes.Key = key;
            var enc = payload.Length == 0 ? [] : aes.EncryptEcb(Version == "3.4" ? [.. hdr, .. payload] : payload, PaddingMode.PKCS7);
            byte[] body = Version == "3.4" ? [.. ret, .. enc] : [.. ret, .. hdr, .. enc];
            frame = Pack55(seq, cmd, body, Version == "3.4" ? key : null);
        }
        _ = raw;
        await s.WriteAsync(frame);
    }

    // Device-side framing, written independently of Netrix's own packer.
    private static byte[] Pack55(uint seq, uint cmd, byte[] body, byte[]? hmac)
    {
        var trailer = hmac is null ? 4 : 32;
        var f = new byte[16 + body.Length + trailer + 4];
        BinaryPrimitives.WriteUInt32BigEndian(f, 0x000055AA);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(4), seq);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(8), cmd);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(12), (uint)(body.Length + trailer + 4));
        body.CopyTo(f, 16);
        var signed = f.AsSpan(0, 16 + body.Length);
        if (hmac is null) BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(16 + body.Length), System.IO.Hashing.Crc32.HashToUInt32(signed));
        else HMACSHA256.HashData(hmac, signed).CopyTo(f, 16 + body.Length);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(f.Length - 4), 0x0000AA55);
        return f;
    }

    private static byte[] Pack66(uint seq, uint cmd, byte[] pt, byte[] key)
    {
        var f = new byte[18 + 12 + pt.Length + 16 + 4];
        BinaryPrimitives.WriteUInt32BigEndian(f, 0x00006699);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(6), seq);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(10), cmd);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(14), (uint)(12 + pt.Length + 16));
        RandomNumberGenerator.Fill(f.AsSpan(18, 12));
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(f.AsSpan(18, 12), pt, f.AsSpan(30, pt.Length), f.AsSpan(30 + pt.Length, 16), f.AsSpan(4, 14));
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(f.Length - 4), 0x00009966);
        return f;
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        return ValueTask.CompletedTask;
    }
}

public class TuyaTests
{
    [Theory]
    [InlineData("3.3")]
    [InlineData("3.4")]
    [InlineData("3.5")]
    public async Task Reads_and_switches_a_wifi_module(string version)
    {
        await using var fake = new FakeTuya(version);
        var ep = new TuyaEndpoint("127.0.0.1", "dev1", fake.Key, version, Port: fake.Port);
        await using (var d = await TuyaDevice.ConnectAsync(ep))
        {
            var dps = await d.GetStatusAsync();
            Assert.False(dps["1"]!.GetValue<bool>());
            Assert.True(dps["2"]!.GetValue<bool>());
        }
        await using (var d = await TuyaDevice.ConnectAsync(ep))
        {
            var after = await d.SetAsync(new Dictionary<string, JsonNode?> { ["1"] = true });
            Assert.True(after!["1"]!.GetValue<bool>());
        }
        Assert.True(fake.Dps["1"]!.GetValue<bool>());
        if (version != "3.3") Assert.Contains(fake.Requests, r => r.StartsWith("13:{\"protocol\":5", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("3.3")]
    [InlineData("3.5")]
    public async Task Zigbee_child_through_the_gateway(string version)
    {
        await using var fake = new FakeTuya(version);
        fake.Children["a4c1380001"] = new() { ["1"] = false };
        var ep = new TuyaEndpoint("127.0.0.1", "gw1", fake.Key, version, Cid: "a4c1380001", ChildId: "child1", Port: fake.Port);
        await using var d = await TuyaDevice.ConnectAsync(ep);
        await d.SetAsync(new Dictionary<string, JsonNode?> { ["1"] = true });
        Assert.True(fake.Children["a4c1380001"]["1"]!.GetValue<bool>());
        Assert.False(fake.Dps["1"]!.GetValue<bool>()); // the gateway's own DPs are untouched
    }

    [Fact]
    public async Task Wrong_key_fails_clearly_on_34()
    {
        await using var fake = new FakeTuya("3.4");
        var ep = new TuyaEndpoint("127.0.0.1", "dev1", "ffffffffffffffff", "3.4", Port: fake.Port);
        var ex = await Assert.ThrowsAsync<TuyaException>(() => TuyaDevice.ConnectAsync(ep));
        Assert.Contains("local key", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Crc32_matches_the_standard_check_value() =>
        Assert.Equal(0xCBF43926u, TuyaProtocolAccess.Crc32("123456789"u8));

    [Fact]
    public void Discovery_decodes_33_and_35_broadcasts_and_ignores_own_request()
    {
        var json = """{"ip":"192.168.1.50","gwId":"bf1234567890abcdef","active":2,"ablilty":0,"encrypt":true,"productKey":"keyabc","version":"3.3"}"""u8.ToArray();
        using var aes = Aes.Create();
        aes.Key = MD5.HashData("yGAdlopoPVldABfn"u8);
        var enc = aes.EncryptEcb(json, PaddingMode.PKCS7);
        var p33 = TuyaProtocolAccess.Pack55(0, 0x13, [0, 0, 0, 0, .. enc]);
        var b = TuyaDiscoveryAccess.Parse(p33, IPAddress.Parse("192.168.1.50"));
        Assert.Equal(("192.168.1.50", "bf1234567890abcdef", "3.3", true), (b!.Ip, b.Id, b.Version, b.Encrypted));

        var j35 = """{"ip":"192.168.1.51","gwId":"bf35","version":"3.5"}"""u8.ToArray();
        var p35 = TuyaProtocolAccess.Pack66(0, 0x25, [0, 0, 0, 0, .. j35], MD5.HashData("yGAdlopoPVldABfn"u8));
        Assert.Equal("3.5", TuyaDiscoveryAccess.Parse(p35, IPAddress.Loopback)!.Version);

        var own = TuyaProtocolAccess.Pack66(0, 0x25, """{"from":"app","ip":"192.168.1.10"}"""u8.ToArray(), MD5.HashData("yGAdlopoPVldABfn"u8));
        Assert.Null(TuyaDiscoveryAccess.Parse(own, IPAddress.Loopback));
    }

    [Fact]
    public void Cloud_signature_is_stable_and_includes_token()
    {
        var a = TuyaCloudAccess.Sign("id", "secret", null, "1700000000000", "GET", "", "/v1.0/token?grant_type=1");
        var b = TuyaCloudAccess.Sign("id", "secret", "tok", "1700000000000", "GET", "", "/v1.0/token?grant_type=1");
        Assert.Equal(64, a.Length);
        Assert.Equal(a.ToUpperInvariant(), a);
        Assert.NotEqual(a, b);
        // HMAC-SHA256("secret", "id" + "1700000000000" + "GET\n<sha256 of empty>\n\n/v1.0/token?grant_type=1")
        var expected = Convert.ToHexString(HMACSHA256.HashData("secret"u8,
            Encoding.UTF8.GetBytes("id1700000000000GET\ne3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855\n\n/v1.0/token?grant_type=1")));
        Assert.Equal(expected, a);
    }
}

// Thin wrappers so the tests read clearly (the protocol types are internal).
internal static class TuyaProtocolAccess
{
    public static uint Crc32(ReadOnlySpan<byte> d) => TuyaProtocol.Crc32(d);
    public static byte[] Pack55(uint seq, uint cmd, byte[] payload) => TuyaProtocol.Pack55(seq, cmd, payload, null);
    public static byte[] Pack66(uint seq, uint cmd, byte[] pt, byte[] key) => TuyaProtocol.Pack66(seq, cmd, pt, key);
}

internal static class TuyaDiscoveryAccess
{
    public static TuyaBeacon? Parse(byte[] d, IPAddress from) => TuyaDiscovery.Parse(d, from);
}

internal static class TuyaCloudAccess
{
    public static string Sign(string id, string secret, string? token, string t, string m, string body, string url) =>
        TuyaCloud.Sign(id, secret, token, t, m, body, url);
}
