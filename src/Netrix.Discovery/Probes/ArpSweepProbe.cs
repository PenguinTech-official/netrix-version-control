using System.Collections.Concurrent;
using System.Net;
using Netrix.Discovery.Model;
using Netrix.Discovery.Native;

namespace Netrix.Discovery.Probes;

/// <summary>
/// Reads the Windows ARP cache, then ARP-resolves every host in the adapter's own
/// subnets with SendARP. Finds devices that block ping. Works without Npcap.
/// </summary>
public sealed class ArpSweepProbe : IScanProbe
{
    private const int Workers = 64;

    public string Name => "ARP sweep";

    public Task RunAsync(ScanContext context, CancellationToken ct)
    {
        var adapter = context.Options.Adapter;

        foreach (var (ip, mac, _) in IpHelper.ReadArpCache(adapter.InterfaceIndex))
        {
            if (IsUsable(ip))
                context.Report(new Observation(ip, DiscoverySource.ArpTable) { Mac = mac });
        }

        var targets = new ConcurrentQueue<(IPAddress Target, IPAddress Source)>();
        foreach (var address in adapter.Addresses)
        {
            if (address.Subnet.UsableHostCount > context.Options.MaxSweepHosts)
            {
                context.Warn($"{address.Subnet} is too large to sweep host-by-host; only the ARP cache was read.");
                continue;
            }
            foreach (var host in address.Subnet.Hosts())
                if (!host.Equals(address.Address))
                    targets.Enqueue((host, address.Address));
        }

        if (targets.IsEmpty)
            return Task.CompletedTask;

        context.Status($"ARP sweep of {targets.Count} addresses…");

        // SendARP blocks up to ~1 s per silent address, so run it on dedicated threads
        // rather than starving the thread pool.
        var done = new CountdownEvent(Workers);
        for (var i = 0; i < Workers; i++)
        {
            var thread = new Thread(() =>
            {
                try
                {
                    while (!ct.IsCancellationRequested && targets.TryDequeue(out var t))
                    {
                        var mac = IpHelper.ResolveMac(t.Target, t.Source);
                        if (mac is not null)
                            context.Report(new Observation(t.Target, DiscoverySource.ArpProbe) { Mac = mac });
                    }
                }
                finally
                {
                    done.Signal();
                }
            })
            { IsBackground = true, Name = "netrix-arp" };
            thread.Start();
        }

        return Task.Run(() =>
        {
            WaitHandle.WaitAny([done.WaitHandle, ct.WaitHandle]);
            done.Dispose();
        }, CancellationToken.None);
    }

    internal static bool IsUsable(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b[0] is not (0 or 127 or >= 224) && !(b[0] == 255);
    }
}
