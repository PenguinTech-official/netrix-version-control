using System.Net.Http.Json;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Netrix.Devices.Cameras.Dahua;

/// <summary>
/// The JSON-RPC interface the Dahua / CP Plus web page uses (/RPC2_Login, /RPC2). Works when the CGI API is
/// switched off. Used for first-time initialisation and for changing the IP of a freshly initialised device.
/// Protocol facts (envelope, login hash, Security.getEncryptInfo + RSA-wrapped AES) follow public
/// descriptions of the web client; the initialisation call itself isn't publicly documented, so
/// <see cref="TryInitialiseAsync"/> checks its own result by logging in afterwards.
/// </summary>
public sealed class DahuaRpcSession : IDisposable
{
    private readonly HttpClient _http;
    private JsonNode? _session;
    private int _id;

    public DahuaRpcSession(DeviceEndpoint endpoint, HttpMessageHandler? handler = null)
    {
        Endpoint = endpoint;
        handler ??= new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        };
        _http = new HttpClient(handler, disposeHandler: true) { BaseAddress = endpoint.BaseUri, Timeout = TimeSpan.FromSeconds(10) };
    }

    public DeviceEndpoint Endpoint { get; }
    public bool IsLoggedIn { get; private set; }

    /// <summary>Logs in with the web page's two-step hash login.</summary>
    public async Task<RpcLogin> LoginAsync(CancellationToken ct = default)
    {
        try
        {
            var first = await PostAsync("/RPC2_Login", "global.login",
                new JsonObject { ["userName"] = Endpoint.Username, ["password"] = "", ["clientType"] = "Web3.0" }, ct).ConfigureAwait(false);
            if (first?["params"] is not JsonObject p || p["random"]?.GetValue<string>() is not { } random || p["realm"]?.GetValue<string>() is not { } realm)
                return RpcLogin.NotSupported;
            _session = first["session"]?.DeepClone();
            var encryption = p["encryption"]?.GetValue<string>() ?? "Default";
            if (DahuaRpc.WouldSendPlainText(Endpoint, encryption)) return RpcLogin.NotSupported;
            var second = await PostAsync("/RPC2_Login", "global.login", new JsonObject
            {
                ["userName"] = Endpoint.Username,
                ["password"] = DahuaRpc.Answer(Endpoint.Username, Endpoint.Password, realm, random, encryption),
                ["clientType"] = "Web3.0",
                ["authorityType"] = encryption,
                ["passwordType"] = encryption,
            }, ct).ConfigureAwait(false);
            if (second?["result"]?.GetValueKind() == JsonValueKind.True)
            {
                IsLoggedIn = true;
                return RpcLogin.Ok;
            }
            var code = second?["error"]?["code"]?.GetValue<long>() ?? 0;
            return code is 268632081 or 268632073 ? RpcLogin.Locked : RpcLogin.WrongPassword;
        }
        catch (Exception ex) when (IsNetwork(ex))
        {
            return RpcLogin.NotSupported;
        }
    }

    /// <summary>Calls a method on /RPC2 after login; returns the reply (null when the device didn't answer usefully).</summary>
    public Task<JsonNode?> CallAsync(string method, JsonNode? @params, CancellationToken ct = default) =>
        PostAsync("/RPC2", method, @params, ct);

    public async Task<JsonObject?> GetConfigAsync(string name, CancellationToken ct = default)
    {
        var reply = await CallAsync("configManager.getConfig", new JsonObject { ["name"] = name }, ct).ConfigureAwait(false);
        return reply?["result"]?.GetValueKind() == JsonValueKind.True ? reply["params"]?["table"] as JsonObject : null;
    }

    public async Task<bool> SetConfigAsync(string name, JsonNode table, CancellationToken ct = default)
    {
        var reply = await CallAsync("configManager.setConfig", new JsonObject { ["name"] = name, ["table"] = table.DeepClone() }, ct).ConfigureAwait(false);
        return reply?["result"]?.GetValueKind() == JsonValueKind.True;
    }

    /// <summary>Gives the device a fixed IP through its Network config (the web page's own way).</summary>
    public async Task<bool> SetStaticIpAsync(string ip, string mask, string? gateway, CancellationToken ct = default)
    {
        var table = await GetConfigAsync("Network", ct).ConfigureAwait(false);
        if (table is null) return false;
        var iface = table["DefaultInterface"]?.GetValue<string>() ?? "eth0";
        if (table[iface] is not JsonObject eth) return false;
        eth["IPAddress"] = ip;
        eth["SubnetMask"] = mask;
        if (!string.IsNullOrWhiteSpace(gateway)) eth["DefaultGateway"] = gateway;
        eth["DhcpEnable"] = false;
        try { return await SetConfigAsync("Network", table, ct).ConfigureAwait(false); }
        catch (Exception ex) when (IsNetwork(ex)) { return true; } // it moved before it could answer
    }

    /// <summary>
    /// Tries the web page's first-time setup: asks for the device's public key, then sends the admin
    /// password AES-encrypted with an RSA-wrapped key. "Done" means logging in with the new password worked.
    /// </summary>
    public static async Task<InitResult> TryInitialiseAsync(DeviceEndpoint endpoint, Func<HttpMessageHandler?>? handlerFactory = null, CancellationToken ct = default)
    {
        var password = endpoint.Password;
        using var rpc = new DahuaRpcSession(endpoint, handlerFactory?.Invoke());
        JsonNode? info;
        try { info = await rpc.PostAsync("/RPC2_Login", "Security.getEncryptInfo", null, ct).ConfigureAwait(false); }
        catch (Exception ex) when (IsNetwork(ex)) { return new(InitOutcome.NoAnswer, "it didn't answer the setup request"); }
        if (info?["params"]?["pub"]?.GetValue<string>() is not { } pub || ParsePublicKey(pub) is not { } key)
            return new(InitOutcome.Refused, "it didn't offer an encryption key for setup");

        var ciphers = (info["params"]?["cipher"] as JsonArray)?.Select(c => c?.ToString() ?? "").ToList() ?? [];
        var cipher = ciphers.FirstOrDefault(c => c == "AES-256") ?? "AES-128";

        // Field names differ between firmware generations: try the known shapes, stop at the first accepted.
        JsonObject[] bodies =
        [
            new() { ["Pwd"] = password, ["PwdManager"] = new JsonObject { ["PwdResetWay"] = 0 } },
            new() { ["Pwd"] = password },
            new() { ["UserName"] = "admin", ["Pwd"] = password },
        ];
        string? lastError = null;
        var accepted = false;
        foreach (var body in bodies)
        {
            JsonNode? reply;
            try { reply = await rpc.PostAsync("/RPC2_Login", "DevInit.account", Encrypt(body, key, cipher), ct).ConfigureAwait(false); }
            catch (Exception ex) when (IsNetwork(ex)) { return new(InitOutcome.Refused, "it stopped answering during setup"); }
            if (reply?["result"]?.GetValueKind() == JsonValueKind.True) { accepted = true; break; }
            lastError = reply?["error"]?["message"]?.ToString() ?? reply?["error"]?["code"]?.ToString();
        }
        // Refused: don't log in to check. On a device that already has a password that would be one more
        // wrong try, and a few of those lock the account.
        if (!accepted)
            return new(InitOutcome.Refused, "it didn't accept Netrix's setup request" + (lastError is { Length: > 0 } ? $" ({lastError})" : ""));

        await Task.Delay(1500, ct).ConfigureAwait(false);
        using var check = new DahuaRpcSession(endpoint, handlerFactory?.Invoke());
        return await check.LoginAsync(ct).ConfigureAwait(false) == RpcLogin.Ok
            ? new(InitOutcome.Done, "initialised")
            : new(InitOutcome.Refused, "it accepted the setup, but the new password doesn't log in");
    }

    /// <summary>
    /// The address the device's web page answers on: HTTP, or HTTPS when it only allows that. Null when neither answers.
    /// Asks for the login challenge only, so no password is tried.
    /// </summary>
    public static async Task<DeviceEndpoint?> FindWebAsync(string host, string password, Func<HttpMessageHandler?>? handlerFactory = null, CancellationToken ct = default)
    {
        foreach (var endpoint in new[] { new DeviceEndpoint(host, "admin", password), new DeviceEndpoint(host, "admin", password, 443, UseHttps: true) })
        {
            using var rpc = new DahuaRpcSession(endpoint, handlerFactory?.Invoke());
            try
            {
                if (await rpc.PostAsync("/RPC2_Login", "global.login",
                        new JsonObject { ["userName"] = "admin", ["password"] = "", ["clientType"] = "Web3.0" }, ct).ConfigureAwait(false) is not null)
                    return endpoint;
            }
            catch (Exception ex) when (IsNetwork(ex)) { }
        }
        return null;
    }

    /// <summary>"N:hex,E:hex" → RSA parameters.</summary>
    internal static RSAParameters? ParsePublicKey(string pub)
    {
        string? n = null, e = null;
        foreach (var part in pub.Split(','))
        {
            var kv = part.Split(':', 2);
            if (kv.Length != 2) continue;
            if (kv[0].Trim().Equals("N", StringComparison.OrdinalIgnoreCase)) n = kv[1].Trim();
            if (kv[0].Trim().Equals("E", StringComparison.OrdinalIgnoreCase)) e = kv[1].Trim();
        }
        if (n is null || e is null) return null;
        try
        {
            return new RSAParameters { Modulus = Unsigned(n), Exponent = Unsigned(e) };
        }
        catch (FormatException) { return null; }

        static byte[] Unsigned(string hex)
        {
            var bytes = Convert.FromHexString(hex.Length % 2 == 1 ? "0" + hex : hex);
            var i = 0;
            while (i < bytes.Length - 1 && bytes[i] == 0) i++;
            return bytes[i..];
        }
    }

    /// <summary>{salt: RSA(key) hex, cipher, content: base64 AES-ECB(zero-padded JSON)} with a fresh digit key.</summary>
    internal static JsonObject Encrypt(JsonNode body, RSAParameters publicKey, string cipher)
    {
        var keyLength = cipher.Contains("256", StringComparison.Ordinal) ? 32 : 16;
        var keyText = string.Concat(Enumerable.Range(0, keyLength).Select(_ => (char)('0' + RandomNumberGenerator.GetInt32(10))));
        var keyBytes = Encoding.ASCII.GetBytes(keyText);
        using var rsa = RSA.Create();
        rsa.ImportParameters(publicKey);
        var salt = Convert.ToHexStringLower(rsa.Encrypt(keyBytes, RSAEncryptionPadding.Pkcs1));
        using var aes = Aes.Create();
        aes.Key = keyBytes;
        var plain = Encoding.UTF8.GetBytes(body.ToJsonString());
        var padded = new byte[(plain.Length / 16 + 1) * 16];
        plain.CopyTo(padded, 0);
        var content = Convert.ToBase64String(aes.EncryptEcb(padded, PaddingMode.None));
        return new JsonObject { ["salt"] = salt, ["cipher"] = cipher, ["content"] = content };
    }

    /// <summary>Reverses <see cref="Encrypt"/> given the AES key (for tests and encrypted replies).</summary>
    internal static string Decrypt(string base64, byte[] key)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        var plain = aes.DecryptEcb(Convert.FromBase64String(base64), PaddingMode.None);
        return Encoding.UTF8.GetString(plain).TrimEnd('\0');
    }

    private async Task<JsonNode?> PostAsync(string path, string method, JsonNode? @params, CancellationToken ct)
    {
        var body = new JsonObject { ["method"] = method, ["params"] = @params?.DeepClone(), ["id"] = ++_id };
        if (_session is not null) body["session"] = _session.DeepClone();
        using var response = await _http.PostAsJsonAsync(path, body, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }

    private static bool IsNetwork(Exception ex) => ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or FormatException;

    public void Dispose() => _http.Dispose();
}

public enum InitOutcome { Done, Refused, NoAnswer }

/// <summary>How <see cref="DahuaRpcSession.TryInitialiseAsync"/> went, with a reason for the log.</summary>
public sealed record InitResult(InitOutcome Outcome, string Detail);
