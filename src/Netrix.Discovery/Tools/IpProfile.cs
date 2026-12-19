using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using Netrix.Core.Networking;

namespace Netrix.Discovery.Tools;

/// <summary>
/// A saved laptop IP setting ("Camera defaults 192.168.1.x", "Site X"), applied to an adapter in one click.
/// Addresses are kept as strings so the profile serialises cleanly to settings.json.
/// </summary>
public sealed class IpProfile
{
    public string Name { get; set; } = "";
    public bool UseDhcp { get; set; }
    /// <summary>Laptop address with prefix or mask: "192.168.1.250/24" or "192.168.1.250 255.255.255.0".</summary>
    public string? Address { get; set; }
    public string? Gateway { get; set; }
    public string? Dns1 { get; set; }
    public string? Dns2 { get; set; }

    [JsonIgnore]
    public string Summary => UseDhcp
        ? "Get IP automatically (DHCP)"
        : string.Join(" · ", new[]
        {
            TryGetHost(out var ip, out var prefix) ? $"{ip}/{prefix}" : Address,
            string.IsNullOrWhiteSpace(Gateway) ? "no gateway" : $"gw {Gateway}",
            string.IsNullOrWhiteSpace(Dns1) ? null : $"DNS {string.Join(", ", new[] { Dns1, Dns2 }.Where(d => !string.IsNullOrWhiteSpace(d)))}",
        }.Where(s => s is not null));

    /// <summary>Starter profiles for the brands Netrix targets.</summary>
    public static IReadOnlyList<IpProfile> Defaults() =>
    [
        new() { Name = "Automatic (DHCP)", UseDhcp = true },
        new() { Name = "Camera / biometric defaults (192.168.1.x)", Address = "192.168.1.250/24",
                Gateway = "192.168.1.1" },
        new() { Name = "TP-Link / Tapo setup (192.168.0.x)", Address = "192.168.0.250/24", Gateway = "192.168.0.1" },
    ];

    /// <summary>Parses <see cref="Address"/> into the host address and prefix length.</summary>
    public bool TryGetHost(out IPAddress address, out int prefixLength)
    {
        address = IPAddress.None;
        prefixLength = 0;
        if (!Ipv4Subnet.TryParse(Address, out var subnet)) return false;
        var hostText = Address!.Trim().Split(['/', ' '], 2, StringSplitOptions.RemoveEmptyEntries)[0];
        address = IPAddress.Parse(hostText);
        prefixLength = subnet.Value.PrefixLength;
        return true;
    }

    /// <summary>Returns a plain-English problem, or null when the profile can be applied.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name)) return "Give the profile a name.";
        if (UseDhcp) return null;

        if (!TryGetHost(out var ip, out var prefix))
            return "Enter the laptop IP as 192.168.1.250/24 or 192.168.1.250 255.255.255.0.";
        if (prefix is < 8 or > 30)
            return "Use a subnet between /8 and /30.";
        var subnet = new Ipv4Subnet(ip, prefix);
        var value = Ipv4Subnet.ToUInt32(ip);
        if (value == subnet.Network || value == subnet.Broadcast)
            return $"{ip} is the network or broadcast address of {subnet}. Pick a host address.";

        if (!string.IsNullOrWhiteSpace(Gateway))
        {
            if (!IsIpv4(Gateway, out var gw)) return "The gateway isn't a valid IP address.";
            if (!subnet.Contains(gw)) return $"The gateway {gw} isn't inside {subnet}.";
            if (gw.Equals(ip)) return "The gateway can't be the laptop's own IP.";
        }
        if (!string.IsNullOrWhiteSpace(Dns1) && !IsIpv4(Dns1, out _)) return "DNS 1 isn't a valid IP address.";
        if (!string.IsNullOrWhiteSpace(Dns2) && !IsIpv4(Dns2, out _)) return "DNS 2 isn't a valid IP address.";
        return null;
    }

    internal static bool IsIpv4(string? text, out IPAddress address)
    {
        address = IPAddress.None;
        return text is not null
               && text.Trim().Count(c => c == '.') == 3
               && IPAddress.TryParse(text.Trim(), out address!)
               && address.AddressFamily == AddressFamily.InterNetwork;
    }

    public IpProfile Clone() => (IpProfile)MemberwiseClone();
}
