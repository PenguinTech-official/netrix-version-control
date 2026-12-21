using System.Net;

namespace Netrix.Core.Networking;

/// <summary>
/// The "IP" field of a saved password, read as the devices it covers. Accepts, separated by commas,
/// semicolons or spaces: one IP or web address (http://192.168.1.64:8080/), a last-number range
/// (192.168.1.200-210), a full range (192.168.1.200-192.168.2.10), a subnet (192.168.1.0/24) or a
/// wildcard (192.168.1.*).
/// </summary>
public static class IpPattern
{
    /// <summary>How many addresses the pattern covers when it covers <paramref name="host"/>, else null.
    /// Smaller is more specific, so a password saved for one NVR wins over one for the whole subnet.</summary>
    public static long? Match(string? pattern, string host)
    {
        if (string.IsNullOrWhiteSpace(pattern) || !IPAddress.TryParse(host.Trim(), out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return null;
        var value = Ipv4Subnet.ToUInt32(ip);
        long? best = null;
        foreach (var (first, last) in Ranges(pattern))
            if (value >= first && value <= last)
                best = Math.Min(best ?? long.MaxValue, (long)last - first + 1);
        return best;
    }

    public static bool Covers(string? pattern, string host) => Match(pattern, host) is not null;

    /// <summary>The address ranges a pattern names; parts that aren't addresses (a hostname, a cloud URL) are skipped.</summary>
    public static IEnumerable<(uint First, uint Last)> Ranges(string pattern)
    {
        foreach (var raw in pattern.Split([',', ';', ' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            var part = StripUrl(raw);
            if (TryRange(part, out var range)) yield return range;
        }
    }

    private static string StripUrl(string s)
    {
        var i = s.IndexOf("://", StringComparison.Ordinal);
        if (i >= 0) s = s[(i + 3)..];
        var slash = s.IndexOf('/');
        // Keep "/24" on a subnet, drop a URL path.
        if (slash >= 0 && !(int.TryParse(s[(slash + 1)..], out var bits) && bits is >= 0 and <= 32)) s = s[..slash];
        var colon = s.IndexOf(':');
        if (colon >= 0) s = s[..colon];
        return s.Trim();
    }

    private static bool TryRange(string s, out (uint, uint) range)
    {
        range = default;
        if (s.Contains('*'))
        {
            var octets = s.Split('.');
            if (octets.Length != 4) return false;
            uint lo = 0, hi = 0;
            foreach (var o in octets)
            {
                if (o == "*") { lo = lo << 8; hi = (hi << 8) | 0xFF; continue; }
                if (!byte.TryParse(o, out var b)) return false;
                lo = (lo << 8) | b;
                hi = (hi << 8) | b;
            }
            range = (lo, hi);
            return true;
        }
        if (s.Contains('/'))
        {
            if (!Ipv4Subnet.TryParse(s, out var subnet)) return false;
            range = (subnet.Value.Network, subnet.Value.Broadcast);
            return true;
        }
        var dash = s.IndexOf('-');
        if (dash > 0)
        {
            if (!TryIp(s[..dash], out var first)) return false;
            var tail = s[(dash + 1)..].Trim();
            uint last;
            if (TryIp(tail, out var full)) last = full;
            else if (byte.TryParse(tail, out var lastOctet)) last = (first & 0xFFFFFF00) | lastOctet;
            else return false;
            if (last < first) return false;
            range = (first, last);
            return true;
        }
        if (!TryIp(s, out var single)) return false;
        range = (single, single);
        return true;
    }

    private static bool TryIp(string s, out uint value)
    {
        value = 0;
        s = s.Trim();
        if (s.Count(c => c == '.') != 3 || !IPAddress.TryParse(s, out var ip)) return false;
        value = Ipv4Subnet.ToUInt32(ip);
        return true;
    }
}
