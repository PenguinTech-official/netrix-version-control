using System.Net;
using System.Net.NetworkInformation;
using Netrix.Discovery.Native;

namespace Netrix.Discovery.Monitoring;

public enum HostStatus { Waiting, Up, Slow, Down }

public enum MonitorEventKind { Offline, Online, Slow, Recovered, IpChanged, MacChanged }

public sealed record MonitorEvent(DateTime At, MonitorEventKind Kind, MonitoredHost Host, string Message);

public sealed record PingResult(bool Ok, int Ms);

/// <summary>What the monitor needs from the network; replaced by a fake in tests.</summary>
public interface IMonitorNetwork
{
    Task<PingResult> PingAsync(IPAddress ip, int timeoutMs, CancellationToken ct);

    /// <summary>MAC of an on-link address via ARP, or null (off-link or no answer).</summary>
    Task<string?> ResolveMacAsync(IPAddress ip, CancellationToken ct);

    /// <summary>Looks for <paramref name="mac"/> on the /24 around <paramref name="near"/>; returns its IP or null.</summary>
    Task<IPAddress?> FindMacAsync(string mac, IPAddress near, CancellationToken ct);
}

/// <summary>One watched device. Updated only by <see cref="HostMonitor"/>.</summary>
public sealed class MonitoredHost(string name, IPAddress ip, string? mac = null)
{
    public const int HistoryLength = 60;
    private readonly Queue<int?> _history = new();

    public string Name { get; set; } = name;
    public IPAddress Ip { get; internal set; } = ip;
    /// <summary>The address it was added with; differs from <see cref="Ip"/> after a move.</summary>
    public IPAddress AddedIp { get; } = ip;
    public string? Mac { get; internal set; } = mac;
    public HostStatus Status { get; internal set; } = HostStatus.Waiting;
    public DateTime StatusSince { get; internal set; } = DateTime.Now;
    public int? LastMs { get; private set; }
    public int? MinMs { get; private set; }
    public int? MaxMs { get; private set; }
    public double? AvgMs => _received == 0 ? null : (double)_totalMs / _received;
    public int Sent { get; private set; }
    public int Received => _received;
    public double LossPercent => Sent == 0 ? 0 : 100.0 * (Sent - _received) / Sent;
    public int Drops { get; internal set; }
    public int ConsecutiveFails { get; private set; }
    /// <summary>Last results, oldest first: milliseconds, or null for no reply.</summary>
    public IReadOnlyList<int?> History => [.. _history];
    internal DateTime NextSearch { get; set; } = DateTime.MinValue;
    internal int MacCheckCountdown { get; set; }

    private int _received;
    private long _totalMs;

    internal void Record(PingResult r)
    {
        Sent++;
        if (r.Ok)
        {
            _received++;
            _totalMs += r.Ms;
            LastMs = r.Ms;
            MinMs = MinMs is { } min ? Math.Min(min, r.Ms) : r.Ms;
            MaxMs = MaxMs is { } max ? Math.Max(max, r.Ms) : r.Ms;
            ConsecutiveFails = 0;
        }
        else
        {
            LastMs = null;
            ConsecutiveFails++;
        }
        _history.Enqueue(r.Ok ? r.Ms : null);
        while (_history.Count > HistoryLength) _history.Dequeue();
    }

    public void ResetStats()
    {
        Sent = _received = 0;
        _totalMs = 0;
        MinMs = MaxMs = LastMs = null;
        Drops = 0;
        _history.Clear();
    }
}

/// <summary>
/// Pings many hosts on a fixed interval and reports what changed: a device going offline or
/// coming back, getting slow, moving to another IP (found again by its MAC), or a different
/// device answering at its IP.
/// </summary>
public sealed class HostMonitor(IMonitorNetwork network)
{
    private readonly object _gate = new();
    private readonly List<MonitoredHost> _hosts = [];

    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(2);
    public int TimeoutMs { get; set; } = 1000;
    /// <summary>Missed replies in a row before a device counts as offline.</summary>
    public int FailThreshold { get; set; } = 3;
    public int SlowMs { get; set; } = 150;
    /// <summary>Search the subnet for an offline device's MAC to spot an IP change.</summary>
    public bool FindMoved { get; set; } = true;
    /// <summary>Re-check each host's MAC every this many successful pings.</summary>
    public int MacCheckEvery { get; set; } = 15;
    public TimeSpan SearchCooldown { get; set; } = TimeSpan.FromSeconds(60);
    public int Parallelism { get; set; } = 128;
    public Func<DateTime> Clock { get; set; } = () => DateTime.Now;

    public event Action<MonitorEvent>? Changed;

    public IReadOnlyList<MonitoredHost> Hosts { get { lock (_gate) return [.. _hosts]; } }

    public void Add(MonitoredHost host) { lock (_gate) _hosts.Add(host); }
    public void Remove(MonitoredHost host) { lock (_gate) _hosts.Remove(host); }
    public void Clear() { lock (_gate) _hosts.Clear(); }

    /// <summary>Pings every host once, in parallel, and raises <see cref="Changed"/> for each change.</summary>
    public async Task TickAsync(CancellationToken ct = default)
    {
        using var gate = new SemaphoreSlim(Math.Max(1, Parallelism));
        await Task.WhenAll(Hosts.Select(async h =>
        {
            await gate.WaitAsync(ct);
            try { await CheckAsync(h, ct); }
            finally { gate.Release(); }
        }));
    }

    /// <summary>Runs <see cref="TickAsync"/> every <see cref="Interval"/> until cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var started = Clock();
            await TickAsync(ct);
            var wait = Interval - (Clock() - started);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
        }
    }

    private async Task CheckAsync(MonitoredHost h, CancellationToken ct)
    {
        var r = await network.PingAsync(h.Ip, TimeoutMs, ct);
        h.Record(r);
        var now = Clock();

        if (r.Ok)
        {
            var slow = r.Ms >= SlowMs;
            var was = h.Status;
            if (was == HostStatus.Down)
            {
                h.Drops++;
                Raise(now, MonitorEventKind.Online, h, $"{h.Name} is back online after {Describe(now - h.StatusSince)} offline ({r.Ms} ms).");
            }
            else if (slow && was == HostStatus.Up)
                Raise(now, MonitorEventKind.Slow, h, $"{h.Name} is slow: {r.Ms} ms.");
            else if (!slow && was == HostStatus.Slow)
                Raise(now, MonitorEventKind.Recovered, h, $"{h.Name} is responding normally again ({r.Ms} ms).");
            SetStatus(h, slow ? HostStatus.Slow : HostStatus.Up, now);

            if (--h.MacCheckCountdown <= 0)
            {
                h.MacCheckCountdown = MacCheckEvery;
                var mac = await network.ResolveMacAsync(h.Ip, ct);
                if (mac is not null)
                {
                    if (h.Mac is null) h.Mac = mac;
                    else if (!string.Equals(h.Mac, mac, StringComparison.OrdinalIgnoreCase))
                    {
                        Raise(now, MonitorEventKind.MacChanged, h,
                            $"A different device now answers at {h.Ip}: MAC {mac} instead of {h.Mac}. Possible IP conflict or replaced device.");
                        h.Mac = mac;
                    }
                }
            }
            return;
        }

        if (h.ConsecutiveFails < FailThreshold) return;
        if (h.Status != HostStatus.Down)
        {
            Raise(now, MonitorEventKind.Offline, h, $"{h.Name} ({h.Ip}) went offline: {h.ConsecutiveFails} missed replies.");
            SetStatus(h, HostStatus.Down, now);
        }
        if (FindMoved && h.Mac is { } known && now >= h.NextSearch)
        {
            h.NextSearch = now + SearchCooldown;
            var moved = await network.FindMacAsync(known, h.Ip, ct);
            if (moved is not null && !moved.Equals(h.Ip))
            {
                var old = h.Ip;
                h.Ip = moved;
                Raise(now, MonitorEventKind.IpChanged, h, $"{h.Name} changed IP: {old} → {moved} (same MAC {known}).");
                SetStatus(h, HostStatus.Waiting, now);
            }
        }
    }

    private static void SetStatus(MonitoredHost h, HostStatus status, DateTime now)
    {
        if (h.Status == status) return;
        h.Status = status;
        h.StatusSince = now;
    }

    private void Raise(DateTime at, MonitorEventKind kind, MonitoredHost h, string message) =>
        Changed?.Invoke(new MonitorEvent(at, kind, h, message));

    public static string Describe(TimeSpan t) =>
        t.TotalSeconds < 60 ? $"{Math.Max(1, (int)t.TotalSeconds)} s"
        : t.TotalMinutes < 60 ? $"{(int)t.TotalMinutes} min"
        : t.TotalHours < 24 ? $"{(int)t.TotalHours} h {t.Minutes} min"
        : $"{(int)t.TotalDays} d {t.Hours} h";
}

/// <summary>Real network: ICMP echo, ARP via the IP Helper API, subnet sweep to find a MAC.</summary>
public sealed class SystemMonitorNetwork : IMonitorNetwork
{
    public async Task<PingResult> PingAsync(IPAddress ip, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(ip, TimeSpan.FromMilliseconds(timeoutMs), cancellationToken: ct);
            return reply.Status == IPStatus.Success ? new PingResult(true, (int)reply.RoundtripTime) : new PingResult(false, 0);
        }
        catch (PingException)
        {
            return new PingResult(false, 0);
        }
    }

    public Task<string?> ResolveMacAsync(IPAddress ip, CancellationToken ct) =>
        Task.Run(() => IpHelper.ResolveMac(ip, null), ct);

    public async Task<IPAddress?> FindMacAsync(string mac, IPAddress near, CancellationToken ct)
    {
        var hit = FromCache(mac);
        if (hit is not null && !hit.Equals(near)) return hit;
        // When a switch dies, many hosts look for their MAC at once: they share one sweep of the /24.
        var b = near.GetAddressBytes();
        if (b.Length != 4) return null;
        await _sweeps.RunAsync((b[0], b[1], b[2]), () => SweepAsync(b, ct)).WaitAsync(ct);
        return FromCache(mac);
    }

    private readonly SharedWork<(byte, byte, byte)> _sweeps = new(TimeSpan.FromSeconds(20));

    /// <summary>Touches every address on the /24 so Windows ARPs them; devices that block ping still answer ARP.</summary>
    private async Task SweepAsync(byte[] b, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(64);
        await Task.WhenAll(Enumerable.Range(1, 254).Select(async i =>
        {
            await gate.WaitAsync(ct);
            try { await PingAsync(new IPAddress([b[0], b[1], b[2], (byte)i]), 300, ct); }
            finally { gate.Release(); }
        }));
    }

    private static IPAddress? FromCache(string mac) =>
        IpHelper.ReadArpCache(null).Where(e => string.Equals(e.Mac, mac, StringComparison.OrdinalIgnoreCase)).Select(e => e.Ip).FirstOrDefault();
}

/// <summary>Runs a slow job once for everyone who asks for the same key within <paramref name="keep"/>.</summary>
internal sealed class SharedWork<TKey>(TimeSpan keep) where TKey : notnull
{
    private readonly Dictionary<TKey, (Task Work, DateTime Started)> _running = [];

    public Task RunAsync(TKey key, Func<Task> work)
    {
        lock (_running)
        {
            if (_running.TryGetValue(key, out var r) && !r.Work.IsFaulted && !r.Work.IsCanceled && DateTime.UtcNow - r.Started < keep) return r.Work;
            var task = work();
            _running[key] = (task, DateTime.UtcNow);
            return task;
        }
    }
}
