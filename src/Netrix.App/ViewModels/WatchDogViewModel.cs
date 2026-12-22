using System.Collections.ObjectModel;
using System.Net;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Netrix.App.Services;
using Netrix.Discovery.Adapters;
using Netrix.Discovery.Monitoring;

namespace Netrix.App.ViewModels;

/// <summary>One line in WatchDog's change log.</summary>
public sealed record WatchEventRow(WatchEvent Event, string Title, string Text, string Severity)
{
    public string Time => Event.At.LocalDateTime.ToString("HH:mm:ss");
    public string Day => Event.At.LocalDateTime.Date == DateTime.Today ? "" : Event.At.LocalDateTime.ToString("d MMM");
    public string Ip => Event.Ip.ToString();
    public string Mac => Event.Mac;
}

/// <summary>One device WatchDog knows about.</summary>
public sealed record WatchDeviceRow(string Ip, string Mac, string Name, string Since, bool Present);

/// <summary>
/// WatchDog: sweeps the scanner's network every few seconds (ARP, no Npcap needed) and reports
/// what changed: new devices, IP changes, swapped devices, IP conflicts, a changed router MAC,
/// devices leaving and coming back. Alerts also go to the dashboard's recent activity.
/// </summary>
public sealed partial class WatchDogViewModel : ObservableObject
{
    private const int MaxEvents = 500;
    private readonly ScannerViewModel _scanner;
    private readonly ActivityLog _activity;
    private readonly SettingsStore _settings;
    private readonly WatchDogTracker _tracker = new();
    private CancellationTokenSource? _cts;
    private string? _network;
    private bool _silent;
    private bool _demo;

    public WatchDogViewModel(ScannerViewModel scanner, ActivityLog activity, SettingsStore settings)
    {
        _scanner = scanner;
        _activity = activity;
        _settings = settings;
        _intervalSeconds = Math.Clamp(settings.Current.WatchDogIntervalSeconds, 10, 3600);
        _autoStart = settings.Current.WatchDogAutoStart;
    }

    public ObservableCollection<WatchEventRow> Events { get; } = [];
    public ObservableCollection<WatchDeviceRow> Devices { get; } = [];
    public IReadOnlyList<int> Intervals { get; } = [15, 30, 60, 300];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(StateText))] private bool _isRunning;
    [ObservableProperty] private int _intervalSeconds;
    [ObservableProperty] private bool _autoStart;
    [ObservableProperty] private string _status = "Off. Press Start to watch this network for changes.";
    [ObservableProperty] private int _unseen;
    [ObservableProperty] private bool _hasEvents;
    [ObservableProperty] private bool _alertsOnly;

    public string StateText => IsRunning ? "Watching" : "Off";

    partial void OnIntervalSecondsChanged(int value)
    {
        _settings.Current.WatchDogIntervalSeconds = value;
        _settings.Save();
    }

    partial void OnAutoStartChanged(bool value)
    {
        _settings.Current.WatchDogAutoStart = value;
        _settings.Save();
    }

    partial void OnAlertsOnlyChanged(bool value) => RefreshEvents();

    private readonly List<WatchEventRow> _all = [];

    /// <summary>The page is open: alerts are seen.</summary>
    public void MarkSeen() => Unseen = 0;

    [RelayCommand]
    private void Toggle()
    {
        if (IsRunning) Stop();
        else Start();
    }

    public void Start()
    {
        if (IsRunning) return;
        if (_scanner.SelectedAdapter is null)
        {
            Status = "Choose a network adapter on the Network scanner page first.";
            return;
        }
        _cts = new CancellationTokenSource();
        IsRunning = true;
        _ = LoopAsync(_cts.Token);
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
        IsRunning = false;
        Status = $"Stopped. {_tracker.Count} devices were known.";
    }

    [RelayCommand]
    private void Clear()
    {
        _all.Clear();
        RefreshEvents();
        Unseen = 0;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var id = _scanner.SelectedAdapter?.Id;
            // Read the adapter again each time: the laptop may have moved to another site since the scanner looked.
            var temporary = _scanner.TempIps.Select(t => t.Address).ToHashSet();
            var adapter = await Task.Run(() => NetworkAdapters.List().FirstOrDefault(a => a.Id == id));
            if (adapter is not null) adapter = adapter with { Addresses = [.. adapter.Addresses.Where(a => !temporary.Contains(a.Address.ToString()))] };
            if (adapter is null) { Status = "No network adapter selected on the scanner page."; }
            else if (!adapter.IsUp || adapter.Addresses.Count == 0) { Status = $"{adapter.Name} isn't connected. Waiting for the network…"; }
            else
            {
                var network = adapter.Id + " " + Subnets(adapter);
                if (network != _network)
                {
                    _tracker.Reset();
                    _network = network;
                    Status = $"Taking a first look at {Subnets(adapter)}…";
                }
                try
                {
                    var sweep = await ArpSnapshot.TakeAsync(adapter, ct);
                    sweep.AddRange(await ArpSnapshot.RecheckChangedAsync(sweep, _tracker.MacAt, ct));
                    if (ct.IsCancellationRequested) break;
                    AddRange(_tracker.Update(sweep, adapter.Gateways, DateTimeOffset.Now));
                    RefreshDevices();
                    if (sweep.Count == 0 && _tracker.Count > 1)
                    {
                        Status = $"Nothing on {Subnets(adapter)} answers. Check this PC's cable or Wi-Fi. Checked {DateTime.Now:HH:mm:ss}.";
                        if (!_silent) _activity.Add(ActivityKind.Warning, "WatchDog: nothing on the network answers. Check this PC's cable or Wi-Fi.");
                        _silent = true;
                    }
                    else
                    {
                        _silent = false;
                        Status = $"Watching {_tracker.Count} devices on {Subnets(adapter)} · checked {DateTime.Now:HH:mm:ss}, every {Every(IntervalSeconds)}";
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { Status = "Sweep failed: " + ex.Message; }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(IntervalSeconds), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>--demo: a short history of changes on the sample network.</summary>
    public void LoadDemo()
    {
        var now = DateTimeOffset.Now;
        static IPAddress A(string s) => IPAddress.Parse(s);
        string MacAt(string ip, string fallback) => _scanner.Devices.FirstOrDefault(d => d.Ip == ip)?.Mac ?? fallback;
        var history = new List<(WatchEvent E, string? Name)>
        {
            (new(now.AddMinutes(-52), WatchEventKind.NewDevice, A("192.168.1.77"), "1E:26:9B:60:D0:77"), null),
            (new(now.AddMinutes(-40), WatchEventKind.Left, A("192.168.1.201"), MacAt("192.168.1.201", "00:17:61:10:20:30")), null),
            (new(now.AddMinutes(-37), WatchEventKind.Back, A("192.168.1.201"), MacAt("192.168.1.201", "00:17:61:10:20:30")), null),
            (new(now.AddMinutes(-12), WatchEventKind.IpChanged, A("192.168.1.112"), "00:1D:94:0A:22:51", OldIp: A("192.168.1.40")), null),
            (new(now.AddMinutes(-3), WatchEventKind.IpConflict, A("192.168.1.108"), "3C:EF:8C:00:00:02", OldMac: MacAt("192.168.1.108", "3C:EF:8C:00:00:01")), null),
        };
        _demo = true; // sample events stay out of the real activity log
        AddRange([.. history.Select(h => h.E)]);
        Unseen = 3;
        Status = "Demo: sample changes on 192.168.1.0/24";
        foreach (var d in _scanner.Devices.Where(d => d.Mac is not null))
            Devices.Add(new WatchDeviceRow(d.Ip, d.Mac!, NameOf(d.Mac!), now.AddHours(-1).LocalDateTime.ToString("HH:mm"), true));
    }

    private static string Subnets(NetworkAdapterInfo a) => string.Join(", ", a.Addresses.Select(ArpSnapshot.Watched).Distinct());
    private static string Every(int s) => s < 60 ? $"{s} s" : $"{s / 60} min";

    /// <summary>Shows one sweep's events. The list and the activity file are updated once, however many there are.</summary>
    private void AddRange(IReadOnlyList<WatchEvent> events)
    {
        if (events.Count == 0) return;
        var lines = new List<(WatchEventKind Event, ActivityKind Kind, string Text)>();
        foreach (var e in events)
        {
            var (row, kind) = Describe(e);
            _all.Insert(0, row);
            lines.Add((e.Kind, kind, row.Text));
            if (e.Kind is not WatchEventKind.Back) Unseen++;
        }
        if (_all.Count > MaxEvents) _all.RemoveRange(MaxEvents, _all.Count - MaxEvents);
        RefreshEvents();
        if (_demo) return;
        // A dead switch is one line on the dashboard, not fifty. Alarms are always listed one by one.
        _activity.AddRange([.. lines.GroupBy(l => l.Event).SelectMany(g =>
            g.Count() > 5 && (g.Key is WatchEventKind.Left or WatchEventKind.Back or WatchEventKind.NewDevice)
                ? new[] { (g.First().Kind, $"WatchDog: {g.Count()} devices {(g.Key switch { WatchEventKind.Left => "stopped answering", WatchEventKind.Back => "answer again", _ => "joined the network" })}") }
                : g.Select(l => (l.Kind, $"WatchDog: {l.Text}")))]);
    }

    private (WatchEventRow Row, ActivityKind Kind) Describe(WatchEvent e)
    {
        var name = NameOf(e.Mac);
        var oldName = e.OldMac is null ? null : NameOf(e.OldMac);
        var (title, text, severity, kind) = e.Kind switch
        {
            WatchEventKind.NewDevice => ("New device", $"{name} joined on {e.Ip}", "info", ActivityKind.Info),
            WatchEventKind.IpChanged => ("IP changed", $"{name} moved {e.OldIp} → {e.Ip}", "warn", ActivityKind.Warning),
            WatchEventKind.DeviceReplaced => ("Different device on IP", $"{e.Ip} was {oldName}, now {name}", "bad", ActivityKind.Danger),
            WatchEventKind.IpConflict => ("IP conflict", $"{e.Ip} is used by both {oldName} and {name}", "bad", ActivityKind.Danger),
            WatchEventKind.GatewayChanged => ("Router MAC changed", $"Router {e.Ip} now answers from {e.Mac} (was {e.OldMac}). A new router, or a device pretending to be it.", "bad", ActivityKind.Danger),
            WatchEventKind.Left => ("Went offline", $"{name} ({e.Ip}) stopped answering", "warn", ActivityKind.Warning),
            _ => ("Back online", $"{name} ({e.Ip}) answers again", "ok", ActivityKind.Success),
        };
        return (new WatchEventRow(e, title, text, severity), kind);
    }

    private void RefreshEvents()
    {
        Events.Clear();
        foreach (var row in _all.Where(r => !AlertsOnly || r.Severity is "bad" or "warn")) Events.Add(row);
        HasEvents = Events.Count > 0;
    }

    private void RefreshDevices()
    {
        Devices.Clear();
        foreach (var d in _tracker.Devices)
            Devices.Add(new WatchDeviceRow(d.Ip.ToString(), d.Mac, NameOf(d.Mac),
                d.Present ? d.FirstSeen.LocalDateTime.ToString("HH:mm") : "offline since " + d.LastSeen.LocalDateTime.ToString("HH:mm"), d.Present));
    }

    /// <summary>The best name the last scan gave this MAC, else the MAC itself.</summary>
    private string NameOf(string mac)
    {
        var row = _scanner.Devices.FirstOrDefault(d => string.Equals(d.Mac, mac, StringComparison.OrdinalIgnoreCase));
        if (row is null) return mac;
        if (row.NameText is { } n && n != "–") return row.Manufacturer is { } m && m != "–" && !n.Contains(m, StringComparison.OrdinalIgnoreCase) && !row.IsThisComputer ? $"{m} {n}" : n;
        return row.Manufacturer != "–" ? $"{row.Manufacturer} device ({mac})" : mac;
    }
}
