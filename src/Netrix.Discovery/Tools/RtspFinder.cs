using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Netrix.Discovery.Tools;

/// <summary>A stream URL that answered RTSP DESCRIBE with a video description.</summary>
public sealed record RtspStream(string Url, string Label, string? Codec, string? Resolution);

/// <summary>Why a probe didn't give a stream.</summary>
public enum RtspOutcome { Ok, NotFound, BadLogin, NoRtsp, Other }

/// <summary>
/// Finds a camera's or recorder's RTSP stream address by asking for each brand's usual paths with RTSP DESCRIBE
/// (Basic or Digest login). Only the stream description is read, never video.
/// </summary>
public static partial class RtspFinder
{
    /// <summary>Paths worth trying, brand-specific first. {0} is the channel number.</summary>
    public static IReadOnlyList<(string Path, string Label)> CandidatePaths(string? brand, int channel)
    {
        var b = (brand ?? "").ToUpperInvariant();
        var hik = new (string, string)[]
        {
            ($"/Streaming/Channels/{channel}01", "Main stream (Hikvision / Prama)"),
            ($"/Streaming/Channels/{channel}02", "Sub stream (Hikvision / Prama)"),
        };
        var dahua = new (string, string)[]
        {
            ($"/cam/realmonitor?channel={channel}&subtype=0", "Main stream (Dahua / CP Plus)"),
            ($"/cam/realmonitor?channel={channel}&subtype=1", "Sub stream (Dahua / CP Plus)"),
        };
        var tapo = new (string, string)[] { ("/stream1", "Main stream (Tapo)"), ("/stream2", "Sub stream (Tapo)") };
        var generic = new (string, string)[]
        {
            ("/onvif1", "ONVIF profile 1"), ("/live/ch00_0", "Main stream (generic)"), ($"/h264/ch{channel}/main/av_stream", "Main stream (older Hikvision OEM)"),
            ("/11", "Main stream (generic)"), ("/12", "Sub stream (generic)"),
            ($"/user=admin_password=_channel={channel}_stream=0.sdp", "Main stream (XMeye DVR)"), ("/live.sdp", "Live (generic)"), ("/", "Root"),
        };

        IEnumerable<(string, string)> first =
            b.Contains("HIK") || b.Contains("PRAMA") ? hik
            : b.Contains("DAHUA") || b.Contains("CP PLUS") ? dahua
            : b.Contains("TAPO") || b.Contains("TP-LINK") ? tapo
            : [];
        return [.. first.Concat(hik).Concat(dahua).Concat(tapo).Concat(generic).Distinct()];
    }

    /// <summary>Tries the paths in turn and returns those that work. Stops early after a wrong login.</summary>
    public static async IAsyncEnumerable<(string Path, string Label, RtspOutcome Outcome, RtspStream? Stream)> FindAsync(
        string host, int port, string? user, string? password, string? brand, int channel,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var (path, label) in CandidatePaths(brand, channel))
        {
            var url = $"rtsp://{host}:{port}{path}";
            var (outcome, sdp) = await DescribeAsync(host, port, url, user, password, ct).ConfigureAwait(false);
            yield return (path, label, outcome, outcome == RtspOutcome.Ok ? ParseSdp(url, label, sdp!) : null);
            if (outcome == RtspOutcome.NoRtsp) yield break;
        }
    }

    /// <summary>Sends DESCRIBE, answering one Basic or Digest login challenge.</summary>
    public static async Task<(RtspOutcome Outcome, string? Sdp)> DescribeAsync(string host, int port, string url, string? user, string? password, CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient();
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connect.CancelAfter(2500);
                await client.ConnectAsync(host, port, connect.Token).ConfigureAwait(false);
            }
            var stream = client.GetStream();
            stream.ReadTimeout = 4000;

            var (status, headers, body) = await SendAsync(stream, url, 1, null, ct).ConfigureAwait(false);
            if (status == 401 && !string.IsNullOrEmpty(user))
            {
                var challenge = headers.Where(h => h.Key.Equals("WWW-Authenticate", StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).ToList();
                var auth = BuildAuthorization(challenge, url, user!, password ?? "");
                if (auth is not null) (status, _, body) = await SendAsync(stream, url, 2, auth, ct).ConfigureAwait(false);
            }

            return status switch
            {
                200 when body.Contains("m=video", StringComparison.OrdinalIgnoreCase) => (RtspOutcome.Ok, body),
                200 => (RtspOutcome.NotFound, null),
                401 or 403 => (RtspOutcome.BadLogin, null),
                404 or 400 or 454 or 500 => (RtspOutcome.NotFound, null),
                0 => (RtspOutcome.NoRtsp, null),
                _ => (RtspOutcome.Other, null),
            };
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return (RtspOutcome.NoRtsp, null);
        }
    }

    private static async Task<(int Status, List<KeyValuePair<string, string>> Headers, string Body)> SendAsync(
        NetworkStream stream, string url, int cseq, string? authorization, CancellationToken ct)
    {
        var request = $"DESCRIBE {url} RTSP/1.0\r\nCSeq: {cseq}\r\nAccept: application/sdp\r\nUser-Agent: Netrix\r\n"
                      + (authorization is null ? "" : $"Authorization: {authorization}\r\n") + "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), ct).ConfigureAwait(false);

        var buffer = new List<byte>();
        var chunk = new byte[4096];
        int headerEnd = -1, contentLength = 0;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(4000);
        while (true)
        {
            var n = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false);
            if (n == 0) break;
            buffer.AddRange(chunk.AsSpan(0, n).ToArray());
            var text = Encoding.ASCII.GetString(buffer.ToArray());
            if (headerEnd < 0 && (headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal)) >= 0)
            {
                var m = Regex.Match(text[..headerEnd], @"^Content-Length:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.Multiline);
                contentLength = m.Success ? int.Parse(m.Groups[1].Value) : 0;
            }
            if (headerEnd >= 0 && buffer.Count >= headerEnd + 4 + contentLength) break;
        }

        var all = Encoding.UTF8.GetString(buffer.ToArray());
        var end = all.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var head = end < 0 ? all : all[..end];
        var lines = head.Split("\r\n");
        var status = Regex.Match(lines[0], @"^RTSP/1\.\d\s+(\d{3})") is { Success: true } sm ? int.Parse(sm.Groups[1].Value) : 0;
        var headers = lines.Skip(1).Select(l => l.Split(':', 2)).Where(p => p.Length == 2)
            .Select(p => new KeyValuePair<string, string>(p[0].Trim(), p[1].Trim())).ToList();
        return (status, headers, end < 0 ? "" : all[(end + 4)..]);
    }

    internal static string? BuildAuthorization(IReadOnlyList<string> challenges, string url, string user, string password)
    {
        var digest = challenges.FirstOrDefault(c => c.StartsWith("Digest", StringComparison.OrdinalIgnoreCase));
        if (digest is not null)
        {
            string? P(string name) => Regex.Match(digest, $@"{name}=""?([^"",]*)""?", RegexOptions.IgnoreCase) is { Success: true } m ? m.Groups[1].Value : null;
            var realm = P("realm") ?? "";
            var nonce = P("nonce") ?? "";
            var ha1 = Md5($"{user}:{realm}:{password}");
            var ha2 = Md5($"DESCRIBE:{url}");
            var qop = P("qop");
            if (qop is not null && qop.Split(',').Any(q => q.Trim() == "auth"))
            {
                var cnonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
                var r = Md5($"{ha1}:{nonce}:00000001:{cnonce}:auth:{ha2}");
                return $"Digest username=\"{user}\", realm=\"{realm}\", nonce=\"{nonce}\", uri=\"{url}\", response=\"{r}\", qop=auth, nc=00000001, cnonce=\"{cnonce}\"";
            }
            return $"Digest username=\"{user}\", realm=\"{realm}\", nonce=\"{nonce}\", uri=\"{url}\", response=\"{Md5($"{ha1}:{nonce}:{ha2}")}\"";
        }
        if (challenges.Any(c => c.StartsWith("Basic", StringComparison.OrdinalIgnoreCase)))
            return "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}"));
        return null;
    }

    private static string Md5(string s) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    internal static RtspStream ParseSdp(string url, string label, string sdp)
    {
        var video = sdp.Split('\n').Select(l => l.Trim()).SkipWhile(l => !l.StartsWith("m=video", StringComparison.OrdinalIgnoreCase)).ToList();
        var codec = video.Select(l => Regex.Match(l, @"^a=rtpmap:\d+\s+([A-Za-z0-9\-]+)/")).FirstOrDefault(m => m.Success)?.Groups[1].Value;
        var size = video.Select(l => Regex.Match(l, @"^a=(?:framesize:\d+\s+|x-dimensions:\s*)(\d+)[-,x](\d+)")).FirstOrDefault(m => m.Success);
        return new RtspStream(url, label, codec?.ToUpperInvariant() switch { "H265" => "H.265", "H264" => "H.264", var c => c }, size is null ? null : $"{size.Groups[1].Value}×{size.Groups[2].Value}");
    }
}
