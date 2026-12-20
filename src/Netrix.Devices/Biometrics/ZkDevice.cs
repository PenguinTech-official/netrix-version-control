using System.Globalization;
using System.Text.Json.Nodes;
using Netrix.Devices.Cameras;

namespace Netrix.Devices.Biometrics;

/// <summary>A connected ZKTeco / eSSL terminal (standalone SDK over TCP/UDP 4370).</summary>
public sealed class ZkDevice : IAsyncDisposable
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(6);

    private readonly IZkChannel _channel;

    private ZkDevice(IZkChannel channel, string host, int port)
    {
        _channel = channel;
        Host = host;
        Port = port;
    }

    public string Host { get; }
    public int Port { get; }
    public BioDeviceInfo? Info { get; private set; }

    /// <summary>Connects; the channel is owned by the device from here on.</summary>
    public static async Task<ZkDevice> ConnectAsync(IZkChannel channel, string host, int port = 4370, int commKey = 0,
        CancellationToken ct = default, Func<string, int, CancellationToken, Task<bool>>? reachable = null)
    {
        var device = new ZkDevice(channel, host, port);
        try
        {
            // The SDK waits about a minute on a wrong IP; check quickly first.
            if (!await (reachable ?? IsReachableAsync)(host, port, ct))
                throw new DeviceException($"{host} doesn't answer. Check the IP and that this PC is on the same network " +
                                          "(add a temporary IP in that range from the scanner if needed).");
            try
            {
                await device.Call("connect", new JsonObject { ["ip"] = host, ["port"] = port, ["commKey"] = commKey }, Short, ct);
            }
            catch (DeviceException ex) when (ex.InnerException is null)
            {
                throw new DeviceException(ConnectFailure(host, port, null), ex);
            }
            device.Info = await device.GetInfoAsync(ct);
            return device;
        }
        catch (ZkCallException ex)
        {
            channel.Dispose();
            throw new DeviceException(ex.Code is -9001 or -9002 ? ex.Message : ConnectFailure(host, port, ex.Code), ex);
        }
        catch
        {
            channel.Dispose();
            throw;
        }
    }

    /// <summary>TCP 4370 accepts or refuses (both mean the host is there); otherwise try ping (old devices are UDP-only).</summary>
    public static async Task<bool> IsReachableAsync(string host, int port, CancellationToken ct)
    {
        using (var tcp = new System.Net.Sockets.TcpClient())
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await tcp.ConnectAsync(host, port, cts.Token);
                return true;
            }
            catch (System.Net.Sockets.SocketException ex) when (ex.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused)
            {
                return true;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
            }
        }
        try
        {
            using var ping = new System.Net.NetworkInformation.Ping();
            for (var i = 0; i < 2; i++)
                if ((await ping.SendPingAsync(host, 1000)).Status == System.Net.NetworkInformation.IPStatus.Success) return true;
        }
        catch (System.Net.NetworkInformation.PingException) { }
        return false;
    }

    internal static string ConnectFailure(string host, int port, int? code) =>
        $"Could not connect to {host}:{port}{(code is { } c ? $" (code {c})" : " (no reply)")}. Check that the IP is right and reachable, that port {port} isn't blocked, " +
        "and the device's Comm Key (menu COMM > Comm Key, usually 0). Close eTimeTrackLite or other software connected to it, and " +
        "devices set to cloud/ADMS-only mode may refuse direct connections.";

    public async Task<BioDeviceInfo> GetInfoAsync(CancellationToken ct = default)
    {
        var r = (await Call("info", null, Short, ct))!.AsObject();
        var c = r["counts"] as JsonObject ?? [];
        int? N(string k) => c[k]?.GetValue<int>();
        var face = S(r, "faceVersion");
        var faceOn = S(r, "faceOn");
        var info = new BioDeviceInfo(
            Model: S(r, "deviceName") ?? S(r, "productCode"),
            ProductCode: S(r, "productCode"),
            SerialNumber: S(r, "serial"),
            Firmware: S(r, "firmware"),
            Platform: S(r, "platform"),
            MacAddress: S(r, "mac")?.ToUpperInvariant(),
            Vendor: S(r, "oemVendor") ?? S(r, "vendor"),
            FingerprintAlgorithm: S(r, "fpVersion"),
            FaceAlgorithm: face,
            HasFace: faceOn == "1" || (N("faceCapacity") ?? 0) > 0,
            Counts: new BioCounts(N("users"), N("admins"), N("fingerprints"), N("faces"), N("passwords"), N("logs"),
                N("userCapacity"), N("fingerprintCapacity"), N("faceCapacity"), N("logCapacity")));
        Info = info;
        return info;
    }

    public async Task<DateTime> GetTimeAsync(CancellationToken ct = default)
    {
        var r = await Call("getTime", null, Short, ct);
        return DateTime.ParseExact(r!["time"]!.GetValue<string>(), "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
    }

    public Task SetTimeAsync(DateTime local, CancellationToken ct = default) =>
        Call("setTime", new JsonObject { ["time"] = local.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) }, Short, ct);

    public async Task<IReadOnlyList<BioUser>> GetUsersAsync(bool templates, bool faces, CancellationToken ct = default)
    {
        var r = await Call("users", new JsonObject { ["templates"] = templates, ["faces"] = faces }, Long, ct);
        return (r as JsonArray ?? []).Select(n => ParseUser(n!.AsObject())).ToList();
    }

    /// <summary>Adds or updates users. Returns per-user problems (for example a face format the device can't take).</summary>
    public async Task<IReadOnlyList<BioProblem>> SetUsersAsync(IEnumerable<BioUser> users, bool templates, bool faces, CancellationToken ct = default)
    {
        var list = new JsonArray();
        foreach (var u in users) list.Add(ToJson(u, templates, faces));
        if (list.Count == 0) return [];
        var r = await Call("setUsers", new JsonObject { ["users"] = list }, Long, ct);
        return (r?["problems"] as JsonArray ?? []).Select(p => new BioProblem(
            p!["id"]!.GetValue<string>(), p["what"]!.GetValue<string>(), Describe(p["code"]?.GetValue<int>() ?? 0, p["what"]!.GetValue<string>()))).ToList();
    }

    public Task DeleteUserAsync(string id, CancellationToken ct = default) => Call("deleteUser", new JsonObject { ["id"] = id }, Short, ct);

    public Task ClearAdministratorsAsync(CancellationToken ct = default) => Call("clearAdmins", null, Short, ct);

    /// <summary>Puts the device in enrolment mode for one finger; the person then scans at the device.</summary>
    public Task StartFingerEnrollAsync(string id, int finger, CancellationToken ct = default) =>
        Call("enroll", new JsonObject { ["id"] = id, ["finger"] = finger }, Short, ct);

    public Task CancelAsync(CancellationToken ct = default) => Call("cancel", null, Short, ct);

    public async Task<IReadOnlyList<AttendanceLog>> GetLogsAsync(CancellationToken ct = default)
    {
        var r = await Call("logs", null, Long, ct);
        var list = new List<AttendanceLog>();
        foreach (var n in r as JsonArray ?? [])
        {
            var a = n!.AsArray();
            if (!DateTime.TryParseExact(a[1]!.GetValue<string>(), "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                continue; // corrupt record
            list.Add(new AttendanceLog(a[0]!.GetValue<string>(), t, a[2]!.GetValue<int>(), a[3]!.GetValue<int>(), a[4]!.GetValue<int>()));
        }
        return list.OrderBy(l => l.Time).ToList();
    }

    public Task ClearLogsAsync(CancellationToken ct = default) => Call("clearLogs", null, Short, ct);

    public Task RestartAsync(CancellationToken ct = default) => Call("restart", null, Short, ct);

    public async ValueTask DisposeAsync()
    {
        try { await _channel.CallAsync("disconnect", null, TimeSpan.FromSeconds(5)); } catch { }
        _channel.Dispose();
    }

    // ---- Copy rules ----------------------------------------------------------------------

    /// <summary>
    /// Whether templates from <paramref name="from"/> can go to <paramref name="to"/>. Fingerprint templates only work between
    /// the same algorithm version (9 vs 10); faces likewise, and visible-light face templates generally can't be copied at all.
    /// </summary>
    public static (bool Fingers, bool Faces, string? Note) CopyCompatibility(BioDeviceInfo from, BioDeviceInfo to)
    {
        var fingers = Same(from.FingerprintAlgorithm, to.FingerprintAlgorithm);
        var faces = from.HasFace && to.HasFace && Same(from.FaceAlgorithm, to.FaceAlgorithm);
        var notes = new List<string>();
        if (!fingers)
            notes.Add($"Fingerprint formats differ (version {from.FingerprintAlgorithm ?? "?"} → {to.FingerprintAlgorithm ?? "?"}): fingerprints must be enrolled again.");
        if (from.HasFace && to.HasFace && !faces)
            notes.Add($"Face formats differ (version {from.FaceAlgorithm ?? "?"} → {to.FaceAlgorithm ?? "?"}): faces must be enrolled again.");
        return (fingers, faces, notes.Count == 0 ? null : string.Join(" ", notes));
    }

    private static bool Same(string? a, string? b) =>
        string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b) || string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Friendly text for ZKTeco SDK error codes.</summary>
    public static string Describe(int code, string what = "") => code switch
    {
        -103 when what == "face" => "this device uses a different face format (face must be enrolled again here)",
        -103 => "format not supported by this device",
        -100 => "the operation failed or the data doesn't exist",
        -10 => "data length was wrong",
        -5 => "already exists",
        -4 => "the device is full",
        -3 => "wrong size",
        -2 => "read/write error on the device",
        -1 => "the connection was lost",
        -201 => "the device is busy (someone is using its menu?)",
        -307 => "timed out",
        4 => "invalid value",
        _ => $"code {code}",
    };

    // ---- Internals -----------------------------------------------------------------------

    private async Task<JsonNode?> Call(string op, JsonObject? args, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            return await _channel.CallAsync(op, args, timeout, ct);
        }
        catch (ZkCallException ex) when (op != "connect")
        {
            throw new DeviceException($"{ex.Message} ({Describe(ex.Code)})", ex);
        }
    }

    private static string? S(JsonObject o, string k) => o[k]?.GetValue<string>() is { Length: > 0 } s ? s : null;

    internal static BioUser ParseUser(JsonObject u) => new()
    {
        Id = u["id"]!.GetValue<string>(),
        Name = u["name"]?.GetValue<string>() ?? "",
        Password = u["password"]?.GetValue<string>() ?? "",
        Privilege = (BioPrivilege)Math.Clamp(u["privilege"]?.GetValue<int>() ?? 0, 0, 3),
        Enabled = u["enabled"]?.GetValue<bool>() ?? true,
        Card = u["card"]?.GetValue<string>() ?? "",
        Fingers = (u["fingers"] as JsonArray ?? []).Select(f => new BioFinger(f!["finger"]!.GetValue<int>(), f["flag"]?.GetValue<int>() ?? 1,
            f["data"]!.GetValue<string>())).ToList(),
        Face = u["face"]?.GetValue<string>(),
        FaceLength = u["faceLength"]?.GetValue<int>() ?? 0,
    };

    internal static JsonObject ToJson(BioUser u, bool templates, bool faces)
    {
        var o = new JsonObject
        {
            ["id"] = u.Id, ["name"] = u.Name, ["password"] = u.Password, ["privilege"] = (int)u.Privilege,
            ["enabled"] = u.Enabled, ["card"] = u.Card,
        };
        if (templates && u.Fingers.Count > 0)
            o["fingers"] = new JsonArray(u.Fingers.Select(f => (JsonNode)new JsonObject { ["finger"] = f.Finger, ["flag"] = f.Flag, ["data"] = f.Data }).ToArray());
        if (faces && u.Face is { Length: > 0 })
        {
            o["face"] = u.Face;
            o["faceLength"] = u.FaceLength;
        }
        return o;
    }

    /// <summary>Checks user fields before sending them to a device.</summary>
    public static string? Validate(BioUser u)
    {
        if (string.IsNullOrWhiteSpace(u.Id)) return "User ID is required.";
        if (u.Id.Length > 9 || !u.Id.All(char.IsAsciiDigit)) return "User ID must be digits only, up to 9 (most devices).";
        if (u.Name.Length > 24) return "Name is too long (24 characters max on most devices).";
        if (u.Password.Length > 8 || !u.Password.All(char.IsAsciiDigit)) return "Password must be digits only, up to 8.";
        if (u.Card.Length > 0 && (!u.Card.All(char.IsAsciiDigit) || u.Card.Length > 10)) return "Card number must be digits only (up to 10).";
        return null;
    }
}
