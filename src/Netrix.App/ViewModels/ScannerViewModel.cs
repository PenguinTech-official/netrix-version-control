using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Netrix.App.Services;
using Netrix.Core.Models;
using Netrix.Core.Networking;
using Netrix.Data;
using Netrix.Discovery;
using Netrix.Discovery.Adapters;
using Netrix.Discovery.Conflicts;
using Netrix.Discovery.Model;
using Netrix.Discovery.Probes;

namespace Netrix.App.ViewModels;

public sealed record SubnetRow(SeenSubnet Seen, IRelayCommand? AddTempIpCommand)
{
    public string Cidr => Seen.Subnet.ToString();
    public string Label => Seen switch
    {
        { IsLocal: true } => $"yours · {Seen.DeviceCount}",
        { IsLinkLocal: true } => $"link-local · {Seen.DeviceCount}",
        { DeviceCount: 0, HasDhcpServer: true } => "DHCP server only",
        _ => $"{Seen.DeviceCount} device{(Seen.DeviceCount == 1 ? "" : "s")}",
    };
    public bool CanReach => AddTempIpCommand is not null;
}

public sealed record ConflictRow(Conflict Conflict)
{
    public string Badge => Conflict.Kind switch
    {
        ConflictKind.MultipleDhcpServers => "DHCP",
        ConflictKind.DuplicateMac => "MAC",
        ConflictKind.NotActivated => "NEW",
        _ => "IP",
    };
    public bool IsCritical => Conflict.Severity == ConflictSeverity.Critical;
}

public partial class ScannerViewModel : ObservableObject
{
    private readonly OuiService _oui;
    private readonly TempIpManager _tempIps;
    private readonly AppState _app;
    private readonly SiteRepository _sites;
    private readonly SettingsStore _settings;
    private readonly ActivityLog _activity;
    private readonly ConcurrentDictionary<DiscoveredDevice, bool> _pending = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<DiscoveredDevice, DeviceRow> _rows = new(ReferenceEqualityComparer.Instance);
    private readonly DispatcherTimer _flush;
    private CancellationTokenSource? _cts;

    public ScannerViewModel(OuiService oui, TempIpManager tempIps, AppState app, SiteRepository sites, SettingsStore settings, ActivityLog activity)
    {
        _activity = activity;
        _oui = oui;
        _tempIps = tempIps;
        _app = app;
        _sites = sites;
        _settings = settings;

        DevicesView = CollectionViewSource.GetDefaultView(Devices);
        DevicesView.SortDescriptions.Add(new SortDescription(nameof(DeviceRow.IpSort), ListSortDirection.Ascending));
        DevicesView.Filter = o => Matches((DeviceRow)o);

        _flush = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => FlushPending(), Dispatcher.CurrentDispatcher);

        _extraRanges = settings.Current.ExtraRanges;
        _includeCommonDefaults = settings.Current.IncludeCommonDefaults;
        RefreshAdapters();
        NpcapAvailable = NpcapProbe.IsAvailable();
        RefreshTempIps();
    }

    public string Title => "Network scanner";

    /// <summary>When the last scan finished (null before the first one this session).</summary>
    [ObservableProperty] private DateTime? _lastScanAt;

    public ObservableCollection<NetworkAdapterInfo> Adapters { get; } = [];
    [ObservableProperty] private NetworkAdapterInfo? _selectedAdapter;

    [ObservableProperty] private string _extraRanges;
    [ObservableProperty] private bool _includeCommonDefaults;
    [ObservableProperty] private bool _useArp = true;
    [ObservableProperty] private bool _usePing = true;
    [ObservableProperty] private bool _useOnvif = true;
    [ObservableProperty] private bool _useVendor = true;
    [ObservableProperty] private bool _usePorts = true;
    [ObservableProperty] private bool _useDhcp = true;
    [ObservableProperty] private bool _usePassive = true;
    [ObservableProperty] private bool _useUpnp = true;

    [ObservableProperty] private bool _npcapAvailable;

    /// <summary>Scan options panel; folds away when a scan starts to give the table room.</summary>
    [ObservableProperty] private bool _showOptions = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartScanCommand), nameof(StopScanCommand), nameof(SaveToSiteCommand), nameof(ExportCsvCommand))]
    private bool _isScanning;

    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _statusText = "Ready. Choose an adapter and start a scan.";
    [ObservableProperty] private string? _warningsText;

    public ObservableCollection<DeviceRow> Devices { get; } = [];
    public ICollectionView DevicesView { get; }
    public ObservableCollection<SubnetRow> Subnets { get; } = [];
    public ObservableCollection<ConflictRow> Conflicts { get; } = [];
    public ObservableCollection<TempIpEntry> TempIps { get; } = [];

    [ObservableProperty] private string _filterText = "";
    [ObservableProperty] private string _filterMode = "All";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenWebCommand), nameof(CopyIpCommand), nameof(CopyMacCommand))]
    private DeviceRow? _selectedDevice;

    public int DeviceCount => Devices.Count;
    public int SeriesCount => Subnets.Count(s => s.Seen.DeviceCount > 0 || s.Seen.HasDhcpServer);
    public int ConflictCount => Conflicts.Count(c => c.Conflict.Severity != ConflictSeverity.Info);
    public int CameraCount => Devices.Count(d => Family(d.Kind) == "Cameras");
    public int BiometricCount => Devices.Count(d => Family(d.Kind) == "Access");
    public int NetworkCount => Devices.Count(d => Family(d.Kind) == "Network");
    public int ComputerCount => Devices.Count(d => Family(d.Kind) == "Computers");
    public int IotOtherCount => Devices.Count(d => Family(d.Kind) == "IoT");
    public int OtherSeriesCount => Devices.Count(d => !d.Device.IsOnLocalSubnet);
    public int VisibleCount => DevicesView.Cast<object>().Count();

    /// <summary>Filter chip a device kind falls under.</summary>
    public static string Family(DeviceKind kind) => kind switch
    {
        DeviceKind.IpCamera or DeviceKind.Nvr or DeviceKind.Dvr => "Cameras",
        DeviceKind.Biometric => "Access",
        DeviceKind.Router or DeviceKind.Switch or DeviceKind.AccessPoint or DeviceKind.Firewall => "Network",
        DeviceKind.Computer => "Computers",
        _ => "IoT",
    };

    // ---- Side drawer: device details, IP series or conflicts ---------------------------

    /// <summary>What the drawer shows: "device", "series", "conflicts", or null when closed.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDrawerOpen))] private string? _drawer;
    public bool IsDrawerOpen => Drawer is not null;

    public ObservableCollection<DeviceAction> Actions { get; } = [];

    /// <summary>Raised for actions another page handles (ping, traceroute, open in Cameras…). Set by the main view model.</summary>
    public Action<string, DeviceRow>? ActionRequested { get; set; }

    partial void OnSelectedDeviceChanged(DeviceRow? value)
    {
        Actions.Clear();
        if (value is null)
        {
            if (Drawer == "device") Drawer = null;
            return;
        }
        foreach (var a in DeviceAction.For(value)) Actions.Add(a);
        Drawer = "device";
    }

    [RelayCommand]
    private void CloseDrawer()
    {
        Drawer = null;
        SelectedDevice = null;
    }

    [RelayCommand]
    private void ShowSeries()
    {
        SelectedDevice = null;
        Drawer = Drawer == "series" ? null : "series";
    }

    [RelayCommand]
    private void ShowConflicts()
    {
        SelectedDevice = null;
        Drawer = Drawer == "conflicts" ? null : "conflicts";
    }

    [RelayCommand]
    private void RunAction(DeviceAction? action)
    {
        if (action is null || SelectedDevice is not { } row) return;
        switch (action.Key)
        {
            case "web": OpenWeb(); break;
            case "rdp": Shell.Run("mstsc.exe", $"/v:{row.Ip}"); break;
            case "ssh": Shell.Run("cmd.exe", $"/k ssh admin@{row.Ip}"); break;
            case "telnet": Shell.Run("cmd.exe", $"/k telnet {row.Ip}"); break;
            case "copyip": CopyIp(); break;
            case "copymac": CopyMac(); break;
            default: ActionRequested?.Invoke(action.Key, row); break;
        }
    }

    partial void OnFilterTextChanged(string value) { DevicesView.Refresh(); OnPropertyChanged(nameof(VisibleCount)); }
    partial void OnFilterModeChanged(string value) { DevicesView.Refresh(); OnPropertyChanged(nameof(VisibleCount)); }

    /// <summary>Tile click: filter by that family; clicking the active tile again shows all.</summary>
    [RelayCommand]
    private void SetFilter(string mode) => FilterMode = FilterMode == mode ? "All" : mode;

    private bool Matches(DeviceRow row)
    {
        if (FilterMode == "Other" && row.Device.IsOnLocalSubnet) return false;
        if (FilterMode == "Conflicts" && row.State is RowState.Normal or RowState.OtherSeries) return false;
        if (FilterMode is "Cameras" or "Access" or "Network" or "Computers" or "IoT" && Family(row.Kind) != FilterMode) return false;
        if (string.IsNullOrWhiteSpace(FilterText)) return true;
        var f = FilterText.Trim();
        return row.Ip.Contains(f, StringComparison.OrdinalIgnoreCase)
            || row.Mac.Contains(f, StringComparison.OrdinalIgnoreCase)
            || row.BrandModel.Contains(f, StringComparison.OrdinalIgnoreCase)
            || row.Serial.Contains(f, StringComparison.OrdinalIgnoreCase)
            || row.KindText.Contains(f, StringComparison.OrdinalIgnoreCase)
            || row.NameText.Contains(f, StringComparison.OrdinalIgnoreCase)
            || row.Manufacturer.Contains(f, StringComparison.OrdinalIgnoreCase)
            || (row.Hostname?.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false)
            || row.Device.OpenPorts.Any(p => p.ToString() == f);
    }

    [RelayCommand]
    private void RefreshAdapters()
    {
        var keep = SelectedAdapter?.Id ?? _settings.Current.LastAdapterId;
        Adapters.Clear();
        foreach (var a in NetworkAdapters.List().Where(a => a.Addresses.Count > 0)) Adapters.Add(a);
        SelectedAdapter = Adapters.FirstOrDefault(a => a.Id == keep) ?? Adapters.FirstOrDefault(a => a.IsUp);
    }

    [RelayCommand]
    private void GetNpcap() => Shell.OpenUrl("https://npcap.com/#download");

    private bool CanStart() => !IsScanning;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartScanAsync()
    {
        if (SelectedAdapter is null)
        {
            StatusText = "No network adapter with an IPv4 address. Plug in the cable or connect Wi-Fi.";
            return;
        }

        var ranges = new List<Ipv4Subnet>();
        foreach (var part in ExtraRanges.Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (Ipv4Subnet.TryParse(part.Contains('/') ? part : part + "/24", out var r)) ranges.Add(r.Value);
            else { StatusText = $"'{part}' is not a range. Use 192.168.100.0/24."; return; }
        }

        _settings.Current.LastAdapterId = SelectedAdapter.Id;
        _settings.Current.ExtraRanges = ExtraRanges;
        _settings.Current.IncludeCommonDefaults = IncludeCommonDefaults;
        _settings.Save();

        var methods = ScanMethods.None;
        if (UseArp) methods |= ScanMethods.ArpSweep;
        if (UsePing) methods |= ScanMethods.Ping;
        if (UseOnvif) methods |= ScanMethods.Onvif;
        if (UseVendor) methods |= ScanMethods.VendorDiscovery;
        if (UsePorts) methods |= ScanMethods.PortScan;
        if (UseDhcp) methods |= ScanMethods.Dhcp;
        if (UsePassive) methods |= ScanMethods.Passive;
        if (UseUpnp) methods |= ScanMethods.Upnp;

        IsDemo = false;
        Devices.Clear();
        _rows.Clear();
        _pending.Clear();
        Subnets.Clear();
        Conflicts.Clear();
        WarningsText = null;
        SelectedDevice = null;
        Drawer = null;
        RaiseCounts();

        _cts = new CancellationTokenSource();
        IsScanning = true;
        ShowOptions = false;
        _flush.Start();

        var engine = new ScanEngine(_oui.Database);
        engine.DeviceChanged += (d, _) => _pending[d] = true;
        engine.StatusChanged += s => Application.Current.Dispatcher.BeginInvoke(() => StatusText = s);
        engine.ProgressChanged += p => Application.Current.Dispatcher.BeginInvoke(() => Progress = p * 100);

        try
        {
            var result = await Task.Run(() => engine.RunAsync(new ScanOptions
            {
                Adapter = SelectedAdapter,
                ExtraRanges = ranges,
                IncludeCommonDefaults = IncludeCommonDefaults,
                Methods = methods,
            }, _cts.Token));

            FlushPending();
            AddThisComputer();
            ApplyResult(result);
            StatusText = (_cts.IsCancellationRequested ? "Stopped. " : "") +
                         $"{result.Devices.Count} devices in {result.Duration.TotalSeconds:F0} s" +
                         (result.NpcapUsed ? " · Npcap used" : "");
            LastScanAt = DateTime.Now;
            LogScan(result.Devices.Count, _cts.IsCancellationRequested);
        }
        catch (Exception ex)
        {
            StatusText = $"Scan failed: {ex.Message}";
            _activity.Add(ActivityKind.Danger, $"Scan failed: {ex.Message}");
        }
        finally
        {
            _flush.Stop();
            IsScanning = false;
            _cts.Dispose();
            _cts = null;
        }
    }

    /// <summary>One line for the scan, then one per kind of security device found and one for IP conflicts.</summary>
    private void LogScan(int count, bool stopped)
    {
        var ranges = Subnets.Where(s => s.Seen.DeviceCount > 0).Select(s => s.Cidr).Take(2).ToList();
        var where = ranges.Count == 0 ? "" : $" ({string.Join(", ", ranges)}{(Subnets.Count(s => s.Seen.DeviceCount > 0) > 2 ? ", …" : "")})";
        _activity.Add(stopped ? ActivityKind.Warning : ActivityKind.Success, $"Network scan {(stopped ? "stopped" : "completed")}{where} · {count} devices");

        void Found(string label, Func<DeviceKind, bool> kind)
        {
            var hits = Devices.Where(d => kind(d.Device.Kind)).ToList();
            if (hits.Count == 0) return;
            var brands = hits.Select(h => h.Device.Brand).Where(b => !string.IsNullOrWhiteSpace(b)).Distinct().Take(3).ToList();
            var first = hits.Count == 1 ? hits[0].Title : $"{hits.Count} devices";
            _activity.Add(ActivityKind.Info, $"{label} found: {first}" + (hits.Count > 1 && brands.Count > 0 ? $" ({string.Join(", ", brands)})" : ""));
        }
        Found("CCTV", k => k is DeviceKind.IpCamera or DeviceKind.Nvr or DeviceKind.Dvr);
        Found("Biometric", k => k == DeviceKind.Biometric);
        Found("Alarm panel", k => k == DeviceKind.AlarmPanel);
        Found("Firewall", k => k == DeviceKind.Firewall);
        if (ConflictCount > 0) _activity.Add(ActivityKind.Warning, $"{ConflictCount} IP conflict{(ConflictCount == 1 ? "" : "s")} found in the last scan");
    }

    private bool CanStop() => IsScanning;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void StopScan() => _cts?.Cancel();

    /// <summary>A device page logged in to <paramref name="ip"/>: show its model, serial and firmware in the list too.</summary>
    public void LearnFromLogin(string ip, string? brand, string? model, string? serial, string? firmware, Netrix.Core.Models.DeviceKind? kind = null)
    {
        var row = Devices.FirstOrDefault(r => r.Ip == ip);
        if (row is null) return;
        row.Device.LearnFromLogin(brand, model, serial, firmware, kind);
        row.Refresh();
    }

    private void FlushPending()
    {
        foreach (var device in _pending.Keys.ToList())
        {
            _pending.TryRemove(device, out _);
            if (_rows.TryGetValue(device, out var row))
            {
                row.Refresh();
            }
            else
            {
                row = new DeviceRow(device);
                _rows[device] = row;
                Devices.Add(row);
            }
            UpdateRowTag(row);
        }
        RaiseCounts();
    }

    /// <summary>Adds the PC running the scan, which no probe reports, tagged "you".</summary>
    /// <summary>Fills the list with sample devices ("Netrix --demo") so every page can be tried without a site.</summary>
    /// <summary>True while the list holds the demo devices.</summary>
    public bool IsDemo { get; private set; }

    public void LoadDemo()
    {
        IsDemo = true;
        Devices.Clear();
        foreach (var d in Netrix.Discovery.Model.DemoDevices.Create())
            Devices.Add(new DeviceRow(d) { Tag = d.Kind == Netrix.Core.Models.DeviceKind.Router ? "gateway" : null });
        AddThisComputer();
        RaiseCounts();
        StatusText = "Demo mode: sample devices, not a real scan. Start a scan to replace them.";
    }

    private void AddThisComputer()
    {
        if (SelectedAdapter?.PrimaryAddress is not { } ip || Devices.Any(d => d.Device.Ip.Equals(ip))) return;
        int[] ports;
        try
        {
            ports = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Where(e => e.Address.Equals(System.Net.IPAddress.Any) || e.Address.Equals(ip))
                .Select(e => e.Port).Where(p => p < 49152).Distinct().Order().ToArray();
        }
        catch (System.Net.NetworkInformation.NetworkInformationException) { ports = []; }
        var device = DiscoveredDevice.ForThisComputer(ip, SelectedAdapter.Mac, Environment.MachineName, ports);
        var row = new DeviceRow(device) { IsThisComputer = true, Tag = "you" };
        _rows[device] = row;
        Devices.Add(row);
    }

    private void UpdateRowTag(DeviceRow row)
    {
        if (row.IsThisComputer) return;
        if (row.State == RowState.Conflict) return; // set from conflict results
        var gateway = SelectedAdapter?.Gateways.Any(g => g.Equals(row.Device.Ip)) == true;
        if (row.Device.Ip.GetAddressBytes() is [169, 254, ..])
        {
            row.State = RowState.Warning;
            row.Tag = "Link-local · DHCP failed";
        }
        else if (!row.Device.IsOnLocalSubnet)
        {
            row.State = RowState.OtherSeries;
            row.Tag = "Other IP series";
        }
        else
        {
            row.State = RowState.Normal;
            row.Tag = gateway ? "gateway" : null;
        }
    }

    private void ApplyResult(ScanResult result)
    {
        Subnets.Clear();
        foreach (var s in result.Subnets)
        {
            var canReach = !s.IsLocal && !s.IsLinkLocal && s.Subnet.PrefixLength >= 16;
            Subnets.Add(new SubnetRow(s, canReach ? new AsyncRelayCommand(() => AddTempIpAsync(s.Subnet)) : null));
        }

        Conflicts.Clear();
        foreach (var c in result.Conflicts) Conflicts.Add(new ConflictRow(c));

        // Mark rows involved in duplicate IPs.
        foreach (var c in result.Conflicts.Where(c => c.Kind == ConflictKind.DuplicateIp))
        {
            var ip = c.Addresses[0];
            var dupes = Devices.Where(r => r.Device.Ip.Equals(ip)).ToList();
            for (var i = 0; i < dupes.Count; i++)
            {
                dupes[i].State = RowState.Conflict;
                dupes[i].Tag = $"Duplicate IP · {i + 1} of {dupes.Count}";
            }
        }

        var warnings = result.Warnings.Where(w => NpcapAvailable || !w.StartsWith("Npcap is not installed", StringComparison.Ordinal)).ToList();
        WarningsText = warnings.Count > 0 ? string.Join("\n", warnings) : null;
        DevicesView.Refresh();
        RaiseCounts();
    }

    private void RaiseCounts()
    {
        OnPropertyChanged(nameof(DeviceCount));
        OnPropertyChanged(nameof(SeriesCount));
        OnPropertyChanged(nameof(ConflictCount));
        OnPropertyChanged(nameof(CameraCount));
        OnPropertyChanged(nameof(BiometricCount));
        OnPropertyChanged(nameof(NetworkCount));
        OnPropertyChanged(nameof(ComputerCount));
        OnPropertyChanged(nameof(IotOtherCount));
        OnPropertyChanged(nameof(OtherSeriesCount));
        OnPropertyChanged(nameof(VisibleCount));
    }

    /// <summary>
    /// Makes <paramref name="ip"/> reachable from this PC. Nothing to do when an adapter is on its network, when it's a
    /// public address, or when it already answers through a router or VPN (a temporary IP would break that route).
    /// Otherwise adds a temporary IP in its /24 on the scanner's adapter, and takes it away again if
    /// <paramref name="mustAnswer"/> and nothing answers there. Returns an error, or null.
    /// </summary>
    public async Task<string?> MakeReachableAsync(System.Net.IPAddress ip, bool mustAnswer = true)
    {
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return null;
        if (NetworkAdapters.List().Any(n => n.IsUp && n.IsOnLink(ip))) return null;
        // The scan saw its MAC, so it's on this cable whatever its IP says.
        var onThisCable = Devices.Any(d => d.Device.Mac is not null && !d.Device.IsOnLocalSubnet && d.Device.Ip.Equals(ip));
        if (!onThisCable && await Task.Run(() => Reachability.IsRoutedAsync(ip))) return null;
        if (SelectedAdapter is null) return "Choose a network adapter on the Network scanner page first.";

        var entry = await AddTempIpAsync(new Ipv4Subnet(ip, 24));
        if (entry is null) return $"Couldn't add a temporary IP for {ip}: {StatusText}";
        if (!mustAnswer || onThisCable || await Task.Run(() => Reachability.AnswersArp(ip))) return null;
        RemoveTempIp(entry);
        return $"{ip} doesn't answer on this network. Check the cable and the IP, or the VPN if it's at another site.";
    }

    private async Task<TempIpEntry?> AddTempIpAsync(Ipv4Subnet subnet)
    {
        if (SelectedAdapter is not { } adapter) return null;
        try
        {
            var inUse = Devices.Select(d => d.Device.IpValue).ToHashSet();
            var entry = await Task.Run(() => _tempIps.Add(adapter, subnet, inUse));
            StatusText = $"Added {entry.Address}/{entry.PrefixLength} to {entry.AdapterName}. Devices on {subnet} can be opened now; scan again to fingerprint them.";
            RefreshTempIps();
            RefreshAdapters();
            if (!ExtraRanges.Contains(subnet.ToString()))
                ExtraRanges = string.Join(", ", new[] { ExtraRanges.Trim(), subnet.ToString() }.Where(s => s.Length > 0));
            return entry;
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
            return null;
        }
    }

    [RelayCommand]
    private void RemoveTempIp(TempIpEntry entry)
    {
        _tempIps.Remove(entry);
        RefreshTempIps();
        RefreshAdapters();
        StatusText = $"Removed {entry.Address} from {entry.AdapterName}.";
    }

    private void RefreshTempIps()
    {
        TempIps.Clear();
        foreach (var t in _tempIps.Active) TempIps.Add(t);
    }

    private bool HasSelection() => SelectedDevice is not null;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void OpenWeb()
    {
        var url = SelectedDevice?.WebUrl;
        if (url is null) StatusText = $"{SelectedDevice?.Ip} has no web port open.";
        else Shell.OpenUrl(url);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void CopyIp() => Shell.Copy(SelectedDevice!.Ip);

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void CopyMac() => Shell.Copy(SelectedDevice!.Mac);

    private bool HasResults() => !IsScanning && Devices.Count > 0;

    [RelayCommand(CanExecute = nameof(HasResults))]
    private void ExportCsv()
    {
        var dialog = new SaveFileDialog
        {
            Filter = "Excel workbook (*.xlsx)|*.xlsx|CSV file (*.csv)|*.csv",
            FileName = $"netrix-scan-{DateTime.Now:yyyyMMdd-HHmm}.xlsx",
        };
        if (dialog.ShowDialog() != true) return;

        string[] headers = ["IP", "MAC", "MAC vendor", "Brand", "Model", "Type", "Serial", "Firmware", "Open ports", "Found via", "Notes"];
        var rows = Devices.OrderBy(r => r.IpSort)
            .Select(r => new[] { r.Ip, r.Device.Mac, r.MacVendor, r.Device.Brand, r.Device.Model, r.KindText, r.Device.SerialNumber, r.Firmware, r.Ports, r.FoundVia, r.Notes })
            .ToList();
        if (dialog.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            var sb = new StringBuilder(string.Join(',', headers)).Append("\r\n");
            foreach (var r in rows) sb.AppendJoin(',', r.Select(Csv)).Append("\r\n");
            File.WriteAllText(dialog.FileName, sb.ToString(), new UTF8Encoding(true));
        }
        else
        {
            var site = _app.ActiveSite?.Name;
            Netrix.Core.Export.XlsxWriter.Write(dialog.FileName,
                new Netrix.Core.Export.XlsxSheet(site is null ? "Scan" : $"Scan - {site}", headers, rows));
        }
        StatusText = $"Exported {Devices.Count} devices to {dialog.FileName}";
    }

    [RelayCommand(CanExecute = nameof(HasResults))]
    private async Task SaveToSiteAsync()
    {
        if (_app.ActiveSite is not { } site)
        {
            StatusText = "Create or choose a site first (Sites & vault), then save the scan to it.";
            return;
        }
        var (added, updated) = await _sites.UpsertDevicesAsync(site.Id, Devices.Where(d => !d.IsThisComputer).Select(d => d.ToEntity()).ToList());
        StatusText = $"Saved to {site.Name}: {added} new, {updated} updated.";
    }

    private static string Csv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        // Neutralise spreadsheet formulas and quote when needed.
        if (value[0] is '=' or '+' or '-' or '@') value = "'" + value;
        return value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
    }
}
