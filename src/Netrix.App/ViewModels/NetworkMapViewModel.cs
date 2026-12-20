using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Netrix.Core.Models;
using Netrix.Core.Networking;
using Netrix.Discovery.Monitoring;
using Netrix.Discovery.Switches;

namespace Netrix.App.ViewModels;

/// <summary>A device found on a switch port, with what the scan and the monitor know about it.</summary>
public sealed record PortDevice(string Mac, string Title, string? Ip, DeviceKind Kind, HostStatus? Monitor)
{
    public string Line => Ip is null ? $"{Title} · {Mac}" : $"{Title} · {Ip}";
    public bool IsDown => Monitor == HostStatus.Down;
    public string MonitorText => Monitor switch
    {
        HostStatus.Up => "online",
        HostStatus.Slow => "slow",
        HostStatus.Down => "OFFLINE",
        _ => "",
    };
}

public sealed partial class PortTile(SwitchPort port, IReadOnlyList<PortDevice> devices, string? uplinkTo) : ObservableObject
{
    public SwitchPort Port { get; } = port;
    public IReadOnlyList<PortDevice> Devices { get; } = devices;
    public string? UplinkTo { get; } = uplinkTo;

    /// <summary>"7" from "GigabitEthernet1/0/7", "Port 7" or "ge-0/0/7".</summary>
    public string Number => System.Text.RegularExpressions.Regex.Match(Port.Name, @"(\d+)\s*$") is { Success: true } m ? m.Groups[1].Value : Port.IfIndex.ToString();
    public bool Up => Port.Up;
    public bool Poe => Port.PoeDelivering == true;
    public bool IsUplink => UplinkTo is not null;
    public bool HasDown => Devices.Any(d => d.IsDown);
    public bool HasErrors => Port.Errors > 0;

    public string Speed => !Port.Up ? "down" : Port.SpeedMbps switch
    {
        null => "up",
        >= 1000 => $"{Port.SpeedMbps / 1000} G",
        _ => $"{Port.SpeedMbps} M",
    };

    public string What => string.Join("\n", new[] { IsUplink ? $"Uplink → {UplinkTo}" : null }
        .Concat(Devices.Select(d => (IsUplink ? "   " : "") + d.Line))
        .Where(l => l is not null)) is { Length: > 0 } text ? text : Port.Up ? "Link up, nothing learned yet" : "";

    public string MonitorText => string.Join("\n", Devices.Select(d => d.MonitorText).Where(t => t.Length > 0));

    public string Tip => $"{Port.Name}{(Port.Alias is { } a ? $" ({a})" : "")}\n{Speed}{(Poe ? " · PoE on" : "")}{(HasErrors ? $" · {Port.Errors} errors" : "")}\n{What}";

    [ObservableProperty] private bool _isSelected;
}

public sealed partial class SwitchCard(SwitchReport report, IReadOnlyList<PortTile> tiles) : ObservableObject
{
    public SwitchReport Report { get; } = report;
    public IReadOnlyList<PortTile> Tiles { get; } = tiles;
    public string Title => Report.Name ?? Report.Host.ToString();
    public string Ip => Report.Host.ToString();
    public string Model => Report.Description is { } d ? (d.Length > 70 ? d[..70] + "…" : d) : "";
    public string Summary => $"{Tiles.Count(t => t.Up)} of {Tiles.Count} ports up · {Tiles.Sum(t => t.Devices.Count)} devices";
    public string? PoeText => Report.PoeBudgetWatts is { } b ? $"PoE {Report.PoeUsedWatts ?? 0:0} / {b:0} W" : null;
    public string? Uplink => Tiles.Where(t => t.IsUplink).OrderByDescending(t => t.Port.Neighbor is not null).ThenByDescending(t => t.Port.Macs.Count).FirstOrDefault() is { } u
        ? $"Uplink: port {u.Number} → {u.UplinkTo}" : null;
    public int DownCount => Tiles.Sum(t => t.Devices.Count(d => d.IsDown));
    public string? Notes => Report.Notes.Count > 0 ? string.Join("\n", Report.Notes) : null;
}

/// <summary>
/// Network map: reads managed switches over SNMP and shows which device is on which port,
/// with link speed, PoE and the Network monitor's online / offline state.
/// </summary>
public sealed partial class NetworkMapViewModel(ScannerViewModel scanner, MonitorViewModel monitor) : ObservableObject
{
    public string Title => "Network map";
    public static DeviceKind SwitchKind => DeviceKind.Switch;

    public ObservableCollection<SwitchCard> Switches { get; } = [];
    public ObservableCollection<PortDevice> NotOnSwitch { get; } = [];

    [ObservableProperty] private string _switchHosts = "";
    [ObservableProperty] private string _community = "public";
    [ObservableProperty] private bool _useV1;
    [ObservableProperty] private string _status = "Type the managed switches' IPs (or take them from the last scan) and press Read.";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private SwitchCard? _selectedSwitch;
    [ObservableProperty] private PortTile? _selectedPort;

    public bool HasSwitches => Switches.Count > 0;

    partial void OnSelectedPortChanged(PortTile? oldValue, PortTile? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
    }

    /// <summary>Called when the page opens: fill the switch list from the scan if it's empty.</summary>
    public void OnOpened()
    {
        if (string.IsNullOrWhiteSpace(SwitchHosts)) FromScan();
        if (scanner.IsDemo && Switches.Count == 0) _ = ReadAsync();
    }

    [RelayCommand]
    private void FromScan()
    {
        var hosts = scanner.Devices.Where(r => r.Device.Kind == DeviceKind.Switch || (r.Device.OpenPorts.Contains(161) && r.Device.Kind is DeviceKind.Router or DeviceKind.AccessPoint))
            .Select(r => r.Ip).ToList();
        SwitchHosts = string.Join(", ", hosts);
        if (hosts.Count == 0) Status = "The last scan found no switches. Type their IPs; unmanaged switches can't be read.";
    }

    [RelayCommand]
    private async Task ReadAsync()
    {
        var hosts = SwitchHosts.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries)
            .Select(h => IPAddress.TryParse(h, out var ip) ? ip : null).ToList();
        if (hosts.Count == 0 || hosts.Any(h => h is null)) { Status = "Type switch IPs separated by commas, e.g. 192.168.1.4, 192.168.1.5."; return; }

        IsBusy = true;
        var reports = new List<SwitchReport>();
        var failed = new List<string>();
        try
        {
            foreach (var ip in hosts)
            {
                Status = $"Reading {ip}…";
                try
                {
                    reports.Add(scanner.IsDemo && ip!.ToString() == "192.168.1.4"
                        ? Netrix.Discovery.Model.DemoDevices.SampleSwitch()
                        : await SwitchReader.ReadAsync(ip!, Community.Trim(), UseV1));
                }
                catch (TimeoutException)
                {
                    failed.Add($"{ip}: no SNMP reply (check SNMP is on, the community name and the version)");
                }
                catch (Exception ex) when (ex is System.Net.Sockets.SocketException or FormatException)
                {
                    failed.Add($"{ip}: {ex.Message}");
                }
            }
            Build(reports);
            Status = (reports.Count > 0 ? $"Read {reports.Count} switch(es). Click a port for details." : "No switch could be read.")
                     + (failed.Count > 0 ? "\n" + string.Join("\n", failed) : "");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Build(IReadOnlyList<SwitchReport> reports)
    {
        var rows = scanner.Devices.Where(r => r.Device.Mac is not null).GroupBy(r => r.Device.Mac!).ToDictionary(g => g.Key, g => g.First());
        var monitorByIp = monitor.Hosts.GroupBy(h => h.Ip).ToDictionary(g => g.Key, g => g.First().Status);
        var monitorByMac = monitor.Hosts.Where(h => h.Host.Mac is not null).GroupBy(h => MacAddressFormat.Normalize(h.Host.Mac)!).ToDictionary(g => g.Key, g => g.First().Status);
        var switchMacs = reports.Select(r => rows.Values.FirstOrDefault(x => x.Ip == r.Host.ToString())?.Device.Mac).Where(m => m is not null).ToHashSet();
        var gatewayMac = scanner.Devices.FirstOrDefault(r => r.Tag == "gateway")?.Device.Mac;

        // Each MAC belongs to the port where it's "closest": not an uplink, fewest MACs.
        var home = new Dictionary<string, SwitchPort>();
        foreach (var port in reports.SelectMany(r => r.Ports).OrderBy(p => p.IsUplink).ThenBy(p => p.Macs.Count))
            foreach (var mac in port.Macs)
                home.TryAdd(mac, port);

        PortDevice Describe(string mac)
        {
            rows.TryGetValue(mac, out var row);
            var ip = row?.Ip;
            HostStatus? state = ip is not null && monitorByIp.TryGetValue(ip, out var s) ? s : monitorByMac.TryGetValue(mac, out var s2) ? s2 : null;
            return new PortDevice(mac, row?.Title ?? (row?.IsThisComputer == true ? "This computer" : "Unknown device"), ip, row?.Device.Kind ?? DeviceKind.Unknown, state);
        }

        Switches.Clear();
        foreach (var report in reports)
        {
            var tiles = report.Ports.Select(p =>
            {
                var devices = p.Macs.Where(m => home.TryGetValue(m, out var h) && ReferenceEquals(h, p)).Select(Describe).ToList();
                var network = devices.FirstOrDefault(d => d.Kind is DeviceKind.AccessPoint or DeviceKind.Switch or DeviceKind.Router or DeviceKind.Firewall);
                var uplinkTo = p.Neighbor?.Name
                    ?? (p.IsUplink && gatewayMac is not null && p.Macs.Contains(gatewayMac) ? "router" : null)
                    ?? (p.Macs.Any(switchMacs.Contains) ? "another switch" : null)
                    ?? (p.Macs.Count > 3 ? network?.Title ?? $"switch / AP ({p.Macs.Count} devices)" : null);
                if (uplinkTo is not null && p.Neighbor is null && devices.Count <= 3) uplinkTo = null; // an AP with a couple of clients is still an access port
                return new PortTile(p, devices, uplinkTo);
            }).ToList();
            Switches.Add(new SwitchCard(report, tiles));
        }

        var placed = home.Keys.ToHashSet();
        NotOnSwitch.Clear();
        foreach (var row in scanner.Devices.Where(r => r.Device.Mac is { } m && !placed.Contains(m) && !r.IsThisComputer && !reports.Any(rep => rep.Host.ToString() == r.Ip)))
            NotOnSwitch.Add(Describe(row.Device.Mac!));

        SelectedSwitch = Switches.FirstOrDefault();
        OnPropertyChanged(nameof(HasSwitches));
    }
}
