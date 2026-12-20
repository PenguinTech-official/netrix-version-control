using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Netrix.Devices.Tuya;

/// <summary>A device from the Tuya cloud with the local key Netrix needs for LAN control.</summary>
public sealed record TuyaCloudDevice(string Id, string Name, string LocalKey, string? Product, string? Category, string? Ip, string? Mac,
    string? GatewayId, string? NodeId, bool IsSubDevice, string? Version);

/// <summary>
/// Reads local keys from a Tuya IoT Platform cloud project (iot.tuya.com) that has the Smart Life / Tuya Smart app account linked.
/// Read only: Netrix never changes anything in the cloud.
/// </summary>
public sealed class TuyaCloud(string host, string accessId, string accessSecret, HttpClient? http = null)
{
    public static IReadOnlyList<(string Code, string Name, string Host)> Regions { get; } =
    [
        ("in", "India", "openapi.tuyain.com"),
        ("eu", "Central Europe", "openapi.tuyaeu.com"),
        ("we", "Western Europe", "openapi-weaz.tuyaeu.com"),
        ("us", "Western America", "openapi.tuyaus.com"),
        ("ue", "Eastern America", "openapi-ueaz.tuyaus.com"),
        ("cn", "China", "openapi.tuyacn.com"),
        ("sg", "Singapore", "openapi-sg.iotbing.com"),
    ];

    private readonly HttpClient _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
    private string? _token;

    public async Task<IReadOnlyList<TuyaCloudDevice>> GetDevicesAsync(CancellationToken ct = default)
    {
        await TokenAsync(ct).ConfigureAwait(false);
        var users = new HashSet<string>();
        var devices = new Dictionary<string, TuyaCloudDevice>();
        string? lastRow = null;
        for (var page = 0; page < 40; page++)
        {
            var query = "size=50" + (lastRow is null ? "" : "&last_row_key=" + Uri.EscapeDataString(lastRow));
            var result = await GetAsync("/v1.0/iot-01/associated-users/devices", query, ct).ConfigureAwait(false);
            foreach (var d in Items(result, "devices")) Add(d);
            foreach (var d in Items(result, "devices")) if (d?["uid"]?.ToString() is { Length: > 0 } uid) users.Add(uid);
            lastRow = result?["last_row_key"]?.ToString();
            if (result?["has_more"]?.GetValue<bool>() != true || string.IsNullOrEmpty(lastRow)) break;
        }
        // The newer listing fills in gateway and Zigbee node ids.
        foreach (var uid in users)
        {
            try
            {
                var result = await GetAsync("/v1.3/iot-03/devices", $"page_size=75&source_id={Uri.EscapeDataString(uid)}&source_type=tuyaUser", ct).ConfigureAwait(false);
                foreach (var d in Items(result, "list")) Add(d);
            }
            catch (TuyaException)
            {
                // Older projects lack this API; the first listing is enough for Wi-Fi devices.
            }
        }
        return devices.Values.OrderBy(d => d.GatewayId is null ? 0 : 1).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();

        void Add(JsonNode? d)
        {
            var id = d?["id"]?.ToString();
            if (string.IsNullOrEmpty(id)) return;
            devices.TryGetValue(id, out var old);
            string? S(string key) => d?[key]?.ToString() is { Length: > 0 } v ? v : null;
            var gateway = S("gateway_id") ?? old?.GatewayId;
            devices[id] = new TuyaCloudDevice(id, S("name") ?? old?.Name ?? id, S("local_key") ?? old?.LocalKey ?? "",
                S("product_name") ?? old?.Product, S("category") ?? old?.Category, S("ip") ?? old?.Ip, S("mac") ?? old?.Mac,
                gateway == id ? null : gateway, S("node_id") ?? old?.NodeId,
                d?["sub"]?.GetValueKind() == System.Text.Json.JsonValueKind.True || old?.IsSubDevice == true || (gateway is not null && gateway != id),
                S("version") ?? old?.Version);
        }
    }

    private static IEnumerable<JsonNode?> Items(JsonNode? result, string name) =>
        result switch
        {
            JsonArray a => a,
            JsonObject o when o[name] is JsonArray a => a,
            _ => [],
        };

    private async Task TokenAsync(CancellationToken ct)
    {
        _token = null;
        var result = await GetAsync("/v1.0/token", "grant_type=1", ct).ConfigureAwait(false);
        _token = result?["access_token"]?.ToString() ?? throw new TuyaException("The Tuya cloud didn't return a token.");
    }

    private async Task<JsonNode?> GetAsync(string path, string query, CancellationToken ct)
    {
        var sortedQuery = string.Join('&', query.Split('&', StringSplitOptions.RemoveEmptyEntries).OrderBy(p => p, StringComparer.Ordinal));
        var url = path + (sortedQuery.Length > 0 ? "?" + sortedQuery : "");
        var t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{host}{url}");
        request.Headers.Add("client_id", accessId);
        request.Headers.Add("t", t);
        request.Headers.Add("sign_method", "HMAC-SHA256");
        request.Headers.Add("sign", Sign(accessId, accessSecret, _token, t, "GET", "", url));
        if (_token is not null) request.Headers.Add("access_token", _token);
        HttpResponseMessage response;
        try { response = await _http.SendAsync(request, ct).ConfigureAwait(false); }
        catch (HttpRequestException ex) { throw new TuyaException($"Couldn't reach the Tuya cloud ({host}). Check the internet connection and region.", ex); }
        using (response)
        {
            var node = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (node?["success"]?.GetValue<bool>() == true) return node["result"];
            var code = node?["code"]?.ToString();
            var msg = node?["msg"]?.ToString();
            throw new TuyaException(code switch
            {
                "1004" => "The Tuya cloud rejected the signature: check the Access ID and Access Secret.",
                "1106" or "1100" => $"Tuya cloud: {msg}. Link your Smart Life / Tuya Smart app account to the cloud project (Devices → Link App Account).",
                "2406" or "28841105" => "This cloud project can't see your devices. Check the data-centre region and that the app account is linked.",
                "28841002" or "1010" => $"Tuya cloud: {msg}. The project's free API subscription may have expired; renew it on iot.tuya.com.",
                _ => $"Tuya cloud error {code}: {msg}",
            });
        }
    }

    /// <summary>Tuya's request signature: HMAC-SHA256(secret, clientId + token + t + stringToSign), upper-case hex.</summary>
    internal static string Sign(string clientId, string secret, string? token, string t, string method, string body, string urlWithSortedQuery)
    {
        var contentHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        var stringToSign = $"{method}\n{contentHash}\n\n{urlWithSortedQuery}";
        var message = clientId + (token ?? "") + t + stringToSign;
        return Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(message)));
    }
}
