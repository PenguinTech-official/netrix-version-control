using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Netrix.Devices.Cameras;

namespace Netrix.Devices.Http;

/// <summary>
/// HttpClient set up for embedded devices: Digest or Basic login, self-signed HTTPS accepted
/// (devices on a site LAN almost never have trusted certificates), and errors turned into
/// messages a technician can act on.
/// </summary>
public sealed class DeviceHttp : IDisposable
{
    private readonly HttpClient _client;
    private readonly TimeSpan _defaultTimeout;

    public DeviceHttp(DeviceEndpoint endpoint, HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        Endpoint = endpoint;
        _defaultTimeout = timeout ?? TimeSpan.FromSeconds(15);
        handler ??= CreateHandler(endpoint);
        // Timeouts are applied per request, so long firmware uploads can pass their own.
        _client = new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = endpoint.BaseUri,
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Netrix", "1.0"));
    }

    public DeviceEndpoint Endpoint { get; }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> PlainPasswordHosts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when this device asked for the password unprotected (Basic login without HTTPS), so others on the network could read it.</summary>
    public static bool SentPlainPassword(string host) => PlainPasswordHosts.ContainsKey(host);

    public static HttpMessageHandler CreateHandler(DeviceEndpoint endpoint)
    {
        var credential = new NetworkCredential(endpoint.Username, endpoint.Password);
        var cache = new CredentialCache
        {
            { endpoint.BaseUri, "Digest", credential },
            { endpoint.BaseUri, "Basic", credential },
        };
        return new SocketsHttpHandler
        {
            Credentials = cache,
            PreAuthenticate = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        };
    }

    public Task<string> GetStringAsync(string path, CancellationToken ct = default) =>
        SendStringAsync(new HttpRequestMessage(HttpMethod.Get, path), ct);

    public async Task<byte[]> GetBytesAsync(string path, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await SendAsync(request, ct, timeout).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task<string> SendStringAsync(HttpRequestMessage request, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        using (request)
        {
            using var response = await SendAsync(request, ct, timeout).ConfigureAwait(false);
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Sends and returns a successful response; throws <see cref="DeviceException"/> otherwise.</summary>
    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? _defaultTimeout);
        HttpResponseMessage response;
        try
        {
            response = await _client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new DeviceException($"{Endpoint.Host} didn't answer in time.", ex);
        }
        catch (HttpRequestException ex) when (ex.InnerException is SocketException se)
        {
            throw new DeviceException(se.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => $"{Endpoint.Host} refused the connection on port {Endpoint.HttpPort}. Check the port or try HTTPS.",
                SocketError.HostUnreachable or SocketError.NetworkUnreachable =>
                    $"Can't reach {Endpoint.Host}. It may be on another IP series — add a temporary IP in the scanner.",
                SocketError.TimedOut => $"{Endpoint.Host} didn't answer in time.",
                _ => $"Couldn't connect to {Endpoint.Host}: {se.Message}",
            }, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new DeviceException($"Couldn't talk to {Endpoint.Host}: {ex.Message}", ex);
        }

        if (!Endpoint.UseHttps && response.RequestMessage?.Headers.Authorization?.Scheme == "Basic") PlainPasswordHosts.TryAdd(Endpoint.Host, 0);
        if (response.IsSuccessStatusCode) return response;

        var body = await SafeReadAsync(response, ct).ConfigureAwait(false);
        var status = response.StatusCode;
        response.Dispose();
        throw status switch
        {
            HttpStatusCode.Unauthorized => new DeviceException(
                "Wrong username or password. Careful: Hikvision and Dahua lock the account after a few wrong tries.", isAuthFailure: true),
            HttpStatusCode.Forbidden => new DeviceException(
                ForbiddenMessage(body), isAuthFailure: true),
            HttpStatusCode.NotFound => new DeviceException("The device doesn't support this (not found). Its firmware may be too old or too new.", httpStatus: 404),
            _ => new DeviceException($"The device answered {(int)status} {status}{(string.IsNullOrWhiteSpace(body) ? "" : ": " + Trim(body))}", httpStatus: (int)status),
        };
    }

    private static string ForbiddenMessage(string body) =>
        body.Contains("lock", StringComparison.OrdinalIgnoreCase) || body.Contains("illegal", StringComparison.OrdinalIgnoreCase)
            ? "The account is locked after too many wrong passwords. Wait about 30 minutes or reboot the device."
            : "This user isn't allowed to do that. Log in with the admin account.";

    private static async Task<string> SafeReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try { return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false); }
        catch (HttpRequestException) { return ""; }
    }

    internal static string Trim(string body)
    {
        var text = System.Text.RegularExpressions.Regex.Replace(body, "<[^>]+>", " ");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length > 200 ? text[..200] + "…" : text;
    }

    public void Dispose() => _client.Dispose();
}
