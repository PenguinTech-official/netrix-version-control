using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Netrix.Core;
using Netrix.Core.Brands;
using Netrix.Core.Networking;
using Netrix.Devices.Cameras;

namespace Netrix.App.ViewModels.Cameras;

public sealed partial class CamerasViewModel
{
    // ---- Time ----------------------------------------------------------------------------

    [ObservableProperty] private string? _deviceTimeText;

    private async Task LoadTimeAsync(List<string>? notes = null)
    {
        try
        {
            var t = await _driver!.GetTimeAsync();
            if (t is null) { DeviceTimeText = "Unknown"; return; }
            var drift = t.Value - DateTime.Now;
            DeviceTimeText = $"{t:dd MMM yyyy HH:mm:ss}" + (Math.Abs(drift.TotalSeconds) < 60
                ? " (matches this PC)"
                : $" ({FormatDrift(drift)} {(drift > TimeSpan.Zero ? "ahead of" : "behind")} this PC)");
        }
        catch (DeviceException ex)
        {
            DeviceTimeText = "Unknown";
            notes?.Add("Time: " + ex.Message);
        }
    }

    internal static string FormatDrift(TimeSpan d)
    {
        d = d.Duration();
        return d.TotalDays >= 1 ? $"{(int)d.TotalDays} day(s) {d.Hours} h" : d.TotalHours >= 1 ? $"{(int)d.TotalHours} h {d.Minutes} min" : $"{(int)d.TotalMinutes} min";
    }

    private bool CanSync() => IsConnected && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanSync))]
    private Task SyncTimeAsync() => RunAsync(async () =>
    {
        await _driver!.SetTimeAsync(DateTime.Now);
        await LoadTimeAsync();
        Show("Device clock set to this PC's time. (Automatic NTP time is turned off on Hikvision/Prama when you do this.)", false);
    });

    // ---- Network -------------------------------------------------------------------------

    [ObservableProperty] private bool _netDhcp;
    [ObservableProperty] private string? _netIp;
    [ObservableProperty] private string? _netMask;
    [ObservableProperty] private string? _netGateway;
    [ObservableProperty] private string? _netDns1;
    [ObservableProperty] private string? _netDns2;

    private async Task LoadNetworkAsync(List<string>? notes = null)
    {
        try
        {
            var n = await _driver!.GetNetworkAsync();
            NetDhcp = n.Dhcp;
            NetIp = n.IpAddress;
            NetMask = n.SubnetMask;
            NetGateway = n.Gateway;
            NetDns1 = n.Dns1;
            NetDns2 = n.Dns2;
        }
        catch (DeviceException ex)
        {
            notes?.Add("Network: " + ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSync))]
    private async Task ApplyNetworkAsync()
    {
        var error = ValidateNetwork(NetDhcp, NetIp, NetMask, NetGateway, NetDns1, NetDns2);
        if (error is not null) { Show(error, true); return; }

        var target = NetDhcp ? "DHCP (automatic)" : $"{NetIp} / {NetMask}, gateway {(string.IsNullOrWhiteSpace(NetGateway) ? "none" : NetGateway)}";
        var reach = NetDhcp || !IsReachableFromHere(NetIp!)
            ? "\n\nThis PC isn't on that network, so Netrix will lose the connection. Add a temporary IP in the scanner to reach it afterwards."
            : "";
        if (MessageBox.Show($"Change {Host} to {target}?{reach}", "Change device IP",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;

        await RunAsync(async () =>
        {
            if (!NetDhcp && NetIp != Host && await IsIpInUseAsync(NetIp!))
            {
                Show($"{NetIp} already answers on the network. Pick a free IP so you don't create a conflict.", true);
                return;
            }
            var settings = new NetworkSettings(NetDhcp, NetIp?.Trim(), NetMask?.Trim(), NetGateway?.Trim(), NetDns1?.Trim(), NetDns2?.Trim());
            try
            {
                await _driver!.SetNetworkAsync(settings);
            }
            catch (DeviceException ex) when (ex.Message.Contains("didn't answer", StringComparison.Ordinal) || ex.Message.Contains("connect", StringComparison.Ordinal))
            {
                // The device often drops the connection mid-reply as it moves to the new IP; that's success.
            }
            var reboot = _driver!.NeedsReboot;
            var newHost = NetDhcp ? null : NetIp!.Trim();
            await DisconnectAsync();
            if (newHost is not null)
            {
                if (SelectedTarget is { } t)
                {
                    t.Host = newHost;
                    t.Refresh();
                }
                Host = newHost;
            }
            Show(newHost is null
                ? "Switched to DHCP. Run a scan to find its new IP."
                : $"IP changed to {newHost}.{(reboot ? " The device says it needs a reboot to finish." : "")} Connect again to keep working.", false);
        });
    }

    internal static string? ValidateNetwork(bool dhcp, string? ip, string? mask, string? gateway, string? dns1, string? dns2)
    {
        if (dhcp) return null;
        if (!IsIpv4(ip)) return "Enter a valid IP address.";
        if (!IsIpv4(mask) || !Ipv4Subnet.TryParse($"{ip} {mask}", out var subnet)) return "Enter a valid subnet mask, e.g. 255.255.255.0.";
        var value = Ipv4Subnet.ToUInt32(IPAddress.Parse(ip!));
        if (subnet.Value.PrefixLength < 31 && (value == subnet.Value.Network || value == subnet.Value.Broadcast))
            return $"{ip} is the network or broadcast address of {subnet}.";
        if (!string.IsNullOrWhiteSpace(gateway))
        {
            if (!IsIpv4(gateway)) return "The gateway isn't a valid IP.";
            if (!subnet.Value.Contains(IPAddress.Parse(gateway!))) return $"The gateway {gateway} isn't inside {subnet}.";
        }
        if (!string.IsNullOrWhiteSpace(dns1) && !IsIpv4(dns1)) return "DNS 1 isn't a valid IP.";
        if (!string.IsNullOrWhiteSpace(dns2) && !IsIpv4(dns2)) return "DNS 2 isn't a valid IP.";
        return null;
    }

    private static bool IsIpv4(string? text) =>
        text is not null && text.Trim().Count(c => c == '.') == 3 && IPAddress.TryParse(text.Trim(), out var a)
        && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;

    private static bool IsReachableFromHere(string ip) =>
        IPAddress.TryParse(ip, out var a) && Netrix.Discovery.Adapters.NetworkAdapters.List().Any(n => n.IsUp && n.IsOnLink(a));

    private static async Task<bool> IsIpInUseAsync(string ip)
    {
        try
        {
            using var ping = new Ping();
            var r = await ping.SendPingAsync(IPAddress.Parse(ip), 800);
            return r.Status == IPStatus.Success;
        }
        catch (PingException)
        {
            return false;
        }
    }

    // ---- Streams -------------------------------------------------------------------------

    public ObservableCollection<StreamSettings> Streams { get; } = [];
    public IReadOnlyList<string> BitrateModes { get; } = ["Constant (CBR)", "Variable (VBR)"];

    [ObservableProperty] private VideoChannel? _streamChannel;
    [ObservableProperty] private StreamSettings? _selectedStream;
    [ObservableProperty] private string? _streamCodec;
    [ObservableProperty] private string? _streamResolution;
    [ObservableProperty] private int? _streamFps;
    [ObservableProperty] private string? _streamBitrateMode;
    [ObservableProperty] private int? _streamBitrate;
    [ObservableProperty] private int? _streamGop;
    [ObservableProperty] private IReadOnlyList<string> _codecOptions = [];
    [ObservableProperty] private IReadOnlyList<string> _resolutionOptions = [];

    partial void OnStreamChannelChanged(VideoChannel? value)
    {
        ImageLoaded = false;
        _ = LoadStreamsAsync();
    }

    [RelayCommand]
    private async Task LoadStreamsAsync()
    {
        Streams.Clear();
        SelectedStream = null;
        if (_driver is null || StreamChannel is null || !Features.HasFlag(CameraFeatures.StreamRead)) return;
        try
        {
            foreach (var s in await _driver.GetStreamsAsync(StreamChannel.Number)) Streams.Add(s);
            SelectedStream = Streams.FirstOrDefault();
        }
        catch (DeviceException ex)
        {
            Show("Couldn't read stream settings: " + ex.Message, true);
        }
    }

    partial void OnSelectedStreamChanged(StreamSettings? value)
    {
        if (value is null) return;
        StreamCodec = value.Codec;
        StreamResolution = value.Width is null ? null : $"{value.Width}x{value.Height}";
        StreamFps = value.FrameRate;
        StreamBitrateMode = value.BitrateMode switch
        {
            BitrateMode.Constant => BitrateModes[0],
            BitrateMode.Variable => BitrateModes[1],
            _ => null,
        };
        StreamBitrate = value.BitrateKbps;
        StreamGop = value.Gop;
        CodecOptions = value.CodecOptions.Count > 0 ? value.CodecOptions : value.Codec is null ? [] : [value.Codec];
        var res = value.ResolutionOptions.Select(r => $"{r.Width}x{r.Height}").ToList();
        if (StreamResolution is not null && !res.Contains(StreamResolution)) res.Insert(0, StreamResolution);
        ResolutionOptions = res;
    }

    [RelayCommand(CanExecute = nameof(CanSync))]
    private Task SaveStreamAsync() => RunAsync(async () =>
    {
        if (SelectedStream is null) return;
        int? w = null, h = null;
        if (!string.IsNullOrWhiteSpace(StreamResolution))
        {
            var parts = StreamResolution.ToLowerInvariant().Replace('×', 'x').Split('x');
            if (parts.Length != 2 || !int.TryParse(parts[0], out var pw) || !int.TryParse(parts[1], out var ph))
            {
                Show("Resolution must look like 1920x1080.", true);
                return;
            }
            (w, h) = (pw, ph);
        }
        if (StreamFps is < 1 or > 60) { Show("Frame rate must be 1–60.", true); return; }
        if (StreamBitrate is < 32 or > 32768) { Show("Bitrate must be 32–32768 Kbps.", true); return; }

        var updated = SelectedStream with
        {
            Codec = StreamCodec, Width = w, Height = h, FrameRate = StreamFps, BitrateKbps = StreamBitrate, Gop = StreamGop,
            BitrateMode = StreamBitrateMode == BitrateModes[0] ? BitrateMode.Constant : StreamBitrateMode == BitrateModes[1] ? BitrateMode.Variable : BitrateMode.Unknown,
        };
        await _driver!.SetStreamAsync(updated);
        Show($"{(updated.IsMain ? "Main" : "Sub")} stream saved.{(_driver.NeedsReboot ? " The device needs a reboot to apply it." : "")}", false);
        await LoadStreamsAsync();
    });

    // ---- Maintenance ---------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(CanSync))]
    private Task BackupConfigAsync() => RunAsync(async () =>
    {
        var bytes = await _driver!.BackupConfigAsync();
        var dialog = new SaveFileDialog
        {
            Filter = "Configuration backup|*.bin;*.txt|All files|*.*",
            FileName = BackupFileName(),
        };
        if (dialog.ShowDialog() != true) return;
        await File.WriteAllBytesAsync(dialog.FileName, bytes);
        Show($"Configuration saved ({bytes.Length / 1024.0:0.#} KB). Restore it from the device's web page if needed.", false);
    });

    private string BackupFileName() =>
        $"{Safe(Info?.Model ?? "device")}_{Safe(Info?.SerialNumber ?? Host)}_{DateTime.Now:yyyyMMdd_HHmm}{(Info?.Family == BrandFamily.Dahua ? ".backup" : ".bin")}";

    [ObservableProperty] private string? _firmwarePath;
    [ObservableProperty] private IReadOnlyList<string> _firmwareErrors = [];
    [ObservableProperty] private IReadOnlyList<string> _firmwareWarnings = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartUpgradeCommand))]
    private string _firmwareConfirm = "";

    [ObservableProperty] private int _upgradePercent;
    [ObservableProperty] private string? _upgradeText;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartUpgradeCommand))]
    private bool _firmwareChecked;

    public string ConfirmWord => Info?.Model ?? "UPGRADE";
    public string? FirmwareNote => _driver?.FirmwareNote;

    [RelayCommand(CanExecute = nameof(CanSync))]
    private void ChooseFirmware()
    {
        var dialog = new OpenFileDialog { Filter = "Firmware|*.dav;*.bin;*.img|All files|*.*", Title = "Choose the firmware file for " + (Info?.Model ?? Host) };
        if (dialog.ShowDialog() != true) return;
        var length = new FileInfo(dialog.FileName).Length;
        var result = FirmwareCheck.Check(dialog.FileName, length, Info!, Features);
        FirmwarePath = dialog.FileName;
        FirmwareErrors = result.Errors;
        FirmwareWarnings = result.Warnings;
        FirmwareChecked = result.CanProceed;
        FirmwareConfirm = "";
        UpgradePercent = 0;
        UpgradeText = null;
        OnPropertyChanged(nameof(ConfirmWord));
        OnPropertyChanged(nameof(FirmwareNote));
    }

    private bool CanUpgrade() =>
        IsConnected && !IsBusy && FirmwareChecked && FirmwarePath is not null
        && string.Equals(FirmwareConfirm.Trim(), ConfirmWord, StringComparison.OrdinalIgnoreCase);

    [RelayCommand(CanExecute = nameof(CanUpgrade))]
    private Task StartUpgradeAsync() => RunAsync(async () =>
    {
        StopLive();

        // Safety rail: keep a configuration backup before touching firmware.
        if (Features.HasFlag(CameraFeatures.ConfigBackup))
        {
            UpgradeText = "Backing up the configuration first…";
            var backup = await _driver!.BackupConfigAsync();
            var folder = Path.Combine(AppPaths.DataDirectory, "backups");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, BackupFileName());
            await File.WriteAllBytesAsync(path, backup);
            UpgradeText = $"Configuration saved to {path}";
        }

        var progress = new Progress<UpgradeProgress>(p =>
        {
            UpgradePercent = p.Percent;
            UpgradeText = p.Message;
        });
        await using var file = File.OpenRead(FirmwarePath!);
        await _driver!.UpgradeFirmwareAsync(file, file.Length, progress);
        FirmwareChecked = false;
        await DisconnectAsync();
        Show("Firmware sent. Wait for the device to restart (2–5 minutes), then connect again and check the firmware version.", false);
    });

    private void ResetFirmware()
    {
        FirmwarePath = null;
        FirmwareErrors = [];
        FirmwareWarnings = [];
        FirmwareChecked = false;
        FirmwareConfirm = "";
    }

    [RelayCommand(CanExecute = nameof(CanSync))]
    private async Task RebootAsync()
    {
        if (MessageBox.Show($"Reboot {Info?.Model ?? Host} at {Host}? Recording and live view stop for 1–3 minutes.", "Reboot device",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        await RunAsync(async () =>
        {
            await _driver!.RebootAsync();
            await DisconnectAsync();
            Show("Rebooting. Connect again in a couple of minutes.", false);
        });
    }

    // ---- Batch ---------------------------------------------------------------------------

    [ObservableProperty] private string _batchStartIp = "";
    [ObservableProperty] private string _batchMask = "255.255.255.0";
    [ObservableProperty] private string _batchGateway = "";

    public IEnumerable<CameraTarget> CheckedTargets => Targets.Where(t => t.IsChecked);

    private bool CanBatch() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanBatch))]
    private Task BatchSyncTimeAsync() => RunBatchAsync("Sync time", async (driver, _, _) =>
    {
        await driver.SetTimeAsync(DateTime.Now);
        return "Time set";
    });

    [RelayCommand(CanExecute = nameof(CanBatch))]
    private async Task BatchChangeIpAsync()
    {
        var targets = CheckedTargets.ToList();
        var error = ValidateNetwork(false, BatchStartIp, BatchMask, BatchGateway, null, null);
        if (error is not null) { Show(error, true); return; }
        if (!Ipv4Subnet.TryParse($"{BatchStartIp} {BatchMask}", out var subnet)) return;
        var start = Ipv4Subnet.ToUInt32(IPAddress.Parse(BatchStartIp.Trim()));
        if (start + (uint)targets.Count - 1 >= subnet.Value.Broadcast)
        {
            Show($"Not enough addresses in {subnet} for {targets.Count} devices from {BatchStartIp}.", true);
            return;
        }
        var plan = string.Join("\n", targets.Select((t, i) => $"{t.Host} → {Ipv4Subnet.FromUInt32(start + (uint)i)}"));
        if (MessageBox.Show($"Change these IPs (mask {BatchMask}, gateway {(string.IsNullOrWhiteSpace(BatchGateway) ? "none" : BatchGateway)})?\n\n{plan}",
                "Batch IP change", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;

        await RunBatchAsync("Change IP", async (driver, target, index) =>
        {
            var newIp = Ipv4Subnet.FromUInt32(start + (uint)index).ToString();
            if (newIp != target.Host && await IsIpInUseAsync(newIp))
                throw new DeviceException($"{newIp} is already in use — skipped");
            var current = await driver.GetNetworkAsync();
            try
            {
                await driver.SetNetworkAsync(new NetworkSettings(false, newIp, BatchMask.Trim(),
                    string.IsNullOrWhiteSpace(BatchGateway) ? null : BatchGateway.Trim(), current.Dns1, current.Dns2));
            }
            catch (DeviceException ex) when (ex.Message.Contains("didn't answer", StringComparison.Ordinal))
            {
                // Moved before replying.
            }
            target.Host = newIp;
            target.Refresh();
            return $"Now {newIp}{(driver.NeedsReboot ? " (reboot needed)" : "")}";
        });
    }

    private async Task RunBatchAsync(string what, Func<ICameraDriver, CameraTarget, int, Task<string>> action)
    {
        var targets = CheckedTargets.ToList();
        if (targets.Count == 0) { Show("Tick the devices to change in the list first.", true); return; }
        if (!TryGetPassword(out var password)) return;

        IsBusy = true;
        var ok = 0;
        try
        {
            for (var i = 0; i < targets.Count; i++)
            {
                var t = targets[i];
                t.Status = "Working…";
                t.StatusOk = null;
                try
                {
                    var endpoint = new DeviceEndpoint(t.Host, Username.Trim(), password,
                        CameraDriverFactory.SuggestPort(t.Family, t.OpenPorts), t.OpenPorts.Contains(443) && !t.OpenPorts.Contains(80));
                    var (driver, _) = await CameraDriverFactory.ConnectAsync(endpoint, t.Family);
                    using (driver)
                    {
                        t.Status = await action(driver, t, i);
                    }
                    t.StatusOk = true;
                    ok++;
                }
                catch (DeviceException ex)
                {
                    t.Status = ex.Message;
                    t.StatusOk = false;
                    if (ex.IsAuthFailure)
                    {
                        // Stop early: repeating a wrong password across a site locks every device.
                        Show($"{what}: wrong password on {t.Host}. Stopped so other devices don't get locked.", true);
                        return;
                    }
                }
                catch (NotSupportedException ex)
                {
                    t.Status = ex.Message;
                    t.StatusOk = false;
                }
            }
            Show($"{what}: {ok} of {targets.Count} done.", ok != targets.Count);
        }
        finally
        {
            IsBusy = false;
        }
    }
}
