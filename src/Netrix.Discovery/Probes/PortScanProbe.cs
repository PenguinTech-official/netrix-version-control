using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Netrix.Discovery.Model;

namespace Netrix.Discovery.Probes;

/// <summary>
/// Second stage: checks the fingerprint ports on every device found so far and
/// reads the web page banner (Server header, page title, login realm). Sends no credentials.
/// </summary>
public sealed partial class PortScanProbe : IScanProbe
{
    private static readonly int[] WebPorts = [80, 8080, 443, 8443, 10443, 8000];
    private static readonly HashSet<int> TlsPorts = [443, 8443, 10443];

    public string Name => "Port & web fingerprint";

    public async Task RunAsync(ScanContext context, CancellationToken ct)
    {
        var targets = context.Devices.Select(d => d.Ip).Distinct().ToList();
        if (targets.Count == 0) return;

        context.Status($"Checking ports on {targets.Count} devices…");
        var timeout = context.Options.PortTimeout;
        using var gate = new SemaphoreSlim(256);
        var open = new ConcurrentDictionary<IPAddress, ConcurrentBag<int>>();

        var jobs = from ip in targets from port in FingerprintPorts.All select (ip, port);
        try
        {
            await Task.WhenAll(jobs.Select(async job =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (await IsOpenAsync(job.ip, job.port, timeout, ct).ConfigureAwait(false))
                        open.GetOrAdd(job.ip, _ => []).Add(job.port);
                }
                finally
                {
                    gate.Release();
                }
            })).ConfigureAwait(false);
        }
        finally
        {
            // Also when the scan is stopped: what was found so far still counts.
            foreach (var (ip, ports) in open)
                context.Report(new Observation(ip, DiscoverySource.PortScan) { OpenPorts = ports.Distinct().Order().ToList() });
        }

        context.Status("Reading web banners…");
        using var http = CreateHttpClient();
        await Task.WhenAll(open.Select(async kv =>
        {
            var port = WebPorts.FirstOrDefault(kv.Value.Contains);
            if (port == 0) return;
            var obs = await ReadBannerAsync(http, kv.Key, port, ct).ConfigureAwait(false);
            if (obs is not null) context.Report(obs);
        })).ConfigureAwait(false);
    }

    private static async Task<bool> IsOpenAsync(IPAddress ip, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(ip, port), cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            // Devices on a LAN almost always use self-signed certificates. We only read the
            // public login page here and never send credentials, so accept any certificate.
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 3,
            ConnectTimeout = TimeSpan.FromSeconds(2),
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
    }

    private static async Task<Observation?> ReadBannerAsync(HttpClient http, IPAddress ip, int port, CancellationToken ct)
    {
        var scheme = TlsPorts.Contains(port) ? "https" : "http";
        try
        {
            using var response = await http.GetAsync($"{scheme}://{ip}:{port}/", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var server = response.Headers.Server.ToString();
            var realm = response.Headers.WwwAuthenticate.Select(h => h.Parameter).FirstOrDefault(p => p is not null);
            string? title = null;
            if (response.Content.Headers.ContentType?.MediaType?.Contains("html") == true)
            {
                var body = await ReadPrefixAsync(response, 32 * 1024, ct).ConfigureAwait(false);
                title = ParseTitle(body);
            }

            return new Observation(ip, DiscoverySource.Http)
            {
                HttpServer = string.IsNullOrWhiteSpace(server) ? null : server,
                HttpTitle = title,
                HttpRealm = ParseRealm(realm),
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return null;
        }
    }

    private static async Task<string> ReadPrefixAsync(HttpResponseMessage response, int max, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[max];
        var total = 0;
        int read;
        while (total < max && (read = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false)) > 0)
            total += read;
        return System.Text.Encoding.UTF8.GetString(buffer, 0, total);
    }

    internal static string? ParseTitle(string html)
    {
        var m = TitleRegex().Match(html);
        if (!m.Success) return null;
        var title = WebUtilityDecode(m.Groups[1].Value).Trim();
        return title.Length == 0 ? null : title.Length > 120 ? title[..120] : title;
    }

    internal static string? ParseRealm(string? parameter)
    {
        if (parameter is null) return null;
        var m = RealmRegex().Match(parameter);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string WebUtilityDecode(string s) => WebUtility.HtmlDecode(Regex.Replace(s, @"\s+", " "));

    [GeneratedRegex(@"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TitleRegex();

    [GeneratedRegex("realm=\"([^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex RealmRegex();
}
