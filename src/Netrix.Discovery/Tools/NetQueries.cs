using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Netrix.Discovery.Tools;

/// <summary>Time server answer.</summary>
public sealed record SntpResult(DateTime ServerTimeUtc, TimeSpan Offset, int Stratum, long RoundTripMs);

/// <summary>Location and owner of a public IP.</summary>
public sealed record IpInfo(string Ip, string? Country, string? Region, string? City, string? Isp, string? Org, string? As, bool Mobile = false);

/// <summary>Small one-shot network queries used by the IP tools.</summary>
public static partial class NetQueries
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };

    // ---- TCP ping ----------------------------------------------------------------------------

    /// <summary>Time to open a TCP connection, or null if refused / timed out. Works where ICMP is blocked.</summary>
    public static async Task<long?> TcpPingAsync(IPAddress host, int port, int timeoutMs = 2000, CancellationToken ct = default)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        var sw = Stopwatch.StartNew();
        try
        {
            await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            return Math.Max(sw.ElapsedMilliseconds, 0);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    // ---- Banner ------------------------------------------------------------------------------

    private static readonly HashSet<int> HttpPorts = [80, 81, 82, 88, 8000, 8008, 8080, 8081, 8088, 8888, 9000, 7547];

    /// <summary>What a service says when you connect: an HTTP server name, an SSH/FTP greeting, etc.</summary>
    public static async Task<string?> GrabBannerAsync(IPAddress host, int port, CancellationToken ct = default)
    {
        if (port is 443 or 8443 or 10443) return null; // TLS: nothing readable without a handshake
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(2500);
            await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            var stream = client.GetStream();
            if (HttpPorts.Contains(port))
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HEAD / HTTP/1.0\r\nHost: {host}\r\n\r\n"), timeout.Token).ConfigureAwait(false);
            else if (port == 554)
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"OPTIONS rtsp://{host}/ RTSP/1.0\r\nCSeq: 1\r\n\r\n"), timeout.Token).ConfigureAwait(false);

            var buffer = new byte[1024];
            var n = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            return n <= 0 ? null : SummariseBanner(Encoding.UTF8.GetString(buffer, 0, n));
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    internal static string? SummariseBanner(string text)
    {
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Count == 0) return null;
        if (lines[0].StartsWith("HTTP/", StringComparison.Ordinal) || lines[0].StartsWith("RTSP/", StringComparison.Ordinal))
        {
            var server = lines.FirstOrDefault(l => l.StartsWith("Server:", StringComparison.OrdinalIgnoreCase));
            return server is null ? lines[0] : $"{lines[0]} · {server[7..].Trim()}";
        }
        var clean = new string(lines[0].Where(c => !char.IsControl(c)).ToArray());
        return clean.Length == 0 ? null : clean.Length > 120 ? clean[..120] + "…" : clean;
    }

    // ---- SNTP --------------------------------------------------------------------------------

    /// <summary>Asks an NTP server for the time (what an NVR's NTP setting would get).</summary>
    public static async Task<SntpResult> SntpAsync(string server, CancellationToken ct = default)
    {
        var ip = await NetTools.ResolveAsync(server, ct).ConfigureAwait(false);
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        var request = new byte[48];
        request[0] = 0x1B; // LI 0, version 3, client mode
        var t0 = DateTime.UtcNow;
        await udp.SendAsync(request, new IPEndPoint(ip, 123), ct).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(3000);
        UdpReceiveResult reply;
        try { reply = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"No answer from {server} on UDP 123."); }
        var t3 = DateTime.UtcNow;
        var d = reply.Buffer;
        if (d.Length < 48) throw new FormatException("That isn't an NTP reply.");
        var t1 = NtpTime(d, 32);
        var t2 = NtpTime(d, 40);
        var offset = TimeSpan.FromTicks(((t1 - t0) + (t2 - t3)).Ticks / 2);
        return new SntpResult(t2, offset, d[1], (long)((t3 - t0) - (t2 - t1)).TotalMilliseconds);
    }

    private static DateTime NtpTime(byte[] d, int i)
    {
        ulong sec = (ulong)d[i] << 24 | (ulong)d[i + 1] << 16 | (ulong)d[i + 2] << 8 | d[i + 3];
        ulong frac = (ulong)d[i + 4] << 24 | (ulong)d[i + 5] << 16 | (ulong)d[i + 6] << 8 | d[i + 7];
        var ms = sec * 1000 + frac * 1000 / 0x100000000UL;
        return new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ms);
    }

    // ---- WHOIS and IP info -------------------------------------------------------------------

    /// <summary>WHOIS for a domain or IP: asks IANA, then follows its referral.</summary>
    public static async Task<string> WhoisAsync(string query, CancellationToken ct = default)
    {
        query = query.Trim();
        var first = await WhoisQueryAsync("whois.iana.org", query, ct).ConfigureAwait(false);
        var refer = Regex.Match(first, @"^(?:refer|whois):\s*(\S+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        return refer.Success ? await WhoisQueryAsync(refer.Groups[1].Value, query, ct).ConfigureAwait(false) : first;
    }

    private static async Task<string> WhoisQueryAsync(string server, string query, CancellationToken ct)
    {
        using var client = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(8000);
        await client.ConnectAsync(server, 43, timeout.Token).ConfigureAwait(false);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(query + "\r\n"), timeout.Token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
    }

    /// <summary>This site's public (internet) IP.</summary>
    public static async Task<string> PublicIpAsync(CancellationToken ct = default) =>
        (await Http.GetStringAsync("https://api.ipify.org", ct).ConfigureAwait(false)).Trim();

    /// <summary>Country, city and ISP of a public IP (ip-api.com).</summary>
    public static async Task<IpInfo> IpInfoAsync(string ip, CancellationToken ct = default)
    {
        var json = await Http.GetStringAsync($"http://ip-api.com/json/{Uri.EscapeDataString(ip.Trim())}?fields=status,message,query,country,regionName,city,isp,org,as,mobile", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        string? S(string n) => r.TryGetProperty(n, out var v) && v.GetString() is { Length: > 0 } s ? s : null;
        if (S("status") != "success") throw new FormatException(S("message") switch { "private range" => "That's a private (LAN) address; it has no public location.", var m => m ?? "No information for that IP." });
        return new IpInfo(S("query") ?? ip, S("country"), S("regionName"), S("city"), S("isp"), S("org"), S("as"),
            r.TryGetProperty("mobile", out var mob) && mob.ValueKind == JsonValueKind.True);
    }

    // ---- Packets -----------------------------------------------------------------------------

    /// <summary>
    /// Turns what was typed into bytes: "hex: 01 02 ff" as hex, otherwise text where \r \n \t \0 and \xNN work.
    /// </summary>
    public static byte[] ParsePayload(string text)
    {
        var t = text ?? "";
        if (t.TrimStart().StartsWith("hex:", StringComparison.OrdinalIgnoreCase))
        {
            var hex = Regex.Replace(t.TrimStart()[4..], @"[^0-9A-Fa-f]", "");
            if (hex.Length % 2 != 0) throw new FormatException("Hex needs pairs of digits, e.g. hex: 01 0a ff.");
            return Convert.FromHexString(hex);
        }
        var bytes = new List<byte>();
        for (var i = 0; i < t.Length; i++)
        {
            if (t[i] == '\\' && i + 1 < t.Length)
            {
                var c = t[i + 1];
                if (c is 'r' or 'n' or 't' or '0' or '\\') { bytes.Add(c switch { 'r' => 13, 'n' => 10, 't' => 9, '0' => 0, _ => (byte)'\\' }); i++; continue; }
                if (c == 'x' && i + 3 < t.Length && byte.TryParse(t.AsSpan(i + 2, 2), System.Globalization.NumberStyles.HexNumber, null, out var b)) { bytes.Add(b); i += 3; continue; }
            }
            bytes.AddRange(Encoding.UTF8.GetBytes(t[i].ToString()));
        }
        return [.. bytes];
    }

    /// <summary>Readable text with a hex dump for anything binary.</summary>
    public static string Describe(ReadOnlySpan<byte> data)
    {
        var printable = data.ToArray().All(b => b is >= 0x20 and < 0x7F or 9 or 10 or 13);
        return printable ? Encoding.ASCII.GetString(data).Replace("\r", "\\r").Replace("\n", "\\n")
            : $"{data.Length} bytes: {Convert.ToHexString(data.Length > 64 ? data[..64] : data)}{(data.Length > 64 ? "…" : "")}";
    }

    /// <summary>Sends a packet and returns the first reply (or null after the wait).</summary>
    public static async Task<byte[]?> SendAsync(IPAddress host, int port, bool udp, byte[] payload, int waitMs = 2000, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(waitMs + (udp ? 0 : 2500));
        try
        {
            if (udp)
            {
                using var client = new UdpClient(AddressFamily.InterNetwork);
                await client.SendAsync(payload, new IPEndPoint(host, port), ct).ConfigureAwait(false);
                return (await client.ReceiveAsync(timeout.Token).ConfigureAwait(false)).Buffer;
            }
            using var tcp = new TcpClient(AddressFamily.InterNetwork);
            await tcp.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            var stream = tcp.GetStream();
            if (payload.Length > 0) await stream.WriteAsync(payload, timeout.Token).ConfigureAwait(false);
            var buffer = new byte[4096];
            var n = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            return n > 0 ? buffer[..n] : [];
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
