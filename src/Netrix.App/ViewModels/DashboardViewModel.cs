using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Netrix.App.Services;
using Netrix.Core.Models;
using Netrix.Discovery.Monitoring;

namespace Netrix.App.ViewModels;

/// <summary>Coloured shortcut tile on the dashboard.</summary>
public sealed record QuickTool(string Line1, string Line2, Geometry Icon, Brush Color, object Page);

/// <summary>Progress ring: a percentage (null = no data yet) with its label.</summary>
public sealed record RingStat(string Label, double? Percent, string Hint)
{
    public string Text => Percent is { } p ? $"{p:0}%" : "—";
    public Brush Color => Percent switch
    {
        null => DashboardViewModel.Tint("#C9D3E0"),
        < 50 => DashboardViewModel.Tint("#DC3B3B"),
        < 80 => DashboardViewModel.Tint("#E08600"),
        _ => DashboardViewModel.Tint(Label is "Network health" or "Identified" ? "#17A35A" : "#1D6FE8"),
    };
}

public sealed record TypeCount(string Label, DeviceKind Kind, int Count);

public sealed record ActivityRow(string Text, string When, ActivityKind Kind);

public sealed record DeviceLine(string Ip, string Name, string Type, DeviceKind Kind, string Status, string StatusKind);

/// <summary>Home page: quick tools, network overview, health rings, recent activity and the devices from the last scan.</summary>
public sealed partial class DashboardViewModel : ObservableObject
{
    private readonly ScannerViewModel _scanner;
    private readonly MonitorViewModel _monitor;
    private readonly ActivityLog _activity;
    private readonly DispatcherTimer _timer;

    public DashboardViewModel(AppState app, ScannerViewModel scanner, MonitorViewModel monitor, ActivityLog activity)
    {
        App = app;
        _scanner = scanner;
        _monitor = monitor;
        _activity = activity;
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background, (_, _) => Refresh(), Dispatcher.CurrentDispatcher);
        _activity.Entries.CollectionChanged += (_, _) => { if (IsActive) Refresh(); };
    }

    public AppState App { get; }
    public string Title => "Dashboard";

    /// <summary>Set by the main view model: opens another page.</summary>
    public Action<object>? Navigate { get; set; }

    public ObservableCollection<QuickTool> QuickTools { get; } = [];
    public ObservableCollection<TypeCount> Types { get; } = [];
    public ObservableCollection<RingStat> Rings { get; } = [];
    public ObservableCollection<ActivityRow> Activity { get; } = [];
    public ObservableCollection<DeviceLine> Devices { get; } = [];

    [ObservableProperty] private int _onlineCount;
    [ObservableProperty] private int _offlineCount;
    [ObservableProperty] private int _unknownCount;
    [ObservableProperty] private string _statusSource = "";
    [ObservableProperty] private string _lastScanText = "";
    [ObservableProperty] private bool _hasDevices;
    [ObservableProperty] private bool _hasActivity;
    [ObservableProperty] private int _totalDevices;

    /// <summary>True while the dashboard is on screen; the refresh timer only runs then.</summary>
    public bool IsActive
    {
        get => _timer.IsEnabled;
        set
        {
            if (value == _timer.IsEnabled) return;
            _timer.IsEnabled = value;
            if (value) Refresh();
        }
    }

    public void AddTool(string line1, string line2, string icon, string color, object page) =>
        QuickTools.Add(new QuickTool(line1, line2, Geometry.Parse(icon), Tint(color), page));

    [RelayCommand]
    private void Open(object? page)
    {
        if (page is not null) Navigate?.Invoke(page);
    }

    [RelayCommand] private void OpenScanner() => Navigate?.Invoke(_scanner);
    [RelayCommand] private void OpenMonitor() => Navigate?.Invoke(_monitor);

    [RelayCommand]
    private void ScanNow()
    {
        Navigate?.Invoke(_scanner);
        if (_scanner.StartScanCommand.CanExecute(null)) _scanner.StartScanCommand.Execute(null);
    }

    [RelayCommand]
    private void WatchScanResults()
    {
        if (_monitor.AddFromScanCommand.CanExecute(null)) _monitor.AddFromScanCommand.Execute(null);
        if (_monitor.StartCommand.CanExecute(null)) _monitor.StartCommand.Execute(null);
        Navigate?.Invoke(_monitor);
    }

    public void Refresh()
    {
        var now = DateTime.Now;
        var scanned = _scanner.Devices.ToList();
        var watched = _monitor.Hosts.GroupBy(h => h.Ip).ToDictionary(g => g.Key, g => g.First().Status);

        // Device families from the last scan.
        int Count(Func<DeviceKind, bool> f) => scanned.Count(d => f(d.Device.Kind));
        Sync(Types,
        [
            new("PCs", DeviceKind.Computer, Count(k => k is DeviceKind.Computer or DeviceKind.Printer)),
            new("CCTV", DeviceKind.IpCamera, Count(k => k is DeviceKind.IpCamera or DeviceKind.Nvr or DeviceKind.Dvr)),
            new("Access", DeviceKind.Biometric, Count(k => k == DeviceKind.Biometric)),
            new("Alarm", DeviceKind.AlarmPanel, Count(k => k is DeviceKind.AlarmPanel or DeviceKind.IotDevice)),
            new("Network", DeviceKind.Router, Count(k => k is DeviceKind.Router or DeviceKind.Switch or DeviceKind.AccessPoint or DeviceKind.Firewall)),
        ]);
        TotalDevices = scanned.Count;

        // Online / offline: from the monitor when it watches anything, else what the last scan saw.
        if (watched.Count > 0)
        {
            OnlineCount = watched.Values.Count(s => s is HostStatus.Up or HostStatus.Slow);
            OfflineCount = watched.Values.Count(s => s == HostStatus.Down);
            UnknownCount = watched.Values.Count(s => s == HostStatus.Waiting);
            StatusSource = _monitor.IsRunning ? $"Live · {watched.Count} devices watched" : $"Monitor paused · {watched.Count} watched";
        }
        else
        {
            OnlineCount = scanned.Count;
            OfflineCount = 0;
            UnknownCount = scanned.Count(d => d.Device.Kind == DeviceKind.Unknown);
            StatusSource = scanned.Count > 0 ? "Seen in the last scan · not watched" : "No scan yet";
        }

        LastScanText = _scanner.LastScanAt is { } at
            ? $"Last scan {ActivityLog.Ago(at, now)} · {scanned.Count} devices"
            : _scanner.IsScanning ? "Scanning…" : "No scan yet this session";

        // Rings.
        var hosts = _monitor.Hosts.Where(h => h.Status != HostStatus.Waiting).ToList();
        double? health = hosts.Count == 0 ? null : 100.0 * hosts.Count(h => h.Status is HostStatus.Up or HostStatus.Slow) / hosts.Count;
        var pinged = _monitor.Hosts.Where(h => h.Host.Sent > 0).ToList();
        double? replies = pinged.Count == 0 ? null : 100 - pinged.Average(h => h.Host.LossPercent);
        double? identified = scanned.Count == 0 ? null : 100.0 * scanned.Count(d => d.Device.Kind != DeviceKind.Unknown) / scanned.Count;
        double? disk = null;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
            if (drive.IsReady && drive.TotalSize > 0) disk = 100.0 * drive.AvailableFreeSpace / drive.TotalSize;
        }
        catch (IOException) { }
        Sync(Rings,
        [
            new("Network health", health, health is null ? "Watch devices in Network monitor to see this" : "Watched devices that answer pings"),
            new("Ping replies", replies, replies is null ? "No pings sent yet" : "Pings answered by watched devices"),
            new("Identified", identified, identified is null ? "Run a scan to see this" : "Scanned devices with a known type"),
            new("Storage free", disk, "Free space on the Windows drive"),
        ]);

        // Activity.
        Sync(Activity, _activity.Entries.Take(30).Select(e => new ActivityRow(e.Text, ActivityLog.Ago(e.At, now), e.Kind)).ToList());
        HasActivity = Activity.Count > 0;

        // Devices: security gear first, then by IP.
        var lines = scanned
            .OrderBy(d => d.Device.Kind switch
            {
                DeviceKind.Router or DeviceKind.Firewall => 0,
                DeviceKind.Nvr or DeviceKind.Dvr => 1,
                DeviceKind.IpCamera or DeviceKind.Biometric or DeviceKind.AlarmPanel => 2,
                DeviceKind.Unknown => 9,
                _ => 5,
            })
            .ThenBy(d => d.IpSort)
            .Take(40)
            .Select(d =>
            {
                var (status, kind) = watched.TryGetValue(d.Ip, out var s)
                    ? s switch
                    {
                        HostStatus.Up => ("Online", "ok"),
                        HostStatus.Slow => ("Slow", "warn"),
                        HostStatus.Down => ("Offline", "bad"),
                        _ => ("Checking", "idle"),
                    }
                    : ("Seen", "seen");
                return new DeviceLine(d.Ip, d.Title, DeviceRow.KindLabel(d.Device.Kind), d.Device.Kind, status, kind);
            })
            .ToList();
        Sync(Devices, lines);
        HasDevices = Devices.Count > 0;
    }

    /// <summary>Replaces the items only when something changed, so the lists don't flicker every refresh.</summary>
    private static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> items)
    {
        if (target.SequenceEqual(items)) return;
        target.Clear();
        foreach (var i in items) target.Add(i);
    }

    private static readonly Dictionary<string, SolidColorBrush> Brushes = [];

    internal static SolidColorBrush Tint(string hex)
    {
        if (Brushes.TryGetValue(hex, out var b)) return b;
        b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return Brushes[hex] = b;
    }
}
