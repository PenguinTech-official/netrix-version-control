using System.Collections.ObjectModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Netrix.Discovery.Adapters;
using Netrix.Discovery.Tools;

namespace Netrix.App.ViewModels.Tools;

/// <summary>Base for the small tools: a title, an output log and a cancellable run.</summary>
public abstract partial class ToolPanel : ObservableObject
{
    private CancellationTokenSource? _cts;

    public abstract string Title { get; }

    public ObservableCollection<string> Output { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand), nameof(StopCommand))]
    private bool _isRunning;

    [ObservableProperty] private string? _summary;

    private bool CanRun() => !IsRunning;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunAsync()
    {
        _cts = new CancellationTokenSource();
        IsRunning = true;
        Output.Clear();
        Summary = null;
        try
        {
            await RunCoreAsync(_cts.Token);
        }
        catch (OperationCanceledException)
        {
            Write("Stopped.");
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.HostNotFound)
        {
            Write("Can't find that host name.");
        }
        catch (Exception ex) when (ex is SocketException or PingException or ArgumentException or FormatException or InvalidOperationException || Handles(ex))
        {
            Write(ex.InnerException?.Message ?? ex.Message);
        }
        finally
        {
            IsRunning = false;
            _cts.Dispose();
            _cts = null;
        }
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private void Stop() => _cts?.Cancel();

    protected abstract Task RunCoreAsync(CancellationToken ct);

    /// <summary>Extra exception types a tool reports as a message instead of crashing.</summary>
    protected virtual bool Handles(Exception ex) => false;

    protected void Write(string line)
    {
        void Add()
        {
            Output.Add(line);
            while (Output.Count > 1000) Output.RemoveAt(0);
        }
        if (Application.Current?.Dispatcher.CheckAccess() == false) Application.Current.Dispatcher.Invoke(Add);
        else Add();
    }
}

public sealed partial class PingPanel : ToolPanel
{
    public override string Title => "Ping";

    [ObservableProperty] private string _host = "";
    [ObservableProperty] private bool _continuous = true;
    /// <summary>When set, ping by opening this TCP port instead of ICMP (for devices and firewalls that block ping).</summary>
    [ObservableProperty] private string _tcpPort = "";

    protected override async Task RunCoreAsync(CancellationToken ct)
    {
        var target = await NetTools.ResolveAsync(Host, ct);
        if (TcpPort.Trim().Length > 0)
        {
            if (!int.TryParse(TcpPort.Trim(), out var port) || port is < 1 or > 65535) { Write("Enter a TCP port from 1 to 65535, or leave it empty for normal ping."); return; }
            await TcpPingAsync(target, port, ct);
            return;
        }
        var stats = new PingStats();
        Write($"Pinging {Host.Trim()}{(target.ToString() == Host.Trim() ? "" : $" [{target}]")}");
        using var ping = new Ping();
        try
        {
            for (var i = 0; Continuous || i < 4; i++)
            {
                if (i > 0) await Task.Delay(1000, ct);
                var reply = await ping.SendPingAsync(target, TimeSpan.FromSeconds(2), new byte[32], null, ct);
                if (reply.Status == IPStatus.Success)
                {
                    stats.Add(reply.RoundtripTime);
                    Write($"Reply from {reply.Address}: time={reply.RoundtripTime} ms TTL={reply.Options?.Ttl}");
                }
                else
                {
                    stats.Add(null);
                    Write(reply.Status == IPStatus.TimedOut ? "Request timed out." : $"No reply ({reply.Status}).");
                }
                Summary = stats.ToString();
            }
        }
        finally
        {
            Summary = stats.ToString();
        }
    }

    private async Task TcpPingAsync(IPAddress target, int port, CancellationToken ct)
    {
        var stats = new PingStats();
        Write($"TCP ping {target} port {port}");
        try
        {
            for (var i = 0; Continuous || i < 4; i++)
            {
                if (i > 0) await Task.Delay(1000, ct);
                var ms = await NetQueries.TcpPingAsync(target, port, 2000, ct);
                stats.Add(ms);
                Write(ms is null ? $"Port {port} closed or no answer." : $"Connected to {target}:{port}: time={ms} ms");
                Summary = stats.ToString();
            }
        }
        finally
        {
            Summary = stats.ToString();
        }
    }
}

public sealed partial class TracePanel : ToolPanel
{
    public override string Title => "Traceroute";

    [ObservableProperty] private string _host = "8.8.8.8";

    protected override async Task RunCoreAsync(CancellationToken ct)
    {
        var target = await NetTools.ResolveAsync(Host, ct);
        Write($"Tracing route to {target} (up to 30 hops)");
        var reached = false;
        await foreach (var hop in NetTools.TraceAsync(target, ct: ct))
        {
            var name = hop.Address is null ? null : await ReverseAsync(hop.Address, ct);
            Write(hop.Address is null
                ? $"{hop.Hop,3}   *        no reply"
                : $"{hop.Hop,3}   {hop.RoundTripMs,4} ms  {hop.Address}{(name is null ? "" : $"  ({name})")}");
            reached = hop.IsDestination;
        }
        Summary = reached ? "Trace complete." : "Destination not reached within 30 hops.";
    }

    private static async Task<string?> ReverseAsync(IPAddress ip, CancellationToken ct)
    {
        try
        {
            var entry = await Dns.GetHostEntryAsync(ip.ToString(), ct).WaitAsync(TimeSpan.FromSeconds(1), ct);
            return entry.HostName == ip.ToString() ? null : entry.HostName;
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException)
        {
            return null;
        }
    }
}

public sealed partial class PortPanel : ToolPanel
{
    public override string Title => "Port check";

    [ObservableProperty] private string _host = "";
    [ObservableProperty] private string _ports = "80, 443, 554, 8000, 37777, 4370";
    /// <summary>Also read what each open port says (web server name, SSH/FTP greeting).</summary>
    [ObservableProperty] private bool _readBanners = true;

    protected override async Task RunCoreAsync(CancellationToken ct)
    {
        if (!NetTools.TryParsePorts(Ports, out var ports))
        {
            Write("Enter ports like 80, 443, 8000-8010 (up to 1024 ports).");
            return;
        }
        var target = await NetTools.ResolveAsync(Host, ct);
        Write($"Checking {ports.Count} port(s) on {target}");

        var open = new List<int>();
        using var gate = new SemaphoreSlim(64);
        var tasks = ports.Select(async port =>
        {
            await gate.WaitAsync(ct);
            try
            {
                if (await NetTools.IsPortOpenAsync(target, port, 1500, ct))
                {
                    lock (open) open.Add(port);
                    var banner = ReadBanners ? await NetQueries.GrabBannerAsync(target, port, ct) : null;
                    Write($"{port,5}  open   {PortName(port)}{(banner is null ? "" : $"   {banner}")}");
                }
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);
        Summary = open.Count == 0 ? "No open ports found." : $"{open.Count} open: {string.Join(", ", open.Order())}";
    }

    private static string PortName(int port) => port switch
    {
        21 => "FTP", 22 => "SSH", 23 => "Telnet", 80 => "HTTP", 443 => "HTTPS", 554 => "RTSP (video)",
        3389 => "Remote Desktop", 4370 => "ZKTeco / eSSL", 8000 => "Hikvision SDK", 8080 => "HTTP alt", 8443 => "HTTPS alt",
        37777 => "Dahua / CP Plus SDK", 34567 => "XMeye DVR", 6668 => "Tuya", 9000 => "SDK / web",
        _ => "",
    };
}

public sealed partial class DnsPanel : ToolPanel
{
    public override string Title => "DNS lookup";

    [ObservableProperty] private string _query = "";

    protected override async Task RunCoreAsync(CancellationToken ct)
    {
        var q = Query.Trim();
        if (q.Length == 0) { Write("Enter a host name or IP address."); return; }
        var entry = await Dns.GetHostEntryAsync(q, ct).WaitAsync(TimeSpan.FromSeconds(8), ct);
        Write($"Name: {entry.HostName}");
        foreach (var alias in entry.Aliases) Write($"Alias: {alias}");
        foreach (var a in entry.AddressList.OrderBy(a => a.AddressFamily))
            Write($"{(a.AddressFamily == AddressFamily.InterNetwork ? "IPv4" : "IPv6")}: {a}");
        Summary = $"{entry.AddressList.Length} address(es).";
    }
}

public sealed partial class WolPanel(Func<NetworkAdapterInfo?> adapter) : ToolPanel
{
    public override string Title => "Wake-on-LAN";

    [ObservableProperty] private string _mac = "";

    protected override async Task RunCoreAsync(CancellationToken ct)
    {
        var broadcasts = adapter()?.Subnets.Select(s => s.BroadcastAddress) ?? [];
        var sent = await NetTools.WakeAsync(Mac, broadcasts, ct);
        Write($"Sent {sent} magic packet(s) to {Netrix.Core.Networking.MacAddressFormat.Normalize(Mac)}.");
        Summary = "The PC must have Wake-on-LAN turned on in its BIOS and network adapter.";
    }
}

public sealed partial class SubnetPanel : ToolPanel
{
    public override string Title => "Subnet calc";

    [ObservableProperty] private string _input = "192.168.1.64/24";

    protected override Task RunCoreAsync(CancellationToken ct)
    {
        if (!NetTools.TryDescribeSubnet(Input, out var d))
        {
            Write("Enter an IP with prefix or mask, e.g. 192.168.1.64/24 or 10.0.0.5 255.255.0.0.");
            return Task.CompletedTask;
        }
        Write($"Network        {d!.Subnet}");
        Write($"Subnet mask    {d.Mask}");
        Write($"Wildcard       {d.Wildcard}");
        Write($"First host     {d.FirstHost}");
        Write($"Last host      {d.LastHost}");
        Write($"Broadcast      {d.Broadcast}");
        Write($"Usable hosts   {d.UsableHosts:N0}");
        Write($"Type           {(d.IsPrivate ? "Private (LAN)" : "Public / other")}");
        Summary = d.Host is null ? null : $"{d.Host} is a host in {d.Subnet}.";
        return Task.CompletedTask;
    }

    partial void OnInputChanged(string value) => RunCommand.Execute(null);
}
