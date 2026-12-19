using System.Globalization;

namespace Netrix.Core.Networking;

/// <summary>Parses MAC addresses in any common notation and prints them as AA:BB:CC:DD:EE:FF.</summary>
public static class MacAddressFormat
{
    /// <summary>
    /// Accepts "aa-bb-cc-dd-ee-ff", "aa:bb:...", "aabb.ccdd.eeff" (Cisco) or "aabbccddeeff".
    /// Returns null when the text is not a 48-bit MAC.
    /// </summary>
    public static string? Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        Span<char> hex = stackalloc char[12];
        var count = 0;
        foreach (var c in text.Trim())
        {
            if (c is ':' or '-' or '.' or ' ')
                continue;
            if (!char.IsAsciiHexDigit(c) || count == 12)
                return null;
            hex[count++] = char.ToUpperInvariant(c);
        }

        if (count != 12)
            return null;

        return string.Create(17, hex.ToArray(), static (dest, src) =>
        {
            for (int i = 0, d = 0; i < 12; i += 2)
            {
                if (i > 0) dest[d++] = ':';
                dest[d++] = src[i];
                dest[d++] = src[i + 1];
            }
        });
    }

    /// <summary>The OUI (first three bytes), e.g. "BC:AD:28", used for vendor lookup.</summary>
    public static string? Oui(string? text) => Normalize(text)?[..8];

    /// <summary>True when the address is locally administered (randomised/virtual), so OUI lookup is meaningless.</summary>
    public static bool IsLocallyAdministered(string? text)
    {
        var mac = Normalize(text);
        if (mac is null) return false;
        var first = byte.Parse(mac.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return (first & 0x02) != 0;
    }
}
