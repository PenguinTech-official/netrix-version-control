using System.Net;
using System.Net.Sockets;

namespace Netrix.Discovery.Monitoring;

/// <summary>
/// Parses a pasted list of hosts: one per line (or comma separated), each an IP optionally followed
/// by a name ("192.168.1.64 Gate camera"), a range ("192.168.1.10-40" or "…10-192.168.1.40"),
/// or a CIDR block ("192.168.1.0/24", at most 1024 addresses).
/// </summary>
public static class MonitorTargets
{
    public const int MaxBlock = 1024;

    public static (List<(IPAddress Ip, string? Name)> Hosts, List<string> Errors) Parse(string text)
    {
        var hosts = new List<(IPAddress, string?)>();
        var errors = new List<string>();
        var seen = new HashSet<IPAddress>();
        foreach (var raw in text.Split(['\n', '\r', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = raw.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var token = parts[0];
            var name = parts.Length > 1 ? parts[1] : null;
            var block = Expand(token);
            if (block is null)
            {
                errors.Add(token);
                continue;
            }
            foreach (var ip in block)
                if (seen.Add(ip)) hosts.Add((ip, block.Count == 1 ? name : null));
        }
        return (hosts, errors);
    }

    private static List<IPAddress>? Expand(string token)
    {
        var slash = token.IndexOf('/');
        if (slash > 0)
        {
            if (!TryV4(token[..slash], out var baseIp) || !int.TryParse(token[(slash + 1)..], out var bits) || bits < 22 || bits > 32) return null;
            var mask = bits == 32 ? uint.MaxValue : ~(uint.MaxValue >> bits);
            var network = baseIp & mask;
            var broadcast = network | ~mask;
            if (bits >= 31) return Range(network, broadcast);
            return Range(network + 1, broadcast - 1);
        }
        var dash = token.IndexOf('-');
        if (dash > 0)
        {
            if (!TryV4(token[..dash], out var from)) return null;
            var tail = token[(dash + 1)..];
            uint to;
            if (byte.TryParse(tail, out var last)) to = (from & 0xFFFFFF00) | last;
            else if (!TryV4(tail, out to)) return null;
            if (to < from || to - from >= MaxBlock) return null;
            return Range(from, to);
        }
        return TryV4(token, out var single) ? [ToIp(single)] : null;
    }

    private static List<IPAddress> Range(uint from, uint to)
    {
        var list = new List<IPAddress>((int)(to - from + 1));
        for (var v = from; v <= to; v++)
        {
            list.Add(ToIp(v));
            if (v == uint.MaxValue) break;
        }
        return list;
    }

    private static bool TryV4(string s, out uint value)
    {
        value = 0;
        if (s.Count(c => c == '.') != 3 || !IPAddress.TryParse(s, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        value = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        return true;
    }

    private static IPAddress ToIp(uint v) => new([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);
}
