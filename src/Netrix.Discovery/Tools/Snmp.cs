using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Netrix.Discovery.Tools;

/// <summary>A named starting point for an SNMP walk.</summary>
public sealed record SnmpPreset(string Name, string Oid);

/// <summary>One SNMP value: the OID and a readable value.</summary>
public sealed record SnmpValue(string Oid, string Value);

/// <summary>
/// Minimal SNMP v1 / v2c client (GET and walk) for reading switches, printers, UPS and NVRs.
/// Read-only: it never sends SET.
/// </summary>
public static class Snmp
{
    /// <summary>Handy starting points for field work.</summary>
    public static IReadOnlyList<SnmpPreset> Presets { get; } =
    [
        new("System info (name, model, uptime, location)", "1.3.6.1.2.1.1"),
        new("Interfaces (names)", "1.3.6.1.2.1.2.2.1.2"),
        new("Interfaces (up / down)", "1.3.6.1.2.1.2.2.1.8"),
        new("Interfaces (speed)", "1.3.6.1.2.1.2.2.1.5"),
        new("Printer supplies (names)", "1.3.6.1.2.1.43.11.1.1.6"),
        new("Printer supplies (levels)", "1.3.6.1.2.1.43.11.1.1.9"),
        new("Device serial (printer MIB)", "1.3.6.1.2.1.43.5.1.1.17"),
        new("Everything (slow)", "1.3.6.1"),
    ];

    private static readonly Dictionary<string, string> Names = new()
    {
        ["1.3.6.1.2.1.1.1.0"] = "sysDescr", ["1.3.6.1.2.1.1.2.0"] = "sysObjectID", ["1.3.6.1.2.1.1.3.0"] = "sysUpTime",
        ["1.3.6.1.2.1.1.4.0"] = "sysContact", ["1.3.6.1.2.1.1.5.0"] = "sysName", ["1.3.6.1.2.1.1.6.0"] = "sysLocation",
        ["1.3.6.1.2.1.1.7.0"] = "sysServices",
    };

    /// <summary>A friendly name for well-known OIDs, else the OID itself.</summary>
    public static string Label(string oid) => Names.TryGetValue(oid, out var n) ? n : oid;

    public static async Task<SnmpValue?> GetAsync(IPAddress host, string community, string oid, bool v1 = false, CancellationToken ct = default)
    {
        var result = await RequestAsync(host, community, oid, next: false, v1, ct).ConfigureAwait(false);
        return result is null || result.Value.EndOfView ? null : result.Value.Value;
    }

    /// <summary>GETNEXT walk under <paramref name="root"/>, up to <paramref name="max"/> values.</summary>
    public static async IAsyncEnumerable<SnmpValue> WalkAsync(IPAddress host, string community, string root, bool v1 = false, int max = 2000,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var oid = root.Trim('.');
        // A scalar like 1.3.6.1.2.1.1.5.0 is answered with GET.
        if (oid.EndsWith(".0", StringComparison.Ordinal))
        {
            var one = await GetAsync(host, community, oid, v1, ct).ConfigureAwait(false);
            if (one is not null) yield return one;
            yield break;
        }
        for (var i = 0; i < max; i++)
        {
            var r = await RequestAsync(host, community, oid, next: true, v1, ct).ConfigureAwait(false);
            if (r is null)
            {
                if (i == 0) throw new TimeoutException("No SNMP reply. Check the community name, that SNMP is on, and the version.");
                yield break;
            }
            if (r.Value.EndOfView || !(r.Value.Value.Oid == root.Trim('.') || r.Value.Value.Oid.StartsWith(root.Trim('.') + ".", StringComparison.Ordinal))) yield break;
            yield return r.Value.Value;
            if (r.Value.Value.Oid == oid) yield break; // agent not advancing
            oid = r.Value.Value.Oid;
        }
    }

    private static async Task<(SnmpValue Value, bool EndOfView)?> RequestAsync(IPAddress host, string community, string oid, bool next, bool v1, CancellationToken ct)
    {
        var id = Random.Shared.Next(1, int.MaxValue);
        var packet = BuildRequest(id, community, oid, next, v1);
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await udp.SendAsync(packet, new IPEndPoint(host, 161), ct).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(1500);
            try
            {
                while (true)
                {
                    var reply = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                    var parsed = ParseResponse(reply.Buffer);
                    if (parsed is null || parsed.Value.RequestId != id) continue;
                    if (parsed.Value.ErrorStatus == 2) return (new SnmpValue(oid, ""), true); // noSuchName (v1 end of MIB)
                    return (parsed.Value.Value, parsed.Value.EndOfView);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }
        return null;
    }

    // ---- BER encoding ------------------------------------------------------------------------

    internal static byte[] BuildRequest(int requestId, string community, string oid, bool next, bool v1)
    {
        var varbind = Tlv(0x30, [.. Tlv(0x06, EncodeOid(oid)), .. Tlv(0x05, [])]);
        var pdu = Tlv(next ? (byte)0xA1 : (byte)0xA0,
            [.. Int(requestId), .. Int(0), .. Int(0), .. Tlv(0x30, varbind)]);
        return Tlv(0x30, [.. Int(v1 ? 0 : 1), .. Tlv(0x04, Encoding.ASCII.GetBytes(community)), .. pdu]);
    }

    private static byte[] Int(int value)
    {
        var bytes = Enumerable.Reverse(BitConverter.GetBytes(value)).SkipWhile((b, i) => i < 3 && b == 0).ToArray();
        if ((bytes[0] & 0x80) != 0) bytes = [0, .. bytes];
        return Tlv(0x02, bytes);
    }

    private static byte[] Tlv(byte tag, byte[] value)
    {
        byte[] len = value.Length < 0x80 ? [(byte)value.Length]
            : value.Length < 0x100 ? [0x81, (byte)value.Length]
            : [0x82, (byte)(value.Length >> 8), (byte)value.Length];
        return [tag, .. len, .. value];
    }

    internal static byte[] EncodeOid(string oid)
    {
        var parts = oid.Trim('.').Split('.').Select(uint.Parse).ToArray();
        if (parts.Length < 2) throw new FormatException("An OID needs at least two numbers, e.g. 1.3.6.1.2.1.1.");
        var bytes = new List<byte> { (byte)(parts[0] * 40 + parts[1]) };
        foreach (var p in parts.Skip(2))
        {
            var stack = new Stack<byte>();
            var v = p;
            stack.Push((byte)(v & 0x7F));
            while ((v >>= 7) > 0) stack.Push((byte)(0x80 | (v & 0x7F)));
            bytes.AddRange(stack);
        }
        return [.. bytes];
    }

    internal static string DecodeOid(ReadOnlySpan<byte> b)
    {
        if (b.Length == 0) return "";
        var sb = new StringBuilder($"{b[0] / 40}.{b[0] % 40}");
        ulong v = 0;
        for (var i = 1; i < b.Length; i++)
        {
            v = (v << 7) | (uint)(b[i] & 0x7F);
            if ((b[i] & 0x80) == 0) { sb.Append('.').Append(v); v = 0; }
        }
        return sb.ToString();
    }

    private static (byte Tag, int Start, int Length) Read(ReadOnlySpan<byte> data, int pos)
    {
        var tag = data[pos];
        int len = data[pos + 1], start = pos + 2;
        if ((len & 0x80) != 0)
        {
            var n = len & 0x7F;
            len = 0;
            for (var i = 0; i < n; i++) len = (len << 8) | data[start + i];
            start += n;
        }
        return (tag, start, len);
    }

    internal static (int RequestId, int ErrorStatus, SnmpValue Value, bool EndOfView)? ParseResponse(byte[] data)
    {
        try
        {
            var span = data.AsSpan();
            var msg = Read(span, 0);
            var pos = msg.Start;
            var version = Read(span, pos); pos = version.Start + version.Length;
            var comm = Read(span, pos); pos = comm.Start + comm.Length;
            var pdu = Read(span, pos);
            if (pdu.Tag != 0xA2) return null;
            pos = pdu.Start;
            var rid = Read(span, pos); var requestId = (int)ReadInt(span.Slice(rid.Start, rid.Length)); pos = rid.Start + rid.Length;
            var es = Read(span, pos); var errorStatus = (int)ReadInt(span.Slice(es.Start, es.Length)); pos = es.Start + es.Length;
            var ei = Read(span, pos); pos = ei.Start + ei.Length;
            var list = Read(span, pos);
            var vb = Read(span, list.Start);
            var oidTlv = Read(span, vb.Start);
            var oid = DecodeOid(span.Slice(oidTlv.Start, oidTlv.Length));
            var val = Read(span, oidTlv.Start + oidTlv.Length);
            var raw = span.Slice(val.Start, val.Length);
            var end = val.Tag is 0x80 or 0x81 or 0x82;
            return (requestId, errorStatus, new SnmpValue(oid, FormatValue(val.Tag, raw)), val.Tag == 0x82);
        }
        catch (IndexOutOfRangeException)
        {
            return null;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static long ReadInt(ReadOnlySpan<byte> b)
    {
        long v = (b.Length > 0 && (b[0] & 0x80) != 0) ? -1 : 0;
        foreach (var x in b) v = (v << 8) | x;
        return v;
    }

    private static ulong ReadUInt(ReadOnlySpan<byte> b)
    {
        ulong v = 0;
        foreach (var x in b) v = (v << 8) | x;
        return v;
    }

    private static string FormatValue(byte tag, ReadOnlySpan<byte> raw) => tag switch
    {
        0x02 => ReadInt(raw).ToString(),
        0x04 => Text(raw),
        0x05 => "(null)",
        0x06 => DecodeOid(raw),
        0x40 when raw.Length == 4 => new IPAddress(raw).ToString(),
        0x41 or 0x42 or 0x46 => ReadUInt(raw).ToString(),
        0x43 => Uptime(ReadUInt(raw)),
        0x80 => "(no such object)",
        0x81 => "(no such instance)",
        0x82 => "(end of MIB)",
        _ => Convert.ToHexString(raw),
    };

    private static string Text(ReadOnlySpan<byte> raw)
    {
        // Printable text stays text; MAC addresses and other binary show as hex.
        if (raw.Length == 6 && raw.ToArray().Any(b => b < 0x20 || b > 0x7E)) return string.Join(":", raw.ToArray().Select(b => b.ToString("X2")));
        var s = Encoding.UTF8.GetString(raw).TrimEnd('\0');
        return s.Any(c => char.IsControl(c) && c is not '\r' and not '\n' and not '\t') ? Convert.ToHexString(raw) : s;
    }

    private static string Uptime(ulong ticks)
    {
        var t = TimeSpan.FromMilliseconds(ticks * 10);
        return $"{(int)t.TotalDays}d {t.Hours}h {t.Minutes}m";
    }
}
