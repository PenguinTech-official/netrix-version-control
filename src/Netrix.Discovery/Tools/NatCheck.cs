using System.Net;
using Netrix.Core.Networking;

namespace Netrix.Discovery.Tools;

/// <summary>
/// Can devices on this network be reached from outside with port forwarding? Looks at the first
/// hops past the gateway: an address in 100.64.0.0/10 means carrier-grade NAT (common on 4G),
/// a private address means another router (double NAT) in front of this one.
/// </summary>
public static class NatCheck
{
    private static readonly Ipv4Subnet Cgnat = Ipv4Subnet.Parse("100.64.0.0/10");
    private static readonly Ipv4Subnet[] Private =
        [Ipv4Subnet.Parse("10.0.0.0/8"), Ipv4Subnet.Parse("172.16.0.0/12"), Ipv4Subnet.Parse("192.168.0.0/16")];

    /// <summary><paramref name="hops"/> in order from hop 1 (the gateway); null for hops that didn't answer.</summary>
    public static CheckStep Classify(IReadOnlyList<IPAddress?> hops, bool mobile)
    {
        const string name = "Remote access";
        const string carrierAdvice = "the ISP / SIM shares one public IP between customers, so port forwarding can't work. " +
            "Use the device's cloud / P2P (Hik-Connect, gCMOB / DMSS, Tapo) or ask the ISP for a public or static IP (on 4G: a public-IP APN).";

        // Hop numbers (1-based) past the gateway, up to the first public address.
        var path = hops.Select((h, i) => (Hop: i + 1, Ip: h)).Skip(1).Where(x => x.Ip is not null).ToList();
        var firstPublic = path.FindIndex(x => !IsPrivate(x.Ip!) && !Cgnat.Contains(x.Ip!));
        var beforePublic = firstPublic < 0 ? path : path.Take(firstPublic).ToList();

        if (beforePublic.FirstOrDefault(x => Cgnat.Contains(x.Ip!)) is { Ip: { } shared })
            return new(name, CheckState.Fail, $"Carrier-grade NAT ({shared}): {carrierAdvice}");

        if (beforePublic.FirstOrDefault(x => IsPrivate(x.Ip!)) is { Ip: { } inner } hit)
        {
            // Right after the gateway on a fixed line: usually the ISP's modem. Deeper, or on 4G: the carrier's NAT.
            if (hit.Hop == 2 && !mobile)
                return new(name, CheckState.Warn,
                    $"Double NAT: another router ({inner}) sits in front of this one. Forward the ports on both, or set the first (ISP modem) to bridge mode.");
            return new(name, CheckState.Fail, $"Carrier NAT ({inner} inside the provider's network): {carrierAdvice}");
        }

        if (path.Count == 0)
            return new(name, CheckState.Warn, "The hops after the gateway didn't answer, so carrier NAT can't be ruled out. Test from a phone on mobile data.");
        return new(name, CheckState.Ok,
            "No carrier NAT seen: port forwarding should work if the router allows it." +
            (mobile ? " This is a mobile (4G) line; if forwarding still fails, ask for a public-IP APN." : " Test from a phone on mobile data."));
    }

    private static bool IsPrivate(IPAddress ip) => Private.Any(p => p.Contains(ip));
}
