using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Netrix.Devices.Cameras;

namespace Netrix.Devices.Cameras.Hikvision;

/// <summary>
/// Namespace-agnostic helpers for ISAPI XML. Hikvision uses ver10 or ver20 namespaces depending on
/// firmware, so elements are matched by local name, and new elements take the document's namespace.
/// </summary>
internal static class IsapiXml
{
    public static XDocument Parse(string xml)
    {
        try
        {
            return XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException ex)
        {
            throw new DeviceException("The device sent something that isn't ISAPI XML. It may not be a Hikvision/Prama device.", ex);
        }
    }

    /// <summary>First element along a path of local names, e.g. ("DefaultGateway", "ipAddress").</summary>
    public static XElement? Find(XContainer root, params string[] path)
    {
        XContainer? current = root is XDocument d ? d.Root : root;
        if (current is null) return null;
        // The first step may be the root itself or anywhere below it.
        var first = current is XElement e && e.Name.LocalName == path[0]
            ? e
            : current.Descendants().FirstOrDefault(x => x.Name.LocalName == path[0]);
        var node = first;
        for (var i = 1; node is not null && i < path.Length; i++)
            node = node.Elements().FirstOrDefault(x => x.Name.LocalName == path[i]);
        return node;
    }

    public static string? Value(XContainer root, params string[] path)
    {
        var v = Find(root, path)?.Value.Trim();
        return string.IsNullOrEmpty(v) ? null : v;
    }

    public static int? Int(XContainer root, params string[] path) =>
        int.TryParse(Value(root, path), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    public static long? Long(XContainer root, params string[] path) =>
        long.TryParse(Value(root, path), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    public static bool? Bool(XContainer root, params string[] path) =>
        Value(root, path) is { } v ? v.Equals("true", StringComparison.OrdinalIgnoreCase) : null;

    /// <summary>Sets an element's value, creating missing elements along the path under <paramref name="parent"/>.</summary>
    public static void Set(XElement parent, string value, params string[] path)
    {
        var node = parent;
        foreach (var name in path)
        {
            var next = node.Elements().FirstOrDefault(x => x.Name.LocalName == name);
            if (next is null)
            {
                next = new XElement(node.Name.Namespace + name);
                node.Add(next);
            }
            node = next;
        }
        node.Value = value;
    }

    public static IEnumerable<XElement> All(XContainer root, string localName) =>
        root.Descendants().Where(x => x.Name.LocalName == localName);

    /// <summary>The "opt" attribute list of a capabilities element, e.g. opt="H.264,H.265".</summary>
    public static IReadOnlyList<string> Options(XContainer? root, params string[] path)
    {
        if (root is null) return [];
        var opt = Find(root, path)?.Attribute("opt")?.Value;
        return string.IsNullOrWhiteSpace(opt) ? [] : opt.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static string Serialize(XDocument doc)
    {
        var declaration = doc.Declaration ?? new XDeclaration("1.0", "UTF-8", null);
        return declaration + doc.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Throws when an ISAPI ResponseStatus reports failure. statusCode 1 = OK, 7 = reboot required.</summary>
    public static void EnsureOk(string responseXml)
    {
        if (string.IsNullOrWhiteSpace(responseXml) || !responseXml.Contains("ResponseStatus", StringComparison.Ordinal)) return;
        var doc = Parse(responseXml);
        var code = Int(doc, "ResponseStatus", "statusCode");
        if (code is null or 1 or 7) return;
        var text = Value(doc, "ResponseStatus", "subStatusCode") ?? Value(doc, "ResponseStatus", "statusString") ?? "error";
        throw new DeviceException(Friendly(text));
    }

    public static bool RebootRequired(string responseXml) =>
        responseXml.Contains("<statusCode>7</statusCode>", StringComparison.Ordinal);

    private static string Friendly(string sub) => sub switch
    {
        "badXmlContent" or "badXmlFormat" => "The device rejected the settings (bad format). Its firmware may expect different values.",
        "invalidOperation" or "notSupport" => "The device doesn't support this change.",
        "badParameters" or "badParameter" => "The device rejected one of the values. Check the numbers are within its limits.",
        "deviceBusy" => "The device is busy. Try again in a moment.",
        "upgrading" => "The device is already upgrading.",
        "lowPrivilege" => "This user isn't allowed to do that. Log in with the admin account.",
        "IPAddrConflict" or "ipAddrConflict" => "That IP is already used by another device.",
        _ => $"The device refused: {sub}.",
    };
}
