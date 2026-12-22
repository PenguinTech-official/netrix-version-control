using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;

namespace Netrix.Core.Networking;

/// <summary>An IPv4 network in CIDR form, e.g. 192.168.1.0/24.</summary>
public readonly record struct Ipv4Subnet
{
    public uint Network { get; }
    public int PrefixLength { get; }

    public Ipv4Subnet(IPAddress address, int prefixLength)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("Only IPv4 addresses are supported.", nameof(address));
        if (prefixLength is < 0 or > 32)
            throw new ArgumentOutOfRangeException(nameof(prefixLength));

        PrefixLength = prefixLength;
        Network = ToUInt32(address) & MaskFor(prefixLength);
    }

    public uint Mask => MaskFor(PrefixLength);
    public uint Broadcast => Network | ~Mask;
    public IPAddress NetworkAddress => FromUInt32(Network);
    public IPAddress BroadcastAddress => FromUInt32(Broadcast);
    public IPAddress SubnetMask => FromUInt32(Mask);

    /// <summary>Number of usable host addresses (/31 and /32 count every address).</summary>
    public long UsableHostCount => PrefixLength switch
    {
        32 => 1,
        31 => 2,
        _ => (1L << (32 - PrefixLength)) - 2,
    };

    public bool Contains(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork && (ToUInt32(address) & Mask) == Network;

    /// <summary>Every usable host address, in order. Excludes network and broadcast for /30 and larger.</summary>
    public IEnumerable<IPAddress> Hosts()
    {
        if (PrefixLength >= 31)
        {
            for (var a = (ulong)Network; a <= Broadcast; a++)
                yield return FromUInt32((uint)a);
            yield break;
        }

        for (var a = Network + 1; a < Broadcast; a++)
            yield return FromUInt32(a);
    }

    /// <summary>Parses "192.168.1.0/24", or "192.168.1.5 255.255.255.0".</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out Ipv4Subnet? subnet)
    {
        subnet = null;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var parts = text.Trim().Split(['/', ' '], 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !TryParseIpv4(parts[0], out var address))
            return false;

        int prefix;
        if (int.TryParse(parts[1], out var p) && !parts[1].Contains('.'))
        {
            if (p is < 0 or > 32) return false;
            prefix = p;
        }
        else if (TryParseIpv4(parts[1], out var mask) && TryMaskToPrefix(mask, out var mp))
        {
            prefix = mp;
        }
        else
        {
            return false;
        }

        subnet = new Ipv4Subnet(address, prefix);
        return true;
    }

    public static Ipv4Subnet Parse(string text) =>
        TryParse(text, out var s) ? s.Value : throw new FormatException($"'{text}' is not an IPv4 subnet.");

    public override string ToString() => $"{NetworkAddress}/{PrefixLength}";

    /// <summary>Order for a saved device address: by IPv4 value, with host names, IPv6 and empty ones last.</summary>
    public static uint SortKey(string? address) =>
        IPAddress.TryParse(address, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? ToUInt32(ip) : uint.MaxValue;

    public static uint ToUInt32(IPAddress address)
    {
        Span<byte> b = stackalloc byte[4];
        address.TryWriteBytes(b, out _);
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    public static IPAddress FromUInt32(uint value) =>
        new([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);

    /// <summary>Prefix length of a dotted mask (255.255.255.0 gives 24); counts the leading one bits.</summary>
    public static int PrefixFromMask(IPAddress mask)
    {
        var v = ToUInt32(mask);
        var n = 0;
        while (n < 32 && (v & (0x80000000u >> n)) != 0) n++;
        return n;
    }

    private static uint MaskFor(int prefix) => prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);

    private static bool TryParseIpv4(string text, [NotNullWhen(true)] out IPAddress? address)
    {
        // IPAddress.TryParse accepts shorthand like "10.1" — require four dotted parts.
        address = null;
        return text.Count(c => c == '.') == 3
            && IPAddress.TryParse(text, out address)
            && address.AddressFamily == AddressFamily.InterNetwork;
    }

    private static bool TryMaskToPrefix(IPAddress mask, out int prefix)
    {
        var m = ToUInt32(mask);
        prefix = System.Numerics.BitOperations.PopCount(m);
        return m == MaskFor(prefix); // must be contiguous ones
    }
}
