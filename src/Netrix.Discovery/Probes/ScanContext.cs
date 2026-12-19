using System.Collections.Concurrent;
using System.Net;
using Netrix.Discovery.Model;

namespace Netrix.Discovery.Probes;

/// <summary>A DHCP server that answered (or was seen answering) on the wire.</summary>
public sealed record DhcpServerInfo(IPAddress ServerIp, string? ServerMac, IPAddress? OfferedIp, IPAddress? Mask, IPAddress? Router);

/// <summary>Shared state handed to every probe during one scan.</summary>
public sealed class ScanContext
{
    private readonly Action<Observation> _report;
    private readonly Action<string> _status;
    private readonly Func<IReadOnlyList<DiscoveredDevice>> _snapshot;

    public ScanContext(ScanOptions options, Action<Observation> report, Action<string> status,
        Func<IReadOnlyList<DiscoveredDevice>> snapshot)
    {
        Options = options;
        _report = report;
        _status = status;
        _snapshot = snapshot;
    }

    public ScanOptions Options { get; }
    public ConcurrentDictionary<string, DhcpServerInfo> DhcpServers { get; } = new();
    public ConcurrentQueue<string> Warnings { get; } = new();

    public void Report(Observation observation) => _report(observation);
    public void Status(string text) => _status(text);
    public void Warn(string text) => Warnings.Enqueue(text);
    public IReadOnlyList<DiscoveredDevice> Devices => _snapshot();

    public void ReportDhcpServer(DhcpServerInfo info) => DhcpServers.TryAdd(info.ServerIp.ToString(), info);
}

public interface IScanProbe
{
    string Name { get; }
    Task RunAsync(ScanContext context, CancellationToken cancellationToken);
}
