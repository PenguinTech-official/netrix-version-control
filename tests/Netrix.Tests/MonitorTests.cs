using System.Net;
using Netrix.Discovery.Monitoring;
using Xunit;

namespace Netrix.Tests;

public class MonitorTests
{
    private sealed class FakeNet : IMonitorNetwork
    {
        public Dictionary<IPAddress, int?> Replies { get; } = [];   // null = no reply
        public Dictionary<IPAddress, string> Macs { get; } = [];
        public int Searches { get; private set; }

        public Task<PingResult> PingAsync(IPAddress ip, int timeoutMs, CancellationToken ct) =>
            Task.FromResult(Replies.TryGetValue(ip, out var ms) && ms is { } v ? new PingResult(true, v) : new PingResult(false, 0));

        public Task<string?> ResolveMacAsync(IPAddress ip, CancellationToken ct) =>
            Task.FromResult(Macs.TryGetValue(ip, out var m) ? m : null);

        public Task<IPAddress?> FindMacAsync(string mac, IPAddress near, CancellationToken ct)
        {
            Searches++;
            return Task.FromResult(Macs.Where(kv => kv.Value == mac && Replies.GetValueOrDefault(kv.Key) is not null).Select(kv => kv.Key).FirstOrDefault());
        }
    }

    private static readonly IPAddress A = IPAddress.Parse("192.168.1.64");
    private static readonly IPAddress B = IPAddress.Parse("192.168.1.99");

    private static (HostMonitor Mon, FakeNet Net, MonitoredHost Host, List<MonitorEvent> Events) Setup()
    {
        var net = new FakeNet();
        net.Replies[A] = 3;
        net.Macs[A] = "AA:BB:CC:00:00:01";
        var mon = new HostMonitor(net) { FailThreshold = 3, SlowMs = 100 };
        var host = new MonitoredHost("Gate camera", A);
        mon.Add(host);
        var events = new List<MonitorEvent>();
        mon.Changed += events.Add;
        return (mon, net, host, events);
    }

    [Fact]
    public async Task Goes_offline_after_threshold_and_back_online()
    {
        var (mon, net, host, events) = Setup();
        await mon.TickAsync();
        Assert.Equal(HostStatus.Up, host.Status);
        Assert.Equal("AA:BB:CC:00:00:01", host.Mac);   // learned on first reply
        Assert.Empty(events);

        net.Replies[A] = null;
        await mon.TickAsync();
        await mon.TickAsync();
        Assert.Equal(HostStatus.Up, host.Status);       // two misses: not yet offline
        await mon.TickAsync();
        Assert.Equal(HostStatus.Down, host.Status);
        Assert.Equal(MonitorEventKind.Offline, Assert.Single(events).Kind);

        net.Replies[A] = 4;
        await mon.TickAsync();
        Assert.Equal(HostStatus.Up, host.Status);
        Assert.Equal(MonitorEventKind.Online, events[^1].Kind);
        Assert.Equal(1, host.Drops);
        Assert.Equal(5, host.Sent);
        Assert.Equal(60, host.LossPercent, 3);
        Assert.Equal([3, null, null, null, 4], host.History);
    }

    [Fact]
    public async Task Finds_device_that_moved_to_a_new_ip_by_its_mac()
    {
        var (mon, net, host, events) = Setup();
        await mon.TickAsync();
        net.Replies[A] = null;
        net.Macs.Remove(A);
        net.Replies[B] = 2;
        net.Macs[B] = "AA:BB:CC:00:00:01";
        for (var i = 0; i < 3; i++) await mon.TickAsync();

        Assert.Contains(events, e => e.Kind == MonitorEventKind.IpChanged && e.Message.Contains("192.168.1.99"));
        Assert.Equal(B, host.Ip);
        Assert.Equal(A, host.AddedIp);

        await mon.TickAsync();
        Assert.Equal(HostStatus.Up, host.Status);
        Assert.Equal(MonitorEventKind.IpChanged, events[^1].Kind);   // no second "online" for the move
    }

    [Fact]
    public async Task Search_for_moved_device_waits_for_cooldown()
    {
        var (mon, net, _, _) = Setup();
        await mon.TickAsync();
        net.Replies[A] = null;
        for (var i = 0; i < 8; i++) await mon.TickAsync();
        Assert.Equal(1, net.Searches);
    }

    [Fact]
    public async Task Reports_a_different_device_answering_at_the_ip()
    {
        var (mon, net, host, events) = Setup();
        mon.MacCheckEvery = 1;
        await mon.TickAsync();
        net.Macs[A] = "11:22:33:44:55:66";
        await mon.TickAsync();
        var e = Assert.Single(events);
        Assert.Equal(MonitorEventKind.MacChanged, e.Kind);
        Assert.Equal("11:22:33:44:55:66", host.Mac);
    }

    [Fact]
    public async Task Flags_slow_replies_and_recovery()
    {
        var (mon, net, host, events) = Setup();
        await mon.TickAsync();
        net.Replies[A] = 250;
        await mon.TickAsync();
        Assert.Equal(HostStatus.Slow, host.Status);
        net.Replies[A] = 5;
        await mon.TickAsync();
        Assert.Equal([MonitorEventKind.Slow, MonitorEventKind.Recovered], events.Select(e => e.Kind));
        Assert.Equal(3, host.MinMs);
        Assert.Equal(250, host.MaxMs);
    }

    [Fact]
    public void Parses_ips_names_ranges_and_blocks()
    {
        var (hosts, errors) = MonitorTargets.Parse("192.168.1.64 Gate camera\n192.168.1.10-12, 10.0.0.0/30\n192.168.1.64\nnonsense\n10.0.0.0/8");
        Assert.Equal(["192.168.1.64", "192.168.1.10", "192.168.1.11", "192.168.1.12", "10.0.0.1", "10.0.0.2"], hosts.Select(h => h.Ip.ToString()));
        Assert.Equal("Gate camera", hosts[0].Name);
        Assert.Equal(["nonsense", "10.0.0.0/8"], errors);
        Assert.Equal(254, MonitorTargets.Parse("192.168.5.0/24").Hosts.Count);
        Assert.Equal(3, MonitorTargets.Parse("192.168.5.250-192.168.5.252").Hosts.Count);
    }

    [Fact]
    public void Describes_durations()
    {
        Assert.Equal("45 s", HostMonitor.Describe(TimeSpan.FromSeconds(45)));
        Assert.Equal("12 min", HostMonitor.Describe(TimeSpan.FromMinutes(12.5)));
        Assert.Equal("2 h 5 min", HostMonitor.Describe(TimeSpan.FromMinutes(125)));
        Assert.Equal("3 d 4 h", HostMonitor.Describe(TimeSpan.FromHours(76)));
    }
}
