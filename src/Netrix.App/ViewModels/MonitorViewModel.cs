using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Netrix.App.Services;
using Netrix.Core;
using Netrix.Core.Export;
using Netrix.Data;
using Netrix.Discovery.Monitoring;

namespace Netrix.App.ViewModels;

/// <summary>One watched device as shown in the grid; <see cref="Refresh"/> after each round.</summary>
public sealed partial class MonitorRow(MonitoredHost host) : ObservableObject
{
    public MonitoredHost Host { get; } = host;

    public string Name
    {
        get => Host.Name;
        set { Host.Name = value; OnPropertyChanged(); }
    }
    public string Ip => Host.Ip.ToString();
    public string? MovedFrom => Host.Ip.Equals(Host.AddedIp) ? null : $"was {Host.AddedIp}";
    public string Mac => Host.Mac ?? "—";
    public HostStatus Status => Host.Status;
    public string StatusText => Host.Status switch
    {
        HostStatus.Up => "Online",
        HostStatus.Slow => "Slow",
        HostStatus.Down => "Offline",
        _ => "Waiting",
    };
    public string SinceText => Host.Status == HostStatus.Waiting ? "" : HostMonitor.Describe(DateTime.Now - Host.StatusSince);
    public string LastText => Host.LastMs is { } ms ? $"{ms} ms" : Host.Sent == 0 ? "—" : "no reply";
    public string AvgText => Host.AvgMs is { } a ? $"{a:0} ms" : "—";
    public string RangeText => Host.MinMs is { } min ? $"{min}–{Host.MaxMs} ms" : "—";
    public string LossText => Host.Sent == 0 ? "—" : $"{Host.LossPercent:0.#} %";
    public int Drops => Host.Drops;
    public IReadOnlyList<int?> History => Host.History;

    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed record MonitorEventRow(DateTime At, MonitorEventKind Kind, string Name, string Message)
{
    public string Time => At.ToString("HH:mm:ss");
    public string KindText => Kind switch
    {
        MonitorEventKind.Offline => "Offline",
        MonitorEventKind.Online => "Back online",
        MonitorEventKind.Slow => "Slow",
        MonitorEventKind.Recovered => "Normal again",
        MonitorEventKind.IpChanged => "IP changed",
        _ => "Different device",
    };
    public bool IsBad => Kind is MonitorEventKind.Offline or MonitorEventKind.IpChanged or MonitorEventKind.MacChanged;
}

/// <summary>Bulk live ping: watches many devices and logs when they drop, return, slow down or move.</summary>
public sealed partial class MonitorViewModel : ObservableObject
{
    private const int MaxEvents = 1000;
    private readonly HostMonitor _monitor = new(new SystemMonitorNetwork());
    private readonly AppState _app;
    private readonly ScannerViewModel _scanner;
    private readonly SiteRepository _repo;
    private readonly ActivityLog _activity;
    private readonly string _store = Path.Combine(AppPaths.DataDirectory, "monitor.json");
    private CancellationTokenSource? _run;

    public MonitorViewModel(AppState app, ScannerViewModel scanner, SiteRepository repo, ActivityLog activity)
    {
        _activity = activity;
        _app = app;
        _scanner = scanner;
        _repo = repo;
        _monitor.Changed += e => Application.Current?.Dispatcher.InvokeAsync(() => OnChanged(e));
        HostsView = CollectionViewSource.GetDefaultView(Hosts);
        HostsView.Filter = o => !ProblemsOnly || o is MonitorRow { Status: HostStatus.Down or HostStatus.Slow } || o is MonitorRow { MovedFrom: not null };
        Hosts.CollectionChanged += (_, _) => { UpdateCounts(); OnPropertyChanged(nameof(IsEmpty)); };
        Load();
    }

    public string Title => "Network monitor";

    public ObservableCollection<MonitorRow> Hosts { get; } = [];
    public ICollectionView HostsView { get; }
    public ObservableCollection<MonitorEventRow> Events { get; } = [];
    public bool IsEmpty => Hosts.Count == 0;

    public IReadOnlyList<int> IntervalChoices { get; } = [1, 2, 5, 10, 30, 60];

    [ObservableProperty] private string _addText = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(LiveText))] private int _intervalSeconds = 2;
    [ObservableProperty] private int _timeoutMs = 1000;
    [ObservableProperty] private int _failThreshold = 3;
    [ObservableProperty] private int _slowMs = 150;
    [ObservableProperty] private bool _findMoved = true;
    [ObservableProperty] private bool _soundOnChange = true;
    [ObservableProperty] private bool _problemsOnly;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(LiveText))] private bool _isRunning;
    [ObservableProperty] private bool _isPinging;
    [ObservableProperty] private int _onlineCount;
    [ObservableProperty] private int _offlineCount;
    [ObservableProperty] private int _slowCount;
    [ObservableProperty] private int _changeCount;
    [ObservableProperty] private int _rounds;
    [ObservableProperty] private string? _message;
    [ObservableProperty] private bool _messageIsError;

    public string LiveText => IsRunning ? $"Live · every {IntervalSeconds} s" : "Paused";

    partial void OnProblemsOnlyChanged(bool value) => HostsView.Refresh();

    // ---- Adding ---------------------------------------------------------------------------

    [RelayCommand]
    private void Add()
    {
        var (hosts, errors) = MonitorTargets.Parse(AddText);
        var added = AddHosts(hosts.Select(h => (h.Ip, h.Name, (string?)null)));
        AddText = errors.Count == 0 ? "" : string.Join(", ", errors);
        Show(errors.Count == 0
            ? $"Added {added} device{S(added)}."
            : $"Added {added}. Couldn't read: {string.Join(", ", errors.Take(5))} (use an IP, a range like 192.168.1.10-40, or a block like 192.168.1.0/24 up to 1024 addresses).",
            errors.Count > 0);
    }

    [RelayCommand]
    private void AddFromScan()
    {
        if (_scanner.Devices.Count == 0)
        {
            Show("Run a scan on the Network scanner page first.", true);
            return;
        }
        var added = AddHosts(_scanner.Devices.Select(r => (r.Device.Ip, NameOf(r.Device.Hostname, r.Device.Brand, r.Device.Model, r.Device.Kind.ToString()), r.Device.Mac)));
        Show($"Added {added} device{S(added)} from the scan results.", false);
    }

    [RelayCommand]
    private async Task AddFromSiteAsync()
    {
        if (_app.ActiveSite is not { } active || await _repo.GetSiteAsync(active.Id) is not { } site)
        {
            Show("Choose an active site first.", true);
            return;
        }
        var list = site.Devices
            .Where(d => IPAddress.TryParse(d.IpAddress, out _))
            .Select(d => (IPAddress.Parse(d.IpAddress!), NameOf(d.DisplayName, d.Brand, d.Model, d.Kind.ToString()), d.MacAddress))
            .ToList();
        var added = AddHosts(list);
        Show(list.Count == 0 ? $"{site.Name} has no saved devices yet." : $"Added {added} device{S(added)} from {site.Name}.", list.Count == 0);
    }

    private int AddHosts(IEnumerable<(IPAddress Ip, string? Name, string? Mac)> items)
    {
        var known = Hosts.Select(h => h.Host.Ip).ToHashSet();
        var added = 0;
        foreach (var (ip, name, mac) in items)
        {
            if (!known.Add(ip)) continue;
            var host = new MonitoredHost(string.IsNullOrWhiteSpace(name) ? ip.ToString() : name, ip, string.IsNullOrWhiteSpace(mac) ? null : mac);
            _monitor.Add(host);
            Hosts.Add(new MonitorRow(host));
            added++;
        }
        if (added > 0) Save();
        return added;
    }

    private static string? NameOf(params string?[] parts)
    {
        if (!string.IsNullOrWhiteSpace(parts[0])) return parts[0];
        var brandModel = string.Join(" ", parts[1..3].Where(p => !string.IsNullOrWhiteSpace(p)));
        return brandModel.Length > 0 ? brandModel : parts[3] is "Unknown" ? null : parts[3];
    }

    [RelayCommand]
    private void Remove(System.Collections.IList? selected)
    {
        var rows = selected?.OfType<MonitorRow>().ToList() ?? [];
        foreach (var r in rows)
        {
            _monitor.Remove(r.Host);
            Hosts.Remove(r);
        }
        if (rows.Count > 0) Save();
    }

    [RelayCommand]
    private void ClearAll()
    {
        if (Hosts.Count == 0) return;
        if (!Views.Dialog.Confirm($"Stop watching all {Hosts.Count} devices?", "The list and its ping history are cleared. The event log stays.", "Clear all", Views.DialogKind.Question)) return;
        _monitor.Clear();
        Hosts.Clear();
        Save();
    }

    [RelayCommand]
    private void ResetStats()
    {
        foreach (var r in Hosts) { r.Host.ResetStats(); r.Refresh(); }
        Events.Clear();
        ChangeCount = 0;
        Rounds = 0;
    }

    // ---- Running --------------------------------------------------------------------------

    [RelayCommand]
    private async Task StartAsync()
    {
        if (IsRunning || Hosts.Count == 0) return;
        ApplySettings();
        IsRunning = true;
        _run = new CancellationTokenSource();
        var ct = _run.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var started = DateTime.Now;
                await RoundAsync(ct);
                var wait = TimeSpan.FromSeconds(IntervalSeconds) - (DateTime.Now - started);
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            IsRunning = false;
            IsPinging = false;
        }
    }

    [RelayCommand]
    private void Stop() => _run?.Cancel();

    [RelayCommand]
    private async Task PingOnceAsync()
    {
        if (IsRunning || IsPinging || Hosts.Count == 0) return;
        ApplySettings();
        await RoundAsync(CancellationToken.None);
        IsPinging = false;
    }

    private async Task RoundAsync(CancellationToken ct)
    {
        IsPinging = true;
        await _monitor.TickAsync(ct);
        Rounds++;
        foreach (var r in Hosts) r.Refresh();
        UpdateCounts();
        if (ProblemsOnly) HostsView.Refresh();
    }

    partial void OnIntervalSecondsChanged(int value) => ApplySettings();
    partial void OnTimeoutMsChanged(int value) => ApplySettings();
    partial void OnFailThresholdChanged(int value) => ApplySettings();
    partial void OnSlowMsChanged(int value) => ApplySettings();
    partial void OnFindMovedChanged(bool value) => ApplySettings();

    private void ApplySettings()
    {
        _monitor.Interval = TimeSpan.FromSeconds(Math.Max(1, IntervalSeconds));
        _monitor.TimeoutMs = Math.Clamp(TimeoutMs, 100, 5000);
        _monitor.FailThreshold = Math.Clamp(FailThreshold, 1, 20);
        _monitor.SlowMs = Math.Clamp(SlowMs, 5, 5000);
        _monitor.FindMoved = FindMoved;
    }

    private void OnChanged(MonitorEvent e)
    {
        Events.Insert(0, new MonitorEventRow(e.At, e.Kind, e.Host.Name, e.Message));
        while (Events.Count > MaxEvents) Events.RemoveAt(Events.Count - 1);
        if (e.Kind is MonitorEventKind.Offline or MonitorEventKind.Online or MonitorEventKind.IpChanged or MonitorEventKind.MacChanged)
            _activity.Add(e.Kind switch
            {
                MonitorEventKind.Offline => ActivityKind.Danger,
                MonitorEventKind.Online => ActivityKind.Success,
                _ => ActivityKind.Warning,
            }, e.Message);
        if (e.Kind is MonitorEventKind.IpChanged or MonitorEventKind.MacChanged)
        {
            ChangeCount++;
            Save();
        }
        if (!SoundOnChange) return;
        if (e.Kind is MonitorEventKind.Offline or MonitorEventKind.IpChanged or MonitorEventKind.MacChanged) System.Media.SystemSounds.Exclamation.Play();
        else if (e.Kind == MonitorEventKind.Online) System.Media.SystemSounds.Asterisk.Play();
    }

    private void UpdateCounts()
    {
        OnlineCount = Hosts.Count(h => h.Status is HostStatus.Up or HostStatus.Slow);
        OfflineCount = Hosts.Count(h => h.Status == HostStatus.Down);
        SlowCount = Hosts.Count(h => h.Status == HostStatus.Slow);
    }

    // ---- Export and storage ---------------------------------------------------------------

    [RelayCommand]
    private void Export()
    {
        if (Hosts.Count == 0) return;
        var dialog = new SaveFileDialog { Filter = "Excel workbook (*.xlsx)|*.xlsx", FileName = $"Network monitor {DateTime.Now:yyyy-MM-dd HHmm}.xlsx" };
        if (dialog.ShowDialog() != true) return;
        try
        {
            XlsxWriter.Write(dialog.FileName,
            [
                new XlsxSheet("Devices", ["Name", "IP", "Added as", "MAC", "Status", "For", "Last", "Average", "Min–max", "Loss", "Drops", "Sent"],
                    Hosts.Select(h => new object?[] { h.Name, h.Ip, h.Host.AddedIp.ToString(), h.Mac, h.StatusText, h.SinceText, h.LastText, h.AvgText, h.RangeText, h.LossText, h.Drops, h.Host.Sent }).ToList()),
                new XlsxSheet("Events", ["Time", "Event", "Device", "Detail"],
                    Events.Select(e => new object?[] { e.At.ToString("yyyy-MM-dd HH:mm:ss"), e.Kind.ToString(), e.Name, e.Message }).ToList()),
            ]);
            Show("Saved " + Path.GetFileName(dialog.FileName), false);
        }
        catch (IOException ex)
        {
            Show("Couldn't save: " + ex.Message, true);
        }
    }

    private sealed record Saved(string Name, string Ip, string? Mac);

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_store)!);
            File.WriteAllText(_store, JsonSerializer.Serialize(Hosts.Select(h => new Saved(h.Name, h.Ip, h.Host.Mac))));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_store)) return;
            var list = JsonSerializer.Deserialize<List<Saved>>(File.ReadAllText(_store)) ?? [];
            foreach (var s in list)
            {
                if (!IPAddress.TryParse(s.Ip, out var ip)) continue;
                var host = new MonitoredHost(s.Name, ip, s.Mac);
                _monitor.Add(host);
                Hosts.Add(new MonitorRow(host));
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private void Show(string text, bool isError)
    {
        Message = text;
        MessageIsError = isError;
    }

    private static string S(int n) => n == 1 ? "" : "s";
}
