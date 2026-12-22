using System.Net;
using Netrix.Core.Networking;
using Netrix.Devices.Cameras;
using Netrix.Devices.Cameras.Dahua;
using Netrix.Discovery.Monitoring;
using Netrix.Discovery.Probes;
using Xunit;

namespace Netrix.Tests;

public class WatchDogTests
{
    private static readonly IPAddress Gw = IPAddress.Parse("192.168.1.1");
    private static (IPAddress, string) D(string ip, string mac) => (IPAddress.Parse(ip), mac);
    private static readonly DateTimeOffset T0 = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

    private static WatchDogTracker Baseline()
    {
        var t = new WatchDogTracker(missesBeforeLeft: 2);
        Assert.Empty(t.Update([D("192.168.1.1", "AA:00:00:00:00:01"), D("192.168.1.40", "AA:00:00:00:00:40"), D("192.168.1.64", "AA:00:00:00:00:64")], [Gw], T0));
        return t;
    }

    [Fact]
    public void Ip_change_is_reported()
    {
        var t = Baseline();
        var e = Assert.Single(t.Update([D("192.168.1.1", "AA:00:00:00:00:01"), D("192.168.1.112", "AA:00:00:00:00:40"), D("192.168.1.64", "AA:00:00:00:00:64")], [Gw], T0));
        Assert.Equal(WatchEventKind.IpChanged, e.Kind);
        Assert.Equal("192.168.1.40", e.OldIp?.ToString());
        Assert.Equal("192.168.1.112", e.Ip.ToString());
    }

    [Fact]
    public void Stale_arp_entry_is_not_an_ip_change()
    {
        var t = Baseline();
        // Old IP still in the ARP cache next to the new one: nothing reported yet.
        Assert.Empty(t.Update([D("192.168.1.1", "AA:00:00:00:00:01"), D("192.168.1.40", "AA:00:00:00:00:40"), D("192.168.1.112", "AA:00:00:00:00:40"), D("192.168.1.64", "AA:00:00:00:00:64")], [Gw], T0));
    }

    [Fact]
    public void New_device_leaving_and_coming_back()
    {
        var t = Baseline();
        var all = new[] { D("192.168.1.1", "AA:00:00:00:00:01"), D("192.168.1.40", "AA:00:00:00:00:40"), D("192.168.1.64", "AA:00:00:00:00:64") };
        Assert.Equal(WatchEventKind.NewDevice, Assert.Single(t.Update([.. all, D("192.168.1.77", "AA:00:00:00:00:77")], [Gw], T0)).Kind);
        var without64 = all.Take(2).Append(D("192.168.1.77", "AA:00:00:00:00:77")).ToArray();
        Assert.Empty(t.Update(without64, [Gw], T0));                       // one miss isn't enough
        Assert.Equal(WatchEventKind.Left, Assert.Single(t.Update(without64, [Gw], T0)).Kind);
        Assert.Equal(WatchEventKind.Back, Assert.Single(t.Update([.. without64, all[2]], [Gw], T0)).Kind);
    }

    [Fact]
    public void Swapped_device_conflict_and_router_change()
    {
        var t = Baseline();
        var swapped = t.Update([D("192.168.1.1", "AA:00:00:00:00:01"), D("192.168.1.40", "AA:00:00:00:00:40"), D("192.168.1.64", "BB:00:00:00:00:64")], [Gw], T0);
        Assert.Contains(swapped, e => e.Kind == WatchEventKind.DeviceReplaced && e.OldMac == "AA:00:00:00:00:64");

        var conflict = t.Update([D("192.168.1.1", "AA:00:00:00:00:01"), D("192.168.1.40", "AA:00:00:00:00:40"), D("192.168.1.40", "CC:00:00:00:00:40"), D("192.168.1.64", "BB:00:00:00:00:64")], [Gw], T0);
        Assert.Contains(conflict, e => e.Kind == WatchEventKind.IpConflict && e.Ip.ToString() == "192.168.1.40");

        var spoof = t.Update([D("192.168.1.1", "EE:00:00:00:00:01"), D("192.168.1.40", "AA:00:00:00:00:40"), D("192.168.1.64", "BB:00:00:00:00:64")], [Gw], T0);
        Assert.Contains(spoof, e => e.Kind == WatchEventKind.GatewayChanged);
    }

    [Fact]
    public void Two_devices_taking_turns_on_an_ip_is_one_conflict()
    {
        var t = Baseline();
        (IPAddress, string)[] With(string mac) => [D("192.168.1.1", "AA:00:00:00:00:01"), D("192.168.1.40", mac), D("192.168.1.64", "AA:00:00:00:00:64")];
        var events = new List<WatchEvent>();
        for (var i = 1; i <= 10; i++)
            events.AddRange(t.Update(With(i % 2 == 1 ? "BB:00:00:00:00:40" : "AA:00:00:00:00:40"), [Gw], T0.AddSeconds(30 * i)));
        Assert.Equal([WatchEventKind.DeviceReplaced, WatchEventKind.IpConflict], events.Select(e => e.Kind));
    }

    [Fact]
    public void Own_cable_unplugged_is_not_every_device_leaving()
    {
        var t = Baseline();
        for (var i = 0; i < 5; i++) Assert.Empty(t.Update([], [Gw], T0));
        Assert.Equal(3, t.Count);
    }

    [Fact]
    public void A_very_large_subnet_is_watched_around_this_pc()
    {
        var ip = IPAddress.Parse("10.4.7.20");
        Assert.Equal("10.4.7.0/24", ArpSnapshot.Watched(new(ip, new Ipv4Subnet(ip, 16))).ToString());
        Assert.Equal("10.4.4.0/22", ArpSnapshot.Watched(new(ip, new Ipv4Subnet(ip, 22))).ToString());
    }

    [Fact]
    public async Task Fifty_offline_devices_share_one_sweep()
    {
        var shared = new SharedWork<int>(TimeSpan.FromSeconds(20));
        var sweeps = 0;
        await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => shared.RunAsync(1, () => { Interlocked.Increment(ref sweeps); return Task.Delay(30); })));
        await shared.RunAsync(2, () => { sweeps++; return Task.CompletedTask; });
        Assert.Equal(2, sweeps);
    }

    [Theory]
    [InlineData("192.168.1.200-210", "192.168.1.205", 11L)]
    [InlineData("192.168.1.200-210", "192.168.1.211", null)]
    [InlineData("192.168.1.64", "192.168.1.64", 1L)]
    [InlineData("http://192.168.1.64:8080/doc/page/login.asp", "192.168.1.64", 1L)]
    [InlineData("192.168.1.0/24", "192.168.1.99", 256L)]
    [InlineData("192.168.1.*", "192.168.1.99", 256L)]
    [InlineData("10.0.0.5, 192.168.1.250-192.168.2.5", "192.168.2.1", 12L)]
    [InlineData("cloud.tuya.com", "192.168.1.1", null)]
    public void Ip_patterns(string pattern, string host, long? size) => Assert.Equal(size, IpPattern.Match(pattern, host));

    [Fact]
    public void Netbios_reply_is_read()
    {
        // Header, answer name (34 bytes), type/class/ttl/len, 2 names: workgroup (group) then the PC.
        var r = new List<byte>(new byte[12]);
        r.Add(0x20); r.AddRange(new byte[32]); r.Add(0);
        r.AddRange(new byte[] { 0, 0x21, 0, 1, 0, 0, 0, 0, 0, 0 });
        r.Add(2);
        void Name(string n, byte suffix, byte flags) { r.AddRange(System.Text.Encoding.ASCII.GetBytes(n.PadRight(15))); r.Add(suffix); r.Add(flags); r.Add(0); }
        Name("WORKGROUP", 0x00, 0x80);
        Name("DESKTOP-90BL6OJ", 0x00, 0x04);
        r.AddRange(new byte[6]);
        Assert.Equal("DESKTOP-90BL6OJ", NameProbe.ParseNodeStatus([.. r]));
        Assert.Equal(50, NameProbe.BuildNodeStatusRequest(7).Length);
    }

    [Fact]
    public void Dahua_web_login_answer() =>
        // MD5("admin:RAND:" + MD5("admin:Login to X:pass")), upper-case hex.
        Assert.Equal(64 / 2, DahuaRpc.Answer("admin", "pass", "Login to X", "RAND").Length);

    private sealed class FakeDahua : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath != "/RPC2_Login") return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            var body = await request.Content!.ReadAsStringAsync(ct);
            var json = body.Contains("\"password\":\"\"")
                ? """{"result":false,"params":{"random":"R1","realm":"Login to 1234","encryption":"Default"},"session":"S","id":1}"""
                : body.Contains(DahuaRpc.Answer("admin", "Secret#123", "Login to 1234", "R1"))
                    ? """{"result":true,"params":null,"session":"S","id":2}"""
                    : """{"result":false,"error":{"code":268632085,"message":""},"session":"S","id":2}""";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }

    [Fact]
    public async Task Cgi_switched_off_is_explained()
    {
        var ep = new DeviceEndpoint("192.168.220.200", "admin", "Secret#123");
        var ex = await Assert.ThrowsAsync<DeviceException>(() => CameraDriverFactory.ConnectAsync(ep, Netrix.Core.Brands.BrandFamily.Dahua, _ => new FakeDahua()));
        Assert.Contains("CGI", ex.Message);
        Assert.False(ex.IsAuthFailure);

        var wrong = await Assert.ThrowsAsync<DeviceException>(() => CameraDriverFactory.ConnectAsync(ep with { Password = "nope" }, Netrix.Core.Brands.BrandFamily.Dahua, _ => new FakeDahua()));
        Assert.True(wrong.IsAuthFailure);
    }
}
