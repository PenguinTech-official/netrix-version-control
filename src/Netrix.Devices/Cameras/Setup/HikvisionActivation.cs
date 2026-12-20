using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Netrix.Devices.Http;

namespace Netrix.Devices.Cameras.Setup;

/// <summary>
/// Activates a new or reset Hikvision / Prama device over ISAPI (what SADP's "Activate" does):
/// the device sends a random string encrypted with our RSA key, and the new admin password is
/// sent AES-encrypted with that string. Talks to whichever device answers at the IP, so callers
/// handle several factory devices sharing one IP one at a time.
/// </summary>
public static class HikvisionActivation
{
    public enum Status { Unknown, NotActivated, Activated }

    /// <summary>Asks the device whether it is activated; no login needed.</summary>
    public static async Task<Status> GetStatusAsync(string host, int port = 80, CancellationToken ct = default)
    {
        using var http = new DeviceHttp(new DeviceEndpoint(host, "", "", port), timeout: TimeSpan.FromSeconds(6));
        try
        {
            return ParseStatus(await http.GetStringAsync("/SDK/activateStatus", ct).ConfigureAwait(false));
        }
        catch (DeviceException)
        {
            return Status.Unknown;
        }
    }

    internal static Status ParseStatus(string xml)
    {
        var value = TryParse(xml)?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Activated")?.Value.Trim();
        return value?.ToLowerInvariant() switch
        {
            "false" => Status.NotActivated,
            "true" => Status.Activated,
            _ => Status.Unknown,
        };
    }

    /// <summary>Sets the admin password on a device that isn't activated yet.</summary>
    public static async Task ActivateAsync(string host, string password, int port = 80, CancellationToken ct = default)
    {
        if (SetupPassword.Problem(password) is { } problem) throw new DeviceException(problem);
        using var http = new DeviceHttp(new DeviceEndpoint(host, "", "", port), timeout: TimeSpan.FromSeconds(15));
        using var rsa = RSA.Create(1024);

        var challenge = new HttpRequestMessage(HttpMethod.Post, "/ISAPI/Security/challenge")
        {
            Content = new StringContent(BuildChallengeBody(rsa), Encoding.UTF8, "application/xml"),
        };
        var reply = await http.SendStringAsync(challenge, ct).ConfigureAwait(false);
        var random = ReadChallenge(reply, rsa);

        var activate = new HttpRequestMessage(HttpMethod.Put, "/ISAPI/System/activate")
        {
            Content = new StringContent(BuildActivateBody(EncryptPassword(random, password)), Encoding.UTF8, "application/xml"),
        };
        var result = await http.SendStringAsync(activate, ct).ConfigureAwait(false);
        if (TryParse(result) is { } doc
            && doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "statusCode")?.Value is { } code && code != "1")
        {
            var sub = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "subStatusCode")?.Value;
            throw new DeviceException(sub switch
            {
                "riskPassword" or "weakPassword" => "The device says the password is too weak. Use a longer one with more kinds of characters.",
                "activated" or "deviceActivated" => "The device is already activated.",
                _ => $"The device refused activation ({sub ?? code}).",
            });
        }
    }

    /// <summary>Our RSA public key: the modulus as hex text, base64-encoded.</summary>
    internal static string BuildChallengeBody(RSA rsa)
    {
        var modulus = rsa.ExportParameters(false).Modulus!;
        var key = Convert.ToBase64String(Encoding.ASCII.GetBytes(Convert.ToHexStringLower(modulus)));
        return $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><PublicKey><key>{key}</key></PublicKey>";
    }

    /// <summary>The device's random string: base64 → hex text → RSA (PKCS#1 v1.5) → hex text.</summary>
    internal static string ReadChallenge(string xml, RSA rsa)
    {
        var key = TryParse(xml)?.Descendants().FirstOrDefault(e => e.Name.LocalName == "key")?.Value.Trim();
        if (string.IsNullOrEmpty(key)) throw new DeviceException("The device didn't send an activation challenge. It may be activated already or too old for this.");
        try
        {
            var cipher = Convert.FromHexString(Encoding.ASCII.GetString(Convert.FromBase64String(key)));
            var random = Encoding.UTF8.GetString(rsa.Decrypt(cipher, RSAEncryptionPadding.Pkcs1)).Trim('\0', ' ');
            if (random.Length < 32 || !random.All(Uri.IsHexDigit)) throw new FormatException();
            return random;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            throw new DeviceException("The device's activation challenge couldn't be read. Use SADP for this one.", ex);
        }
    }

    /// <summary>
    /// AES-ECB with the random string (hex) as key, over the first 16 characters of the random
    /// string followed by the password, zero-padded; sent as hex text, base64-encoded.
    /// </summary>
    internal static string EncryptPassword(string random, string password)
    {
        var keyHex = random.Length is 32 or 48 or 64 ? random : random[..32];
        using var aes = Aes.Create();
        aes.Key = Convert.FromHexString(keyHex);
        var plain = Encoding.ASCII.GetBytes(random[..16] + password);
        Array.Resize(ref plain, (plain.Length + 15) / 16 * 16);
        var cipher = aes.EncryptEcb(plain, PaddingMode.None);
        return Convert.ToBase64String(Encoding.ASCII.GetBytes(Convert.ToHexStringLower(cipher)));
    }

    internal static string BuildActivateBody(string encrypted) =>
        $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><ActivateInfo><password>{encrypted}</password></ActivateInfo>";

    private static XDocument? TryParse(string xml)
    {
        try { return XDocument.Parse(xml); }
        catch (System.Xml.XmlException) { return null; }
    }
}
