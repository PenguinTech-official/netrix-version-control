using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Netrix.Devices.Cameras.Dahua;

/// <summary>Result of a login through the Dahua web page's own JSON-RPC (RPC2) interface.</summary>
public enum RpcLogin { Ok, WrongPassword, Locked, NotSupported }

/// <summary>
/// The JSON-RPC login the Dahua / CP Plus web page itself uses (/RPC2_Login). It keeps working when the
/// CGI API and ONVIF are switched off, which newer firmware does by default, so Netrix uses it to tell
/// "wrong password" apart from "CGI is turned off".
/// </summary>
public static class DahuaRpc
{
    public static async Task<RpcLogin> TryLoginAsync(DeviceEndpoint endpoint, HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        handler ??= new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        };
        using var http = new HttpClient(handler, disposeHandler: true) { BaseAddress = endpoint.BaseUri, Timeout = TimeSpan.FromSeconds(8) };
        try
        {
            // Step 1: ask for the challenge.
            var first = await PostAsync(http, new JsonObject
            {
                ["method"] = "global.login",
                ["params"] = new JsonObject { ["userName"] = endpoint.Username, ["password"] = "", ["clientType"] = "Web3.0" },
                ["id"] = 1,
            }, ct).ConfigureAwait(false);
            if (first?["params"] is not JsonObject p || p["random"]?.GetValue<string>() is not { } random || p["realm"]?.GetValue<string>() is not { } realm)
                return RpcLogin.NotSupported;
            var session = first["session"]?.ToString();
            var encryption = p["encryption"]?.GetValue<string>() ?? "Default";
            if (WouldSendPlainText(endpoint, encryption)) return RpcLogin.NotSupported;

            // Step 2: answer it.
            var second = await PostAsync(http, new JsonObject
            {
                ["method"] = "global.login",
                ["params"] = new JsonObject
                {
                    ["userName"] = endpoint.Username,
                    ["password"] = Answer(endpoint.Username, endpoint.Password, realm, random, encryption),
                    ["clientType"] = "Web3.0",
                    ["authorityType"] = encryption,
                    ["passwordType"] = encryption,
                },
                ["session"] = session is null ? null : JsonNode.Parse(first["session"]!.ToJsonString()),
                ["id"] = 2,
            }, ct).ConfigureAwait(false);

            if (second?["result"]?.GetValueKind() == JsonValueKind.True) return RpcLogin.Ok;
            var code = second?["error"]?["code"]?.GetValue<long>() ?? 0;
            return code is 268632081 or 268632073 ? RpcLogin.Locked : RpcLogin.WrongPassword;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or FormatException)
        {
            return RpcLogin.NotSupported;
        }
    }

    /// <summary>The device asked for the bare password over an unencrypted connection. Real firmware uses a hash; don't give it away.</summary>
    internal static bool WouldSendPlainText(DeviceEndpoint endpoint, string encryption) =>
        !endpoint.UseHttps && encryption.Equals("Basic", StringComparison.OrdinalIgnoreCase);

    /// <summary>The login answer for the "Default" scheme: MD5(user:random:MD5(user:realm:password)), upper-case hex.</summary>
    public static string Answer(string user, string password, string realm, string random, string encryption = "Default")
    {
        static string Md5(string s) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(s)));
        if (encryption.Equals("Basic", StringComparison.OrdinalIgnoreCase))
            return Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}"));
        return Md5($"{user}:{random}:{Md5($"{user}:{realm}:{password}")}");
    }

    private static async Task<JsonNode?> PostAsync(HttpClient http, JsonObject body, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync("/RPC2_Login", body, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }
}
