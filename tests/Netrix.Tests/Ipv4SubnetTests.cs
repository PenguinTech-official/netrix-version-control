using System.Net;
using Netrix.Core.Networking;

namespace Netrix.Tests;

public class Ipv4SubnetTests
{
    [Theory]
    [InlineData("192.168.1.50/24", "192.168.1.0", 24)]
    [InlineData("192.168.100.50 255.255.255.0", "192.168.100.0", 24)]
    [InlineData("10.0.0.15/8", "10.0.0.0", 8)]
    [InlineData("169.254.12.7/16", "169.254.0.0", 16)]
    public void Parses_cidr_and_mask_forms(string text, string network, int prefix)
    {
        Assert.True(Ipv4Subnet.TryParse(text, out var subnet));
        Assert.Equal(IPAddress.Parse(network), subnet.Value.NetworkAddress);
        Assert.Equal(prefix, subnet.Value.PrefixLength);
    }

    [Theory]
    [InlineData("")]
    [InlineData("192.168.1.0")]
    [InlineData("192.168.1.0/33")]
    [InlineData("192.168.1.0 255.0.255.0")] // non-contiguous mask
    [InlineData("10.1/8")] // shorthand address
    [InlineData("::1/64")]
    public void Rejects_invalid_input(string text) => Assert.False(Ipv4Subnet.TryParse(text, out _));

    [Fact]
    public void Slash24_has_254_hosts_and_correct_broadcast()
    {
        var s = Ipv4Subnet.Parse("192.168.1.0/24");
        Assert.Equal(254, s.UsableHostCount);
        Assert.Equal(IPAddress.Parse("192.168.1.255"), s.BroadcastAddress);
        Assert.Equal(IPAddress.Parse("255.255.255.0"), s.SubnetMask);

        var hosts = s.Hosts().ToList();
        Assert.Equal(254, hosts.Count);
        Assert.Equal(IPAddress.Parse("192.168.1.1"), hosts[0]);
        Assert.Equal(IPAddress.Parse("192.168.1.254"), hosts[^1]);
    }

    [Fact]
    public void Different_ip_series_are_not_contained()
    {
        var mine = Ipv4Subnet.Parse("192.168.1.50/24");
        Assert.True(mine.Contains(IPAddress.Parse("192.168.1.64")));
        Assert.False(mine.Contains(IPAddress.Parse("192.168.100.50")));
    }

    [Theory]
    [InlineData("10.0.0.0/31", 2)]
    [InlineData("10.0.0.7/32", 1)]
    public void Point_to_point_and_host_routes_list_every_address(string text, int expected)
    {
        var s = Ipv4Subnet.Parse(text);
        Assert.Equal(expected, s.UsableHostCount);
        Assert.Equal(expected, s.Hosts().Count());
    }

    [Fact]
    public void ToString_is_canonical_cidr() =>
        Assert.Equal("192.168.100.0/24", Ipv4Subnet.Parse("192.168.100.77/24").ToString());
}
