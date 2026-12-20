using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Netrix.Devices.Cameras.Onvif;

/// <summary>Builds ONVIF SOAP 1.2 envelopes with a WS-Security UsernameToken (password digest).</summary>
internal static class OnvifSoap
{
    public static readonly XNamespace Env = "http://www.w3.org/2003/05/soap-envelope";
    public static readonly XNamespace Tds = "http://www.onvif.org/ver10/device/wsdl";
    public static readonly XNamespace Trt = "http://www.onvif.org/ver10/media/wsdl";
    public static readonly XNamespace Tt = "http://www.onvif.org/ver10/schema";
    public static readonly XNamespace Tptz = "http://www.onvif.org/ver20/ptz/wsdl";
    public static readonly XNamespace Timg = "http://www.onvif.org/ver20/imaging/wsdl";
    private static readonly XNamespace Wsse = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";
    private static readonly XNamespace Wsu = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd";
    private const string DigestType = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-username-token-profile-1.0#PasswordDigest";
    private const string NonceEncoding = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-soap-message-security-1.0#Base64Binary";

    /// <summary>PasswordDigest = Base64(SHA1(nonce + created + password)).</summary>
    public static string PasswordDigest(byte[] nonce, string created, string password)
    {
        var createdBytes = Encoding.UTF8.GetBytes(created);
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        var all = new byte[nonce.Length + createdBytes.Length + passwordBytes.Length];
        nonce.CopyTo(all, 0);
        createdBytes.CopyTo(all, nonce.Length);
        passwordBytes.CopyTo(all, nonce.Length + createdBytes.Length);
        return Convert.ToBase64String(SHA1.HashData(all));
    }

    /// <param name="deviceUtcNow">The device's idea of UTC now; devices reject tokens far from their own clock.</param>
    public static string Envelope(XElement body, string? username, string? password, DateTime deviceUtcNow)
    {
        var header = new XElement(Env + "Header");
        if (!string.IsNullOrEmpty(username))
        {
            var nonce = RandomNumberGenerator.GetBytes(16);
            var created = deviceUtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            header.Add(new XElement(Wsse + "Security", new XAttribute(Env + "mustUnderstand", "1"),
                new XElement(Wsse + "UsernameToken",
                    new XElement(Wsse + "Username", username),
                    new XElement(Wsse + "Password", new XAttribute("Type", DigestType), PasswordDigest(nonce, created, password ?? "")),
                    new XElement(Wsse + "Nonce", new XAttribute("EncodingType", NonceEncoding), Convert.ToBase64String(nonce)),
                    new XElement(Wsu + "Created", created))));
        }
        var envelope = new XElement(Env + "Envelope",
            new XAttribute(XNamespace.Xmlns + "s", Env.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "tt", Tt.NamespaceName),
            header, new XElement(Env + "Body", body));
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>" + envelope.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>The first element inside the SOAP Body.</summary>
    public static XElement BodyContent(string xml)
    {
        var doc = XDocument.Parse(xml);
        var body = doc.Descendants(Env + "Body").FirstOrDefault()
                   ?? throw new DeviceException("The device's answer wasn't an ONVIF SOAP message.");
        var content = body.Elements().FirstOrDefault() ?? throw new DeviceException("The device sent an empty ONVIF answer.");
        if (content.Name.LocalName == "Fault")
        {
            var reason = content.Descendants().FirstOrDefault(e => e.Name.LocalName == "Text")?.Value ?? "ONVIF fault";
            var subcodes = string.Join(" ", content.Descendants().Where(e => e.Name.LocalName == "Value").Select(e => e.Value));
            throw FaultToException(reason + " " + subcodes);
        }
        return content;
    }

    public static DeviceException FaultToException(string text) =>
        text.Contains("NotAuthorized", StringComparison.OrdinalIgnoreCase) || text.Contains("not authorized", StringComparison.OrdinalIgnoreCase)
            ? new DeviceException("Wrong username or password for ONVIF. Some brands (e.g. Tapo) need a separate camera account made in their app.", isAuthFailure: true)
            : text.Contains("ActionNotSupported", StringComparison.OrdinalIgnoreCase)
                ? new DeviceException("The device doesn't support this ONVIF command.")
                : new DeviceException($"The device refused: {text.Trim()}");

    public static XElement? Child(XElement? e, string localName) =>
        e?.Elements().FirstOrDefault(x => x.Name.LocalName == localName);

    public static XElement? Find(XElement? e, params string[] path)
    {
        var node = e;
        foreach (var name in path)
        {
            node = node?.Descendants().FirstOrDefault(x => x.Name.LocalName == name);
        }
        return node;
    }

    public static string? Text(XElement? e, params string[] path)
    {
        var v = Find(e, path)?.Value.Trim();
        return string.IsNullOrEmpty(v) ? null : v;
    }

    public static int? Int(XElement? e, params string[] path) =>
        int.TryParse(Text(e, path), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
}
