using System.Net;
using Netrix.Core.Networking;
using Netrix.Discovery.Conflicts;
using Netrix.Discovery.Fingerprinting;
using Netrix.Discovery.Model;
using Netrix.Discovery.Probes;

namespace Netrix.Discovery;

public sealed record ScanResult(
    IReadOnlyList<DiscoveredDevice> Devices,
    IReadOnlyList<Conflict> Conflicts,
    IReadOnlyList<SeenSubnet> Subnets,
    IReadOnlyList<DhcpServerInfo> DhcpServers,
    IReadOnlyList<string> Warnings,
    bool NpcapUsed,
    TimeSpan Duration);

/// <summary>
/// Runs the probes and merges what they find. Stage 1 finds devices (ARP, ping,
/// multicast discovery, DHCP, Npcap) in parallel; stage 2 fingerprints them (ports, web).
/// </summary>
public sealed class ScanEngine
{
    private readonly OuiDatabase _oui;
    private readonly object _gate = new();
    private readonly List<(DiscoveredDevice Device, List<Observation> Observations)> _devices = [];
    private HashSet<uint> _gateways = [];
    private List<Ipv4Subnet> _localSubnets = [];

    public ScanEngine(OuiDatabase oui) => _oui = oui;

    /// <summary>Raised (from worker threads) whenever a device is added or learns something new.</summary>
    public event Action<DiscoveredDevice, bool>? DeviceChanged;
    public event Action<string>? StatusChanged;
    /// <summary>0..1</summary>
    public event Action<double>? ProgressChanged;

    public async Task<ScanResult> RunAsync(ScanOptions options, CancellationToken ct)
    {
        var started = DateTimeOffset.Now;
        lock (_gate) _devices.Clear();
        _gateways = options.Adapter.Gateways.Select(Ipv4Subnet.ToUInt32).ToHashSet();
        _localSubnets = options.Adapter.Subnets.ToList();

        var context = new ScanContext(options, Merge, s => StatusChanged?.Invoke(s), Snapshot);
        var m = options.Methods;
        var npcap = m.HasFlag(ScanMethods.Passive) && NpcapProbe.IsAvailable();

        var stage1 = new List<IScanProbe>();
        if (m.HasFlag(ScanMethods.ArpSweep)) stage1.Add(new ArpSweepProbe());
        if (m.HasFlag(ScanMethods.Ping)) stage1.Add(new PingProbe());
        if (m.HasFlag(ScanMethods.Onvif)) stage1.Add(new OnvifProbe());
        if (m.HasFlag(ScanMethods.VendorDiscovery)) { stage1.Add(new SadpProbe()); stage1.Add(new DahuaProbe()); }
        if (m.HasFlag(ScanMethods.Dhcp)) stage1.Add(new DhcpProbe());
        if (m.HasFlag(ScanMethods.Upnp)) stage1.Add(new SsdpProbe());
        if (m.HasFlag(ScanMethods.Passive)) stage1.Add(new NpcapProbe());

        var total = stage1.Count + (m.HasFlag(ScanMethods.PortScan) ? 2 : 0) + 1;
        var finished = 0;
        void Step() => ProgressChanged?.Invoke(Math.Min(1.0, Interlocked.Increment(ref finished) / (double)Math.Max(1, total)));

        ProgressChanged?.Invoke(0);
        await Task.WhenAll(stage1.Select(p => RunProbeAsync(p, context, Step, ct))).ConfigureAwait(false);

        if (!ct.IsCancellationRequested)
        {
            // Stage 2: ports and names, side by side.
            var stage2 = new List<Task> { RunProbeAsync(new NameProbe(), context, Step, ct) };
            if (m.HasFlag(ScanMethods.PortScan))
            {
                Step();
                stage2.Add(RunProbeAsync(new PortScanProbe(), context, Step, ct));
            }
            await Task.WhenAll(stage2).ConfigureAwait(false);
        }

        var devices = Snapshot();
        var dhcp = context.DhcpServers.Values.ToList();
        ProgressChanged?.Invoke(1);
        StatusChanged?.Invoke(ct.IsCancellationRequested ? "Scan stopped" : $"Found {devices.Count} devices");

        return new ScanResult(
            devices,
            ConflictDetector.Detect(devices, dhcp, options.Adapter),
            ConflictDetector.Subnets(devices, dhcp, options.Adapter),
            dhcp,
            context.Warnings.Distinct().ToList(),
            npcap,
            DateTimeOffset.Now - started);
    }

    private static async Task RunProbeAsync(IScanProbe probe, ScanContext context, Action done, CancellationToken ct)
    {
        try
        {
            await probe.RunAsync(context, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            context.Warn($"{probe.Name} failed: {ex.Message}");
        }
        finally
        {
            done();
        }
    }

    public IReadOnlyList<DiscoveredDevice> Snapshot()
    {
        lock (_gate) return _devices.Select(d => d.Device).OrderBy(d => d.IpValue).ToList();
    }

    /// <summary>Merges one observation into the device list (thread-safe).</summary>
    internal void Merge(Observation obs)
    {
        if (!ArpSweepProbe.IsUsable(obs.Ip)) return;

        DiscoveredDevice device;
        bool added;
        lock (_gate)
        {
            var ip = Ipv4Subnet.ToUInt32(obs.Ip);
            var sameIp = _devices.Where(x => x.Device.IpValue == ip).ToList();

            (DiscoveredDevice Device, List<Observation> Observations)? entry = null;
            if (obs.Mac is not null)
                entry = sameIp.FirstOrDefault(x => x.Device.Mac == obs.Mac) is { Device: not null } exact ? exact
                      : sameIp.FirstOrDefault(x => x.Device.Mac is null) is { Device: not null } blank ? blank
                      : null;
            else if (sameIp.Count > 0)
                entry = sameIp.OrderByDescending(x => x.Device.Mac is not null).First();

            added = entry is null;
            if (entry is null)
            {
                entry = (new DiscoveredDevice(obs.Ip), new List<Observation>());
                _devices.Add(entry.Value);
            }

            device = entry.Value.Device;
            if (obs.Mac is not null) device.Mac = obs.Mac;
            entry.Value.Observations.Add(obs);
            device.LastSeen = DateTimeOffset.Now;
            device.IsOnLocalSubnet = _localSubnets.Any(s => s.Contains(device.Ip));
            Fingerprinter.Apply(device, entry.Value.Observations, _oui, _gateways.Contains(ip));
        }

        DeviceChanged?.Invoke(device, added);
    }
}
