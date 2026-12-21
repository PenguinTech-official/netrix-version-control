using System.Collections.Concurrent;
using System.Net;
using Netrix.Core.Networking;
using Netrix.Discovery.Adapters;
using Netrix.Discovery.Native;

namespace Netrix.Discovery.Monitoring;

public enum WatchEventKind
{
    /// <summary>A MAC never seen before on this network.</summary>
    NewDevice,
    /// <summary>A known device now answers on a different IP (DHCP gave it a new one, or someone changed it).</summary>
    IpChanged,
    /// <summary>A known IP now answers with a different MAC: the device was swapped, or something took its IP.</summary>
    DeviceReplaced,
    /// <summary>Two MACs answered for the same IP in one sweep.</summary>
    IpConflict,
    /// <summary>The router's MAC changed: a new router, or another device pretending to be it (ARP spoofing).</summary>
    GatewayChanged,
    /// <summary>A known device stopped answering.</summary>
    Left,
    /// <summary>A device that had left answers again.</summary>
    Back,
}

public sealed record WatchEvent(DateTimeOffset At, WatchEventKind Kind, IPAddress Ip, string Mac, IPAddress? OldIp = null, string? OldMac = null)
{
    public bool IsAlarm => Kind is WatchEventKind.IpConflict or WatchEventKind.GatewayChanged or WatchEventKind.DeviceReplaced;
}

public sealed record WatchedDevice(string Mac, IPAddress Ip, DateTimeOffset FirstSeen, DateTimeOffset LastSeen, bool Present);

/// <summary>
/// Compares successive ARP sweeps of one network and reports what changed. Pure bookkeeping:
/// <see cref="ArpSnapshot"/> does the sweeping.
/// </summary>
public sealed class WatchDogTracker(int missesBeforeLeft = 3)
{
    private sealed class Entry
    {
        public required IPAddress Ip;
        public DateTimeOffset FirstSeen;
        public DateTimeOffset LastSeen;
        public int Misses;
        public bool Gone;
    }

    private readonly Dictionary<string, Entry> _byMac = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, string> _macByIp = [];
    private bool _baselineTaken;

    public int Count => _byMac.Count(e => !e.Value.Gone);

    public IReadOnlyList<WatchedDevice> Devices =>
        [.. _byMac.Select(kv => new WatchedDevice(kv.Key, kv.Value.Ip, kv.Value.FirstSeen, kv.Value.LastSeen, !kv.Value.Gone))
                  .OrderBy(d => Ipv4Subnet.ToUInt32(d.Ip))];

    public void Reset()
    {
        _byMac.Clear();
        _macByIp.Clear();
        _baselineTaken = false;
    }

    /// <summary>Takes one sweep; the first one is the baseline and reports nothing.</summary>
    public IReadOnlyList<WatchEvent> Update(IReadOnlyCollection<(IPAddress Ip, string Mac)> sweep, IReadOnlyCollection<IPAddress> gateways, DateTimeOffset now)
    {
        var events = new List<WatchEvent>();
        var baseline = !_baselineTaken;
        _baselineTaken = true;
        var gatewaySet = gateways.Select(Ipv4Subnet.ToUInt32).ToHashSet();

        // One IP, two MACs in the same sweep.
        foreach (var dup in sweep.GroupBy(s => Ipv4Subnet.ToUInt32(s.Ip)).Where(g => g.Select(x => x.Mac).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1))
        {
            var macs = dup.Select(x => x.Mac).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            events.Add(new WatchEvent(now, WatchEventKind.IpConflict, dup.First().Ip, macs[1], OldMac: macs[0]));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A device can answer on two IPs (an alias, or the old one still in the ARP cache): keep the IP we
        // already know until it stops answering, so a stale entry doesn't look like an IP change.
        var perMac = sweep.GroupBy(s => s.Mac, StringComparer.OrdinalIgnoreCase)
            .Select(g => _byMac.TryGetValue(g.Key, out var k) && g.Any(x => x.Ip.Equals(k.Ip)) ? (k.Ip, g.Key) : g.First());
        foreach (var (ip, mac) in perMac)
        {
            seen.Add(mac);
            var key = Ipv4Subnet.ToUInt32(ip);
            _macByIp.TryGetValue(key, out var previousMacAtIp);

            if (_byMac.TryGetValue(mac, out var known))
            {
                if (!known.Ip.Equals(ip))
                {
                    if (!baseline) events.Add(new WatchEvent(now, WatchEventKind.IpChanged, ip, mac, OldIp: known.Ip));
                    if (_macByIp.TryGetValue(Ipv4Subnet.ToUInt32(known.Ip), out var m) && m.Equals(mac, StringComparison.OrdinalIgnoreCase))
                        _macByIp.Remove(Ipv4Subnet.ToUInt32(known.Ip));
                    known.Ip = ip;
                }
                else if (known.Gone && !baseline)
                {
                    events.Add(new WatchEvent(now, WatchEventKind.Back, ip, mac));
                }
                known.LastSeen = now;
                known.Misses = 0;
                known.Gone = false;
            }
            else
            {
                _byMac[mac] = new Entry { Ip = ip, FirstSeen = now, LastSeen = now };
                if (!baseline && !(previousMacAtIp is not null && !previousMacAtIp.Equals(mac, StringComparison.OrdinalIgnoreCase)))
                    events.Add(new WatchEvent(now, WatchEventKind.NewDevice, ip, mac));
            }

            if (!baseline && previousMacAtIp is not null && !previousMacAtIp.Equals(mac, StringComparison.OrdinalIgnoreCase)
                && !events.Any(e => e.Kind == WatchEventKind.IpConflict && e.Ip.Equals(ip)))
            {
                // The old owner of this IP isn't somewhere else now: this IP has a new device behind it.
                var oldMovedAway = _byMac.TryGetValue(previousMacAtIp, out var old) && !old.Ip.Equals(ip);
                if (!oldMovedAway)
                    events.Add(new WatchEvent(now, gatewaySet.Contains(key) ? WatchEventKind.GatewayChanged : WatchEventKind.DeviceReplaced, ip, mac, OldMac: previousMacAtIp));
            }
            _macByIp[key] = mac;
        }

        foreach (var (mac, entry) in _byMac)
        {
            if (seen.Contains(mac) || entry.Gone) continue;
            if (++entry.Misses >= missesBeforeLeft)
            {
                entry.Gone = true;
                if (!baseline) events.Add(new WatchEvent(now, WatchEventKind.Left, entry.Ip, mac));
            }
        }
        return events;
    }
}

/// <summary>One ARP sweep of an adapter's own subnets: the ARP cache plus SendARP to every address.</summary>
public static class ArpSnapshot
{
    public const int MaxHosts = 1024;

    public static Task<List<(IPAddress Ip, string Mac)>> TakeAsync(NetworkAdapterInfo adapter, CancellationToken ct) => Task.Run(() =>
    {
        var found = new ConcurrentDictionary<uint, (IPAddress, string)>();
        var targets = new ConcurrentQueue<(IPAddress Target, IPAddress Source)>();
        foreach (var address in adapter.Addresses)
        {
            if (address.Subnet.UsableHostCount > MaxHosts) continue;
            foreach (var host in address.Subnet.Hosts())
                if (!host.Equals(address.Address)) targets.Enqueue((host, address.Address));
        }

        // SendARP blocks up to ~1 s per silent address; a handful of threads keeps a /24 to a few seconds.
        var threads = Enumerable.Range(0, 48).Select(_ => new Thread(() =>
        {
            while (!ct.IsCancellationRequested && targets.TryDequeue(out var t))
                if (IpHelper.ResolveMac(t.Target, t.Source) is { } mac)
                    found[Ipv4Subnet.ToUInt32(t.Target)] = (t.Target, mac);
        }) { IsBackground = true, Name = "netrix-watchdog" }).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        return found.Values.ToList();
    }, ct);
}
