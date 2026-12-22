using CommunityToolkit.Mvvm.ComponentModel;
using Netrix.App.Services;

namespace Netrix.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly ScannerViewModel _scanner;
    private readonly SitesViewModel _sites;
    private readonly SettingsViewModel _settings;
    private readonly WatchDogViewModel _watchDog;
    private readonly Tools.ToolsViewModel _tools;
    private readonly Cameras.CamerasViewModel _cameras;
    private readonly Biometrics.BiometricsViewModel _biometrics;
    private readonly Alarm.AlarmViewModel _alarm;
    private readonly MonitorViewModel _monitor;
    private readonly DashboardViewModel _dashboard;
    private readonly NetworkViewModel _network;
    private readonly ServersViewModel _servers;
    private readonly NetworkMapViewModel _map;

    public MainViewModel(AppState app, ScannerViewModel scanner, SitesViewModel sites, SettingsViewModel settings, Tools.ToolsViewModel tools, Cameras.CamerasViewModel cameras, Biometrics.BiometricsViewModel biometrics, Alarm.AlarmViewModel alarm, MonitorViewModel monitor, DashboardViewModel dashboard,
        NetworkViewModel network, ServersViewModel servers, NetworkMapViewModel map, Services.UpdateService updates, WatchDogViewModel watchDog)
    {
        _watchDog = watchDog;
        Updates = updates;
        _map = map;
        _network = network;
        _servers = servers;
        _dashboard = dashboard;
        App = app;
        _scanner = scanner;
        _sites = sites;
        _settings = settings;
        _tools = tools;
        _cameras = cameras;
        _biometrics = biometrics;
        _alarm = alarm;
        _monitor = monitor;
        NavItems = BuildNavigation();
        _selectedItem = NavItems[0];
        _dashboard.Navigate = page => SelectedItem = NavItems.First(n => n.Page == page);
        _dashboard.AddTool("Network", "Scanner", Icons.Search, "#1E88F5", _scanner);
        _dashboard.AddTool("Network", "Monitor", Icons.Pulse, "#0EA5A4", _monitor);
        _dashboard.AddTool("CCTV &", "NVR tools", Icons.Camera, "#16A34A", _cameras);
        _dashboard.AddTool("Biometric", "& access", Icons.Biometric, "#7C5CE6", _biometrics);
        _dashboard.AddTool("Alarm", "& IoT", Icons.Bell, "#F08A24", _alarm);
        _dashboard.AddTool("IP & adapter", "tools", Icons.Adapter, "#2F4FB8", _tools);
        _dashboard.IsActive = true;
        _scanner.ActionRequested = OnDeviceAction;
        var watchNav = NavItems.First(n => n.Page == _watchDog);
        _watchDog.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(WatchDogViewModel.Unseen))
                watchNav.Badge = _watchDog.Unseen > 0 ? _watchDog.Unseen.ToString() : null;
        };
        var monitorNav = NavItems.First(n => n.Page == _monitor);
        _monitor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MonitorViewModel.OfflineCount))
                monitorNav.Badge = _monitor.OfflineCount > 0 ? _monitor.OfflineCount.ToString() : null;
        };
    }

    public AppState App { get; }

    private void Go(object page) => SelectedItem = NavItems.First(n => n.Page == page);

    /// <summary>Quick actions from the scanner's device drawer that open another page.</summary>
    private void OnDeviceAction(string key, DeviceRow row)
    {
        switch (key)
        {
            case "cameras": _cameras.AddHost = row.Ip; _cameras.AddDeviceCommand.Execute(null); Go(_cameras); break;
            case "biometrics": _biometrics.AddHost = row.Ip; _biometrics.AddDeviceCommand.Execute(null); Go(_biometrics); break;
            case "alarm": _alarm.AddHost = row.Ip; _alarm.AddDeviceCommand.Execute(null); Go(_alarm); break;
            case "watch":
                _monitor.AddText = $"{row.Ip} {(row.NameText == "–" ? row.Manufacturer : row.NameText)}";
                _monitor.AddCommand.Execute(null);
                if (_monitor.StartCommand.CanExecute(null)) _monitor.StartCommand.Execute(null);
                Go(_monitor);
                break;
            case "stream" or "snmp" or "packet":
            {
                _tools.UseHost(row.Ip);
                Tools.ToolPanel tool = key switch
                {
                    "stream" => _tools.Panels.OfType<Tools.StreamPanel>().First(),
                    "snmp" => _tools.Panels.OfType<Tools.SnmpPanel>().First(),
                    _ => _tools.Panels.OfType<Tools.PacketPanel>().First(),
                };
                if (tool is Tools.StreamPanel stream) stream.Brand = row.Device.Brand;
                _tools.SelectedPanel = tool;
                Go(_tools);
                if (tool is Tools.SnmpPanel && tool.RunCommand.CanExecute(null)) tool.RunCommand.Execute(null);
                break;
            }
            case "ping" or "ports" or "trace" or "dns" or "wol":
                _tools.UseHost(row.Ip);
                Tools.ToolPanel panel = key switch
                {
                    "ping" => _tools.Panels.OfType<Tools.PingPanel>().First(),
                    "ports" => _tools.Panels.OfType<Tools.PortPanel>().First(),
                    "trace" => _tools.Panels.OfType<Tools.TracePanel>().First(),
                    "dns" => _tools.Panels.OfType<Tools.DnsPanel>().First(),
                    _ => _tools.Panels.OfType<Tools.WolPanel>().First(),
                };
                if (panel is Tools.DnsPanel dns) dns.Query = row.Ip;
                if (panel is Tools.WolPanel wol) wol.Mac = row.Mac;
                if (panel is Tools.PingPanel ping) ping.Continuous = true;
                _tools.SelectedPanel = panel;
                Go(_tools);
                if (key != "wol" && panel.RunCommand.CanExecute(null)) panel.RunCommand.Execute(null);
                break;
        }
    }

    public IReadOnlyList<NavItem> NavItems { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentPage))]
    private NavItem _selectedItem;

    public object CurrentPage => SelectedItem.Page;

    partial void OnSelectedItemChanged(NavItem value)
    {
        _dashboard.IsActive = value.Page == _dashboard;
        // Leaving the scanner shuts its device drawer, so the list is clear when you come back.
        if (value.Page != _scanner && _scanner.IsDrawerOpen) _scanner.CloseDrawerCommand.Execute(null);
    }

    public string VersionText { get; } =
        $"v{typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"}";

    public Services.UpdateService Updates { get; }

    /// <summary>The sidebar's version card opens Settings, where updates are installed.</summary>
    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void OpenUpdates() => Go(_settings);

    public Task LoadAsync() => _sites.LoadAsync();

    private List<NavItem> BuildNavigation() =>
    [
        new("OVERVIEW", "Dashboard", Icons.Home, _dashboard),

        new("DISCOVER", "Network scanner", Icons.Scanner, _scanner),
        new("DISCOVER", "Network monitor", Icons.Pulse, _monitor),
        new("DISCOVER", "WatchDog", Icons.WatchDog, _watchDog),
        new("DISCOVER", "Network map", Icons.Switch, _map),
        new("DISCOVER", "IP & adapter tools", Icons.Adapter, _tools),
        new("DISCOVER", "Wi-Fi & internet", Icons.Wifi, _network),

        new("DEVICES", "Cameras & NVR", Icons.Camera, _cameras),
        new("DEVICES", "Biometrics", Icons.Biometric, _biometrics),
        new("DEVICES", "Alarm & IoT", Icons.Bell, _alarm),

        new("MANAGE", "Servers", Icons.Server, _servers),
        new("MANAGE", "Sites & vault", Icons.Building, _sites),
        new("MANAGE", "Settings", Icons.Settings, _settings),
    ];
}

/// <summary>24×24 stroke icon paths (same shapes as the mockups).</summary>
internal static class Icons
{
    public const string Scanner = "M3,12 A9,9 0 1 0 21,12 A9,9 0 1 0 3,12 M12,12 L17,7 M7.5,12 A4.5,4.5 0 0 0 16.5,12";
    /// <summary>Shield with an eye: WatchDog.</summary>
    public const string WatchDog = "M12,2.5 L20,5.5 V11 C20,16 16.5,19.8 12,21.5 C7.5,19.8 4,16 4,11 V5.5 Z M7.5,12 C9,9.6 10.4,9 12,9 C13.6,9 15,9.6 16.5,12 C15,14.4 13.6,15 12,15 C10.4,15 9,14.4 7.5,12 Z M11,12 A1,1 0 1 0 13,12 A1,1 0 1 0 11,12";
    public const string Wifi = "M2,9 A14,14 0 0 1 22,9 M5.5,12.5 A9,9 0 0 1 18.5,12.5 M9,16 A4,4 0 0 1 15,16 M12,19.5 H12.01";
    public const string Server = "M4,4 H20 V10 H4 Z M4,14 H20 V20 H4 Z M7.5,7 H8.5 M7.5,17 H8.5";
    public const string Home = "M3,11 L12,3 L21,11 M5,9.5 V21 H10 V15 H14 V21 H19 V9.5";
    public const string Search = "M4,10 A6,6 0 1 0 16,10 A6,6 0 1 0 4,10 M14.5,14.5 L20,20";
    public const string Switch = "M12,3 V8 M6,13 V10 H18 V13 M12,8 V10 M3,13 H9 V19 H3 Z M15,13 H21 V19 H15 Z";
    public const string Pulse = "M3,12 H7 L10,5 L14,19 L17,12 H21";
    public const string Adapter = "M4,6 H20 V14 H4 Z M8,18 H16 M12,14 V18";
    public const string Camera = "M3,7 H15 V17 H3 Z M15,10 L21,7 V17 L15,14";
    public const string Biometric = "M12,11 V14 M8,9 A4,4 0 0 1 16,9 V13 M5,10 A7,7 0 0 1 19,10 V13 M9,13 V15 A3,3 0 0 0 15,15";
    public const string Shield = "M12,3 L20,6 V12 C20,17 16.5,20 12,21 C7.5,20 4,17 4,12 V6 Z";
    public const string Bell = "M6,16 V11 A6,6 0 0 1 18,11 V16 L20,18 H4 Z M10,21 H14";
    public const string Building = "M4,21 V5 L12,2 V21 M12,9 H20 V21 M3,21 H21";
    public const string Report = "M6,3 H15 L19,7 V21 H6 Z M9,12 H15 M9,16 H15";
    public const string Settings = "M12,9 A3,3 0 1 0 12,15 A3,3 0 1 0 12,9 M12,2 V5 M12,19 V22 M2,12 H5 M19,12 H22 M5,5 L7,7 M17,17 L19,19 M5,19 L7,17 M17,7 L19,5";
}
