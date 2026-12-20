using System.Net;
using Netrix.Discovery.Tools;
using Xunit;

namespace Netrix.Tests;

public class IpProfileTests
{
    [Fact]
    public void Static_profile_turns_dhcp_off_adds_the_address_and_checks_it()
    {
        var p = new IpProfile { Name = "Cams", Address = "192.168.1.250/24", Gateway = "192.168.1.1", Dns1 = "8.8.8.8", Dns2 = "1.1.1.1" };
        var s = NicConfigurator.BuildScript(12, p);

        Assert.Contains("$i = 12", s);
        Assert.Contains("$dhcp = $false; $ip = '192.168.1.250'; $prefix = '24'; $mask = '255.255.255.0'; $gw = '192.168.1.1'; $dns = @('8.8.8.8','1.1.1.1')", s);
        Assert.Contains("-Dhcp Disabled", s);
        Assert.True(s.IndexOf("-Dhcp Disabled") < s.IndexOf("New-NetIPAddress"));
        // Unplugged adapters get the saved settings written and the adapter restarted.
        Assert.Contains("EnableDHCP 0", s);
        Assert.Contains("Restart-NetAdapter", s);
        Assert.Contains("did not keep $ip", s);
    }

    [Fact]
    public void Mask_form_and_no_gateway_or_dns()
    {
        var s = NicConfigurator.BuildScript(3, new IpProfile { Name = "x", Address = "10.0.0.5 255.255.0.0" });
        Assert.Contains("$ip = '10.0.0.5'; $prefix = '16'; $mask = '255.255.0.0'; $gw = ''; $dns = @()", s);
    }

    [Fact]
    public void Dhcp_profile()
    {
        var s = NicConfigurator.BuildScript(7, new IpProfile { Name = "Auto", UseDhcp = true });
        Assert.Contains("$dhcp = $true; $ip = ''", s);
    }

    [Theory]
    [InlineData("192.168.1.0/24", null, "network or broadcast")]
    [InlineData("192.168.1.255/24", null, "network or broadcast")]
    [InlineData("192.168.1.10/24", "192.168.2.1", "isn't inside")]
    [InlineData("192.168.1.10/24", "192.168.1.10", "own IP")]
    [InlineData("192.168.1/24", null, "Enter the laptop IP")]
    [InlineData("192.168.1.10/31", null, "/8 and /30")]
    public void Validation_rejects_bad_profiles(string address, string? gateway, string expected)
    {
        var error = new IpProfile { Name = "x", Address = address, Gateway = gateway }.Validate();
        Assert.NotNull(error);
        Assert.Contains(expected, error);
    }

    [Fact]
    public void Invalid_profile_never_builds_a_script() =>
        Assert.Throws<ArgumentException>(() => NicConfigurator.BuildScript(1, new IpProfile { Name = "x", Address = "nonsense" }));

    [Fact]
    public void Default_profiles_are_valid() =>
        Assert.All(IpProfile.Defaults(), p => Assert.Null(p.Validate()));
}

public class NetToolsTests
{
    [Fact]
    public void Magic_packet_layout()
    {
        var packet = NetTools.BuildMagicPacket("00-11-22-AA-bb-cc");
        Assert.Equal(102, packet.Length);
        Assert.All(packet[..6], b => Assert.Equal(0xFF, b));
        for (var r = 0; r < 16; r++)
            Assert.Equal(new byte[] { 0x00, 0x11, 0x22, 0xAA, 0xBB, 0xCC }, packet[(6 + r * 6)..(12 + r * 6)]);
    }

    [Fact]
    public void Magic_packet_rejects_bad_mac() =>
        Assert.Throws<ArgumentException>(() => NetTools.BuildMagicPacket("not-a-mac"));

    [Theory]
    [InlineData("80, 443,554", new[] { 80, 443, 554 })]
    [InlineData("8000-8002 80", new[] { 80, 8000, 8001, 8002 })]
    public void Parses_port_lists(string text, int[] expected)
    {
        Assert.True(NetTools.TryParsePorts(text, out var ports));
        Assert.Equal(expected, ports);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("70000")]
    [InlineData("90-80")]
    [InlineData("1-5000")]
    [InlineData("http")]
    public void Rejects_bad_port_lists(string text) => Assert.False(NetTools.TryParsePorts(text, out _));

    [Fact]
    public void Subnet_calculator()
    {
        Assert.True(NetTools.TryDescribeSubnet("192.168.1.130/26", out var d));
        Assert.Equal("192.168.1.128/26", d!.Subnet.ToString());
        Assert.Equal(IPAddress.Parse("255.255.255.192"), d.Mask);
        Assert.Equal(IPAddress.Parse("0.0.0.63"), d.Wildcard);
        Assert.Equal(IPAddress.Parse("192.168.1.129"), d.FirstHost);
        Assert.Equal(IPAddress.Parse("192.168.1.190"), d.LastHost);
        Assert.Equal(IPAddress.Parse("192.168.1.191"), d.Broadcast);
        Assert.Equal(62, d.UsableHosts);
        Assert.True(d.IsPrivate);
        Assert.Equal(IPAddress.Parse("192.168.1.130"), d.Host);
    }

    [Fact]
    public void Ping_stats()
    {
        var s = new PingStats();
        s.Add(10); s.Add(null); s.Add(30); s.Add(20);
        Assert.Equal(4, s.Sent);
        Assert.Equal(3, s.Received);
        Assert.Equal(25, s.LossPercent);
        Assert.Equal(10, s.Min);
        Assert.Equal(30, s.Max);
        Assert.Equal(20, s.Average);
    }

    [Fact]
    public async Task Trace_to_loopback_ends_at_first_hop()
    {
        var hops = new List<TraceHop>();
        await foreach (var hop in NetTools.TraceAsync(IPAddress.Loopback, maxHops: 3)) hops.Add(hop);
        Assert.Single(hops);
        Assert.True(hops[0].IsDestination);
    }
}
