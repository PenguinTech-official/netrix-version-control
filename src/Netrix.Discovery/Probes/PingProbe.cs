using System.Net;
using System.Net.NetworkInformation;
using Netrix.Core.Networking;
using Netrix.Discovery.Model;

namespace Netrix.Discovery.Probes;

/// <summary>ICMP sweep of the adapter subnets and any extra ranges (finds routed devices).</summary>
public sealed class PingProbe : IScanProbe
{
    public string Name => "Ping sweep";

    public async Task RunAsync(ScanContext context, CancellationToken ct)
    {
        var options = context.Options;
        var subnets = options.Adapter.Subnets.Concat(options.ExtraRanges).Distinct().ToList();
        var targets = new List<IPAddress>();
        foreach (var subnet in subnets)
        {
            if (subnet.UsableHostCount > options.MaxSweepHosts)
            {
                context.Warn($"{subnet} is too large to ping-sweep.");
                continue;
            }
            targets.AddRange(subnet.Hosts());
        }

        var own = options.Adapter.Addresses.Select(a => a.Address).ToHashSet();
        targets.RemoveAll(own.Contains);
        if (targets.Count == 0) return;

        context.Status($"Pinging {targets.Count} addresses…");
        using var gate = new SemaphoreSlim(128);
        var tasks = targets.Select(async ip =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(ip, TimeSpan.FromMilliseconds(800), cancellationToken: ct).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success)
                    context.Report(new Observation(ip, DiscoverySource.Ping) { LatencyMs = reply.RoundtripTime });
            }
            catch (Exception ex) when (ex is PingException or OperationCanceledException)
            {
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }
}
