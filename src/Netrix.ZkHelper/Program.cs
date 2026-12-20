using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace Netrix.ZkHelper;

/// <summary>
/// Hosts one zkemkeeper connection. Protocol: one JSON request per stdin line
/// <c>{"id":1,"op":"connect","args":{...}}</c>, one JSON reply per stdout line
/// <c>{"id":1,"ok":true,"result":...}</c> or <c>{"id":1,"ok":false,"error":"...","code":-2}</c>.
/// </summary>
internal static class Program
{
    private const int Machine = 1;
    private static dynamic? _zk;
    private static string? _sdkPath;

    [STAThread]
    private static int Main()
    {
        Console.InputEncoding = new UTF8Encoding(false);
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        string? line;
        while ((line = Console.In.ReadLine()) != null)
        {
            if (line.Length == 0) continue;
            JsonObject reply;
            long id = 0;
            try
            {
                var req = JsonNode.Parse(line)!.AsObject();
                id = req["id"]?.GetValue<long>() ?? 0;
                var op = req["op"]?.GetValue<string>() ?? "";
                var args = req["args"] as JsonObject ?? new JsonObject();
                var result = Dispatch(op, args);
                reply = new JsonObject { ["id"] = id, ["ok"] = true, ["result"] = result };
                if (op == "quit") { stdout.WriteLine(reply.ToJsonString()); return 0; }
            }
            catch (ZkException ex)
            {
                reply = new JsonObject { ["id"] = id, ["ok"] = false, ["error"] = ex.Message, ["code"] = ex.Code };
            }
            catch (Exception ex)
            {
                var inner = ex is System.Reflection.TargetInvocationException { InnerException: { } ie } ? ie : ex;
                reply = new JsonObject { ["id"] = id, ["ok"] = false, ["error"] = inner.GetType().Name + ": " + inner.Message, ["code"] = 0 };
            }
            stdout.WriteLine(reply.ToJsonString());
        }
        return 0;
    }

    private static JsonNode? Dispatch(string op, JsonObject a) => op switch
    {
        "probe" => Probe(),
        "connect" => Connect(a),
        "disconnect" => Disconnect(),
        "info" => Info(),
        "getTime" => GetTime(),
        "setTime" => SetTime(a),
        "users" => Users(a),
        "setUsers" => SetUsers(a),
        "deleteUser" => Check(Zk.SSR_DeleteEnrollData(Machine, Str(a, "id"), 12), "delete the user"),
        "clearAdmins" => Check(Zk.ClearAdministrators(Machine), "clear administrators"),
        "enroll" => Enroll(a),
        "cancel" => Check(Zk.CancelOperation(), "cancel"),
        "logs" => Logs(),
        "clearLogs" => Check(Zk.ClearGLog(Machine), "clear attendance logs"),
        "restart" => Check(Zk.RestartDevice(Machine), "restart"),
        "quit" => null,
        _ => throw new ZkException("Unknown operation: " + op, 0),
    };

    // ---- SDK loading ---------------------------------------------------------------------

    private static dynamic Zk => _zk ?? throw new ZkException("Not connected.", 0);

    private static JsonNode Probe()
    {
        var obj = Create();
        Marshal.ReleaseComObject(obj);
        string? version = null;
        try { version = System.Diagnostics.FileVersionInfo.GetVersionInfo(_sdkPath!).FileVersion?.Replace(", ", "."); } catch { }
        return new JsonObject { ["path"] = _sdkPath, ["version"] = version, ["bits"] = IntPtr.Size * 8 };
    }

    private static object Create()
    {
        var type = Type.GetTypeFromProgID("zkemkeeper.ZKEM", false)
            ?? throw new ZkException("The ZKTeco SDK (zkemkeeper) is not installed.", -9001);
        _sdkPath = FindServerPath(type.GUID);
        // zkemkeeper loads zkemsdk.dll, tcpcomm.dll etc. by name later on: look next to zkemkeeper.dll first.
        if (_sdkPath is not null) SetDllDirectory(Path.GetDirectoryName(_sdkPath));
        try
        {
            return Activator.CreateInstance(type)!;
        }
        catch (COMException ex)
        {
            throw new ZkException($"The ZKTeco SDK is registered but could not start (0x{ex.HResult:X8}). Reinstall it from Netrix.", -9002);
        }
    }

    private static string? FindServerPath(Guid clsid)
    {
        using var key = Registry.ClassesRoot.OpenSubKey($@"CLSID\{{{clsid}}}\InprocServer32");
        return key?.GetValue(null) as string;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string? path);

    // ---- Connection ----------------------------------------------------------------------

    private static JsonNode? Connect(JsonObject a)
    {
        Disconnect();
        dynamic zk = Create();
        var key = a["commKey"]?.GetValue<int>() ?? 0;
        if (key != 0) zk.SetCommPassword(key);
        bool ok = zk.Connect_Net(Str(a, "ip"), a["port"]?.GetValue<int>() ?? 4370);
        if (!ok)
        {
            int code = 0;
            zk.GetLastError(ref code);
            Marshal.ReleaseComObject(zk);
            throw new ZkException("Could not connect.", code);
        }
        _zk = zk;
        return new JsonObject { ["tft"] = TryBool(() => (bool)zk.IsTFTMachine(Machine)) };
    }

    private static JsonNode? Disconnect()
    {
        if (_zk is null) return null;
        try { _zk.Disconnect(); } catch { }
        try { Marshal.ReleaseComObject(_zk); } catch { }
        _zk = null;
        return null;
    }

    // ---- Device information --------------------------------------------------------------

    private static JsonNode Info()
    {
        _ = Zk; // throws when not connected
        var o = new JsonObject
        {
            ["serial"] = OutStr((ref string s) => Zk.GetSerialNumber(Machine, out s)),
            ["productCode"] = OutStr((ref string s) => Zk.GetProductCode(Machine, out s)),
            ["deviceName"] = Option("~DeviceName"),
            ["firmware"] = OutStr((ref string s) => Zk.GetFirmwareVersion(Machine, ref s)),
            ["platform"] = OutStr((ref string s) => Zk.GetPlatform(Machine, ref s)),
            ["mac"] = OutStr((ref string s) => Zk.GetDeviceMAC(Machine, ref s)),
            ["vendor"] = OutStr((ref string s) => Zk.GetVendor(ref s)),
            ["oemVendor"] = Option("~OEMVendor"),
            ["fpVersion"] = Option("~ZKFPVersion"),
            ["faceVersion"] = Option("ZKFaceVersion"),
            ["faceOn"] = Option("FaceFunOn"),
        };
        // GetDeviceStatus: 1 admins, 2 users, 3 fingerprints, 4 passwords, 6 attendance logs,
        // 7 fingerprint capacity, 8 user capacity, 9 log capacity, 21 faces, 22 face capacity.
        var counts = new JsonObject();
        foreach (var (name, n) in new[] { ("admins", 1), ("users", 2), ("fingerprints", 3), ("passwords", 4), ("logs", 6),
                     ("fingerprintCapacity", 7), ("userCapacity", 8), ("logCapacity", 9), ("faces", 21), ("faceCapacity", 22) })
        {
            int v = 0;
            if (TryBool(() => (bool)Zk.GetDeviceStatus(Machine, n, ref v))) counts[name] = v;
        }
        o["counts"] = counts;
        return o;
    }

    private static string? Option(string name)
    {
        try
        {
            string v = "";
            return (bool)Zk.GetSysOption(Machine, name, out v) ? Clean(v) : null;
        }
        catch { return null; }
    }

    private delegate bool StrGetter(ref string value);

    private static string? OutStr(StrGetter get)
    {
        try
        {
            string v = "";
            return get(ref v) ? Clean(v) : null;
        }
        catch { return null; }
    }

    private static bool TryBool(Func<bool> f)
    {
        try { return f(); } catch { return false; }
    }

    // ---- Time ----------------------------------------------------------------------------

    private static JsonNode GetTime()
    {
        int y = 0, mo = 0, d = 0, h = 0, mi = 0, s = 0;
        Check(Zk.GetDeviceTime(Machine, ref y, ref mo, ref d, ref h, ref mi, ref s), "read the clock");
        return new JsonObject { ["time"] = $"{y:0000}-{mo:00}-{d:00}T{h:00}:{mi:00}:{s:00}" };
    }

    private static JsonNode? SetTime(JsonObject a)
    {
        var t = DateTime.Parse(Str(a, "time"), System.Globalization.CultureInfo.InvariantCulture);
        return Check(Zk.SetDeviceTime2(Machine, t.Year, t.Month, t.Day, t.Hour, t.Minute, t.Second), "set the clock");
    }

    // ---- Users ---------------------------------------------------------------------------

    private static JsonNode Users(JsonObject a)
    {
        var withTemplates = a["templates"]?.GetValue<bool>() ?? false;
        var withFaces = a["faces"]?.GetValue<bool>() ?? false;
        var list = new JsonArray();
        Zk.EnableDevice(Machine, false);
        try
        {
            Check(Zk.ReadAllUserID(Machine), "read the user list", allowEmpty: true);
            if (withTemplates) Zk.ReadAllTemplate(Machine);
            var users = new List<JsonObject>();
            while (true)
            {
                string id = "", name = "", pwd = "";
                int priv = 0;
                bool enabled = false;
                if (!(bool)Zk.SSR_GetAllUserInfo(Machine, out id, out name, out pwd, out priv, out enabled)) break;
                string card = "";
                try { Zk.GetStrCardNumber(out card); } catch { card = ""; }
                users.Add(new JsonObject
                {
                    ["id"] = Clean(id), ["name"] = Clean(name), ["password"] = Clean(pwd), ["privilege"] = priv,
                    ["enabled"] = enabled, ["card"] = Clean(card) is "0" ? "" : Clean(card),
                });
            }
            foreach (var u in users)
            {
                var id = u["id"]!.GetValue<string>();
                if (withTemplates)
                {
                    var fingers = new JsonArray();
                    for (var f = 0; f < 10; f++)
                    {
                        int flag = 0, len = 0;
                        string tmp = "";
                        if ((bool)Zk.GetUserTmpExStr(Machine, id, f, out flag, out tmp, out len) && !string.IsNullOrEmpty(tmp))
                            fingers.Add(new JsonObject { ["finger"] = f, ["flag"] = flag, ["data"] = tmp });
                    }
                    u["fingers"] = fingers;
                }
                if (withFaces)
                {
                    string face = "";
                    int len = 0;
                    if (TryBool(() => (bool)Zk.GetUserFaceStr(Machine, id, 50, ref face, ref len)) && !string.IsNullOrEmpty(face))
                    {
                        u["face"] = face;
                        u["faceLength"] = len;
                    }
                }
                list.Add(u);
            }
        }
        finally
        {
            Zk.EnableDevice(Machine, true);
        }
        return list;
    }

    /// <summary>Adds or updates users; templates and faces are optional. Reports per-user problems instead of failing all.</summary>
    private static JsonNode SetUsers(JsonObject a)
    {
        var users = a["users"]!.AsArray();
        var problems = new JsonArray();
        Zk.EnableDevice(Machine, false);
        try
        {
            var batch = users.Count > 1 && TryBool(() => (bool)Zk.BeginBatchUpdate(Machine, 1));
            foreach (var n in users)
            {
                var u = n!.AsObject();
                var id = Str(u, "id");
                Zk.SetStrCardNumber(u["card"]?.GetValue<string>() ?? "");
                if (!(bool)Zk.SSR_SetUserInfo(Machine, id, u["name"]?.GetValue<string>() ?? "", u["password"]?.GetValue<string>() ?? "",
                        u["privilege"]?.GetValue<int>() ?? 0, u["enabled"]?.GetValue<bool>() ?? true))
                {
                    problems.Add(Problem(id, "user", LastError()));
                    continue;
                }
                if (u["fingers"] is JsonArray fingers)
                    foreach (var fn in fingers)
                    {
                        var f = fn!.AsObject();
                        var finger = f["finger"]!.GetValue<int>();
                        if (!(bool)Zk.SetUserTmpExStr(Machine, id, finger, f["flag"]?.GetValue<int>() ?? 1, Str(f, "data")))
                            problems.Add(Problem(id, "finger " + finger, LastError()));
                    }
            }
            if (batch) Check(Zk.BatchUpdate(Machine), "save the users");

            // Faces one by one, after the batch, so a face-format mismatch is reported per user.
            foreach (var n in users)
            {
                var u = n!.AsObject();
                if (u["face"]?.GetValue<string>() is not { Length: > 0 } face) continue;
                var id = Str(u, "id");
                if (!TryBool(() => (bool)Zk.SetUserFaceStr(Machine, id, 50, face, u["faceLength"]?.GetValue<int>() ?? face.Length)))
                    problems.Add(Problem(id, "face", LastError()));
            }
            Zk.RefreshData(Machine);
        }
        finally
        {
            Zk.EnableDevice(Machine, true);
        }
        return new JsonObject { ["problems"] = problems };
    }

    private static JsonObject Problem(string id, string what, int code) =>
        new() { ["id"] = id, ["what"] = what, ["code"] = code };

    private static JsonNode? Enroll(JsonObject a)
    {
        var id = Str(a, "id");
        var finger = a["finger"]?.GetValue<int>() ?? 6;
        try { Zk.CancelOperation(); } catch { }
        try { Zk.SSR_DelUserTmpExt(Machine, id, finger); } catch { }
        Check(Zk.StartEnrollEx(id, finger, 1), "start enrolment");
        try { Zk.StartIdentify(); } catch { }
        return null;
    }

    // ---- Attendance ----------------------------------------------------------------------

    private static JsonNode Logs()
    {
        var list = new JsonArray();
        Zk.EnableDevice(Machine, false);
        try
        {
            if (!(bool)Zk.ReadGeneralLogData(Machine))
            {
                var code = LastError();
                if (code is 0 or -1 or 1) return list; // no records
                throw new ZkException("Could not read attendance logs.", code);
            }
            while (true)
            {
                string id = "";
                int verify = 0, inout = 0, y = 0, mo = 0, d = 0, h = 0, mi = 0, s = 0, work = 0;
                if (!(bool)Zk.SSR_GetGeneralLogData(Machine, out id, out verify, out inout, out y, out mo, out d, out h, out mi, out s, ref work)) break;
                list.Add(new JsonArray(Clean(id), $"{y:0000}-{mo:00}-{d:00}T{h:00}:{mi:00}:{s:00}", verify, inout, work));
            }
        }
        finally
        {
            Zk.EnableDevice(Machine, true);
        }
        return list;
    }

    // ---- Helpers -------------------------------------------------------------------------

    private static JsonNode? Check(object ok, string what, bool allowEmpty = false)
    {
        if (ok is true) return null;
        var code = LastError();
        if (allowEmpty && code is 0 or -1) return null;
        throw new ZkException("The device refused to " + what + ".", code);
    }

    private static int LastError()
    {
        try
        {
            int code = 0;
            Zk.GetLastError(ref code);
            return code;
        }
        catch { return 0; }
    }

    private static string Str(JsonObject o, string name) =>
        o[name]?.GetValue<string>() ?? throw new ZkException($"Missing '{name}'.", 0);

    private static string Clean(string? s)
    {
        if (s is null) return "";
        var nul = s.IndexOf('\0');
        return (nul >= 0 ? s.Substring(0, nul) : s).Trim();
    }
}

internal sealed class ZkException(string message, int code) : Exception(message)
{
    public int Code { get; } = code;
}
