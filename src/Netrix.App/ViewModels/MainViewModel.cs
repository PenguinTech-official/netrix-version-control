using CommunityToolkit.Mvvm.ComponentModel;
using Netrix.App.Services;

namespace Netrix.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly ScannerViewModel _scanner;
    private readonly SitesViewModel _sites;
    private readonly SettingsViewModel _settings;

    public MainViewModel(AppState app, ScannerViewModel scanner, SitesViewModel sites, SettingsViewModel settings)
    {
        App = app;
        _scanner = scanner;
        _sites = sites;
        _settings = settings;
        NavItems = BuildNavigation();
        _selectedItem = NavItems[0];
    }

    public AppState App { get; }

    public IReadOnlyList<NavItem> NavItems { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentPage))]
    private NavItem _selectedItem;

    public object CurrentPage => SelectedItem.Page;

    public string VersionText { get; } =
        $"v{typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"}";

    public Task LoadAsync() => _sites.LoadAsync();

    private List<NavItem> BuildNavigation() =>
    [
        new("DISCOVER", "Network scanner", Icons.Scanner, _scanner),
        new("DISCOVER", "IP & adapter tools", Icons.Adapter, new PageViewModel(
            "IP & adapter tools",
            "Switch your laptop's IP quickly and run everyday network checks.",
            "Phase 1 · next",
            ["Saved NIC IP profiles (one click)", "Ping / continuous ping", "Traceroute", "Port scan", "Wake-on-LAN", "Subnet calculator", "DNS lookup"])),

        new("DEVICES", "Cameras & NVR", Icons.Camera, new PageViewModel(
            "Cameras & NVR",
            "Live view, settings and firmware for CP Plus, Hikvision, Prama, Dahua, Tapo and ONVIF devices.",
            "Phase 2",
            ["Live view (main / sub stream), snapshot, clip", "Image, encoding, network, users, time settings", "Firmware upgrade from file with model check and config backup", "Batch IP change and time sync", "NVR / DVR channel and HDD status"])),
        new("DEVICES", "Biometrics", Icons.Biometric, new PageViewModel(
            "Biometrics",
            "Manage users and admins on eSSL and ZKTeco devices.",
            "Phase 3",
            ["Add / edit / delete users and admins", "Card, password, remote fingerprint and face enrolment", "Copy users between devices", "Download attendance logs, sync time", "Backup / restore, clear admin"])),
        new("DEVICES", "Firewalls", Icons.Shield, new PageViewModel(
            "Firewalls",
            "Sophos and Fortinet identification and config backup.",
            "Phase 4",
            ["Identify model / firmware", "Open admin console", "Config backup via API", "Interface and WAN status"])),
        new("DEVICES", "Alarm & IoT", Icons.Bell, new PageViewModel(
            "Alarm & IoT",
            "Texecom, DSC, Tuya and other panels and smart devices.",
            "Phase 4",
            ["Identify panel IP modules", "Tuya local discovery and control", "Status overview"])),

        new("MANAGE", "Sites & vault", Icons.Building, _sites),
        new("MANAGE", "Reports", Icons.Report, new PageViewModel(
            "Reports",
            "Handover reports for customers.",
            "Phase 5",
            ["Site handover report (PDF / Excel)", "Device list with IPs and serials", "Optional credentials page"])),
        new("MANAGE", "Settings", Icons.Settings, _settings),
    ];
}

/// <summary>24×24 stroke icon paths (same shapes as the mockups).</summary>
internal static class Icons
{
    public const string Scanner = "M3,12 A9,9 0 1 0 21,12 A9,9 0 1 0 3,12 M12,12 L17,7 M7.5,12 A4.5,4.5 0 0 0 16.5,12";
    public const string Adapter = "M4,6 H20 V14 H4 Z M8,18 H16 M12,14 V18";
    public const string Camera = "M3,7 H15 V17 H3 Z M15,10 L21,7 V17 L15,14";
    public const string Biometric = "M12,11 V14 M8,9 A4,4 0 0 1 16,9 V13 M5,10 A7,7 0 0 1 19,10 V13 M9,13 V15 A3,3 0 0 0 15,15";
    public const string Shield = "M12,3 L20,6 V12 C20,17 16.5,20 12,21 C7.5,20 4,17 4,12 V6 Z";
    public const string Bell = "M6,16 V11 A6,6 0 0 1 18,11 V16 L20,18 H4 Z M10,21 H14";
    public const string Building = "M4,21 V5 L12,2 V21 M12,9 H20 V21 M3,21 H21";
    public const string Report = "M6,3 H15 L19,7 V21 H6 Z M9,12 H15 M9,16 H15";
    public const string Settings = "M12,9 A3,3 0 1 0 12,15 A3,3 0 1 0 12,9 M12,2 V5 M12,19 V22 M2,12 H5 M19,12 H22 M5,5 L7,7 M17,17 L19,19 M5,19 L7,17 M17,7 L19,5";
}
