using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Netrix.App.Services;
using Netrix.Core.Networking;
using Netrix.Discovery.Adapters;
using Netrix.Discovery.Servers;
using Netrix.Discovery.Tools;

namespace Netrix.App.ViewModels;

/// <summary>
/// Bench servers on the laptop: DHCP for factory-reset devices, TFTP for firmware recovery and
/// config files, and Syslog to collect device logs while troubleshooting.
/// </summary>
public sealed partial class ServersViewModel : ObservableObject
{
    private readonly SettingsStore _settings;
    private DhcpServer? _dhcp;
    private TftpServer? _tftp;
    private SyslogServer? _syslog;
    private bool _firewallChecked;

    public ServersViewModel(SettingsStore settings)
    {
        _settings = settings;
        _tftpFolder = settings.Current.TftpFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Netrix", "TFTP");
        RefreshAdapters();
    }

    // ---- Adapter -----------------------------------------------------------------------------

    public ObservableCollection<NetworkAdapterInfo> Adapters { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServerIp), nameof(AdapterWarning))]
    private NetworkAdapterInfo? _selectedAdapter;

    public IPAddress? ServerIp => SelectedAdapter?.PrimaryAddress;

    /// <summary>A DHCP server needs the laptop on a fixed IP.</summary>
    public string? AdapterWarning => SelectedAdapter switch
    {
        null => "Pick the adapter connected to the devices.",
        { PrimaryAddress: null } => "This adapter has no IPv4 address. Set a static IP in IP & adapter tools.",
        { DhcpEnabled: true } => "This adapter gets its IP from DHCP. For the DHCP server, give the laptop a static IP first (IP & adapter tools).",
        _ => null,
    };

    partial void OnSelectedAdapterChanged(NetworkAdapterInfo? value)
    {
        if (value?.PrimaryAddress is not { } ip || IsDhcpRunning) return;
        var subnet = value.Subnets.First();
        var net = Ipv4Subnet.ToUInt32(subnet.NetworkAddress);
        var size = (uint)Math.Min(subnet.UsableHostCount, 254);
        PoolStart = Ipv4Subnet.FromUInt32(net + Math.Min(100u, size / 2)).ToString();
        PoolEnd = Ipv4Subnet.FromUInt32(net + Math.Min(199u, size - 1)).ToString();
        Mask = subnet.SubnetMask.ToString();
        Gateway = value.Gateways.FirstOrDefault()?.ToString() ?? "";
    }

    [RelayCommand]
    private void RefreshAdapters()
    {
        var keep = SelectedAdapter?.Id;
        Adapters.Clear();
        foreach (var a in NetworkAdapters.List().Where(a => a.PrimaryAddress is not null)) Adapters.Add(a);
        // Prefer a real wired adapter on a static IP; skip Hyper-V / VPN virtual adapters unless nothing else exists.
        static bool Virtual(NetworkAdapterInfo a) => a.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase) || a.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
                                                     || a.Description.Contains("VPN", StringComparison.OrdinalIgnoreCase) || a.Description.Contains("TAP-", StringComparison.OrdinalIgnoreCase);
        SelectedAdapter = Adapters.FirstOrDefault(a => a.Id == keep)
                          ?? Adapters.Where(a => !Virtual(a) && a.IsUp).OrderBy(a => a.DhcpEnabled).ThenBy(a => a.Type == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211).FirstOrDefault()
                          ?? Adapters.FirstOrDefault();
    }

    public ObservableCollection<string> Activity { get; } = [];

    private void Log(string text) => OnUi(() =>
    {
        Activity.Insert(0, $"{DateTime.Now:HH:mm:ss}  {text}");
        while (Activity.Count > 500) Activity.RemoveAt(Activity.Count - 1);
    });

    private static void OnUi(Action a)
    {
        if (Application.Current?.Dispatcher.CheckAccess() == false) Application.Current.Dispatcher.Invoke(a);
        else a();
    }

    // ---- DHCP --------------------------------------------------------------------------------

    [ObservableProperty] private string _poolStart = "";
    [ObservableProperty] private string _poolEnd = "";
    [ObservableProperty] private string _mask = "255.255.255.0";
    [ObservableProperty] private string _gateway = "";
    [ObservableProperty] private string _dns = "";
    [ObservableProperty] private bool _isDhcpRunning;

    public ObservableCollection<DhcpLease> Leases { get; } = [];

    [RelayCommand]
    private async Task ToggleDhcpAsync()
    {
        if (_dhcp is not null)
        {
            await _dhcp.DisposeAsync();
            _dhcp = null;
            IsDhcpRunning = false;
            return;
        }
        if (ServerIp is null) { Log("Pick an adapter with an IP address."); return; }
        if (SelectedAdapter!.DhcpEnabled &&
            !Views.Dialog.Confirm("Laptop isn't on a static IP", "This adapter gets its own IP from DHCP. Run a DHCP server on it anyway?\n\nOn a site network this can hand out wrong addresses. Use it on an isolated cable or switch.", "Start anyway", Views.DialogKind.Warning))
            return;
        if (!TryIp(PoolStart, out var start) || !TryIp(PoolEnd, out var end) || !TryIp(Mask, out var mask))
        { Log("Enter the pool start, pool end and mask as IP addresses."); return; }
        IPAddress? gw = null, dns = null;
        if (Gateway.Trim().Length > 0 && !TryIp(Gateway, out gw)) { Log("The gateway isn't a valid IP."); return; }
        if (Dns.Trim().Length > 0 && !TryIp(Dns, out dns)) { Log("The DNS server isn't a valid IP."); return; }

        var options = new DhcpServerOptions(ServerIp, start!, end!, mask!, gw, dns);
        if (options.Validate() is { } problem) { Log(problem); return; }
        await EnsureFirewallAsync();

        Log("Checking that no other DHCP server is on this network…");
        var others = await Netrix.Discovery.Probes.DhcpProbe.FindServersAsync(SelectedAdapter);
        if (others.Count > 0 && !Views.Dialog.Confirm("Another DHCP server is on this network",
                $"{string.Join(", ", others)} already gives out addresses here. Two DHCP servers make devices get wrong or duplicate IPs.\n\nUse this one only on an isolated cable or switch.",
                "Start anyway", Views.DialogKind.Danger))
            return;

        var server = new DhcpServer(options);
        server.Log += Log;
        server.Leased += lease => OnUi(() =>
        {
            var old = Leases.FirstOrDefault(l => l.Mac == lease.Mac);
            if (old is not null) Leases.Remove(old);
            Leases.Insert(0, lease);
        });
        try
        {
            server.Start();
            _dhcp = server;
            IsDhcpRunning = true;
        }
        catch (SocketException ex)
        {
            Log($"Couldn't start DHCP on {ServerIp}:67: {ex.Message} (is another DHCP server or Windows ICS running?)");
            await server.DisposeAsync();
        }
    }

    // ---- TFTP --------------------------------------------------------------------------------

    [ObservableProperty] private string _tftpFolder;
    [ObservableProperty] private bool _allowUploads = true;
    [ObservableProperty] private bool _isTftpRunning;

    partial void OnTftpFolderChanged(string value)
    {
        _settings.Current.TftpFolder = value;
        _settings.Save();
    }

    [RelayCommand]
    private async Task ToggleTftpAsync()
    {
        if (_tftp is not null)
        {
            await _tftp.DisposeAsync();
            _tftp = null;
            IsTftpRunning = false;
            return;
        }
        if (ServerIp is null) { Log("Pick an adapter with an IP address."); return; }
        await EnsureFirewallAsync();
        var server = new TftpServer(ServerIp, TftpFolder, AllowUploads);
        server.Log += Log;
        try
        {
            server.Start();
            _tftp = server;
            IsTftpRunning = true;
        }
        catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException)
        {
            Log($"Couldn't start TFTP: {ex.Message} (is another TFTP server running?)");
            await server.DisposeAsync();
        }
    }

    [RelayCommand]
    private void ChooseFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Folder for TFTP files", InitialDirectory = Directory.Exists(TftpFolder) ? TftpFolder : null };
        if (dialog.ShowDialog() == true) TftpFolder = dialog.FolderName;
    }

    [RelayCommand]
    private void OpenFolder()
    {
        Directory.CreateDirectory(TftpFolder);
        Shell.Run("explorer.exe", $"\"{TftpFolder}\"");
    }

    // ---- Syslog ------------------------------------------------------------------------------

    [ObservableProperty] private bool _isSyslogRunning;

    public ObservableCollection<SyslogMessage> Messages { get; } = [];

    [RelayCommand]
    private async Task ToggleSyslogAsync()
    {
        if (_syslog is not null)
        {
            await _syslog.DisposeAsync();
            _syslog = null;
            IsSyslogRunning = false;
            return;
        }
        await EnsureFirewallAsync();
        var server = new SyslogServer(IPAddress.Any);
        server.Log += Log;
        server.Received += m => OnUi(() =>
        {
            Messages.Insert(0, m);
            while (Messages.Count > 3000) Messages.RemoveAt(Messages.Count - 1);
        });
        try
        {
            server.Start();
            _syslog = server;
            IsSyslogRunning = true;
        }
        catch (SocketException ex)
        {
            Log($"Couldn't start Syslog on UDP 514: {ex.Message} (is another syslog server running?)");
            await server.DisposeAsync();
        }
    }

    [RelayCommand]
    private void ClearSyslog() => Messages.Clear();

    [RelayCommand]
    private void SaveSyslog()
    {
        if (Messages.Count == 0) return;
        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = $"syslog-{DateTime.Now:yyyyMMdd-HHmm}.txt", Filter = "Text file|*.txt" };
        if (dialog.ShowDialog() != true) return;
        File.WriteAllLines(dialog.FileName, Messages.Reverse().Select(m => $"{m.Received:yyyy-MM-dd HH:mm:ss}\t{m.From}\t{m.Severity}\t{m.Text}"));
        Log($"Saved {Messages.Count} syslog lines to {dialog.FileName}.");
    }

    // ---- Shared ------------------------------------------------------------------------------

    private const string RuleName = "Netrix servers";

    /// <summary>Lets Netrix's servers through Windows Firewall, after asking once. Follows Netrix when its folder moves.</summary>
    private async Task EnsureFirewallAsync()
    {
        if (_firewallChecked || Environment.ProcessPath is not { } exe) return;
        try
        {
            var show = await PcNetwork.RunAsync("netsh", ["advfirewall", "firewall", "show", "rule", $"name={RuleName}", "verbose"], CancellationToken.None);
            var exists = show.Contains(RuleName, StringComparison.OrdinalIgnoreCase);
            if (exists && show.Contains(exe, StringComparison.OrdinalIgnoreCase)) { _firewallChecked = true; return; }
            if (!exists && !Views.Dialog.Confirm("Allow through Windows Firewall?",
                    "Devices can only reach these servers if Windows Firewall lets them in.\n\nAdd a firewall rule that allows incoming connections to Netrix only?",
                    "Allow Netrix", Views.DialogKind.Question))
            {
                Log("Without the firewall rule, devices may not reach the server.");
                _firewallChecked = true;
                return;
            }
            // The old rule points at the folder Netrix was in before.
            if (exists) await PcNetwork.RunAsync("netsh", ["advfirewall", "firewall", "delete", "rule", $"name={RuleName}"], CancellationToken.None);
            await PcNetwork.RunAsync("netsh", ["advfirewall", "firewall", "add", "rule", $"name={RuleName}", "dir=in", "action=allow", $"program={exe}", "enable=yes", "profile=any"],
                CancellationToken.None, throwOnError: true);
            Log(exists ? "Updated the Windows Firewall rule: Netrix is in a different folder now." : "Added a Windows Firewall rule for Netrix.");
            _firewallChecked = true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            Log($"Couldn't check the Windows Firewall rule: {ex.Message} Devices may not reach the server.");
        }
    }

    private static bool TryIp(string text, out IPAddress? ip)
    {
        ip = null;
        return text.Trim().Count(c => c == '.') == 3 && IPAddress.TryParse(text.Trim(), out ip) && ip.AddressFamily == AddressFamily.InterNetwork;
    }

    /// <summary>Stops everything when Netrix closes.</summary>
    public async Task StopAllAsync()
    {
        if (_dhcp is not null) await _dhcp.DisposeAsync();
        if (_tftp is not null) await _tftp.DisposeAsync();
        if (_syslog is not null) await _syslog.DisposeAsync();
    }
}
