using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Netrix.Core.Brands;
using Netrix.Core.Networking;
using Netrix.Devices.Cameras;
using Netrix.Devices.Cameras.Setup;

namespace Netrix.App.ViewModels.Cameras;

/// <summary>A line in the new-device setup log or the recording check.</summary>
public sealed record SetupLine(string Text, bool? Ok)
{
    public string Time { get; } = DateTime.Now.ToString("HH:mm:ss");
}

public sealed partial class CamerasViewModel
{
    // ---- New devices: activate / initialise, then give each its own IP ---------------------

    public ObservableCollection<CameraTarget> NewDevices { get; } = [];
    public ObservableCollection<SetupLine> SetupLog { get; } = [];
    public bool HasNewDevices => NewDevices.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SetupPasswordHint))]
    private string _setupPassword = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SetupPasswordHint))]
    private string _setupConfirm = "";

    [ObservableProperty] private bool _setupChangeIp = true;
    [ObservableProperty] private string _setupStartIp = "192.168.1.101";
    [ObservableProperty] private string _setupMask = "255.255.255.0";
    [ObservableProperty] private string _setupGateway = "192.168.1.1";

    public string SetupPasswordHint =>
        SetupPassword.Length == 0 ? "8–16 characters, at least two of: lower case, upper case, digits, symbols."
        : SetupPassword is { Length: > 0 } && SetupConfirm.Length > 0 && SetupConfirm != SetupPassword ? "The two passwords don't match."
        : Netrix.Devices.Cameras.Setup.SetupPassword.Problem(SetupPassword) ?? "Strength: " + Netrix.Devices.Cameras.Setup.SetupPassword.Strength(SetupPassword);

    /// <summary>List every Hikvision / Prama / CP Plus / Dahua device here, not only those discovery flagged as new
    /// (some firmware doesn't say it's uninitialised). Already set-up devices are skipped safely.</summary>
    [ObservableProperty] private bool _setupShowAll;

    partial void OnSetupShowAllChanged(bool value) => RefreshNewDevices();

    private void RefreshNewDevices()
    {
        NewDevices.Clear();
        foreach (var t in Targets.Where(t => t.NeedsSetup || (SetupShowAll && t.Family is BrandFamily.Hikvision or BrandFamily.Dahua))) NewDevices.Add(t);
        OnPropertyChanged(nameof(HasNewDevices));
    }

    private void Log(string text, bool? ok) => SetupLog.Insert(0, new SetupLine(text, ok));

    [RelayCommand(CanExecute = nameof(CanBatch))]
    private async Task SetupDevicesAsync()
    {
        var targets = NewDevices.Where(t => t.IsChecked).ToList();
        if (targets.Count == 0) { Show("Tick the new devices to set up. Scan first if the list is empty.", true); return; }
        if (Netrix.Devices.Cameras.Setup.SetupPassword.Problem(SetupPassword, SetupConfirm) is { } problem) { Show(problem, true); return; }

        if (SetupChangeIp)
        {
            if (ValidateNetwork(false, SetupStartIp, SetupMask, SetupGateway, null, null) is { } error) { Show(error, true); return; }
            _setupNext = Ipv4Subnet.ToUInt32(IPAddress.Parse(SetupStartIp.Trim()));
        }
        var dahua = targets.Count(t => t.Family != BrandFamily.Hikvision);
        var plan = $"Admin password: the one you typed ({SetupPassword.Length} characters)\n" +
                   (SetupChangeIp ? $"New IPs from {SetupStartIp}, mask {SetupMask}, gateway {(string.IsNullOrWhiteSpace(SetupGateway) ? "none" : SetupGateway)}\n" : "IPs stay as they are\n") +
                   (dahua > 0 ? "\nCP Plus / Dahua: Netrix tries to set them up itself. If a model doesn't accept that, it opens the device's setup page in your browser for you to finish." : "");
        if (!Views.Dialog.Confirm($"Set up {targets.Count} new device(s)?", plan, "Start")) return;

        IsBusy = true;
        var done = 0;
        try
        {
            foreach (var group in targets.GroupBy(t => t.Host).ToList())
            {
                var host = group.Key;
                var first = group.First();
                if (!IPAddress.TryParse(host, out var ip)) continue;
                if (_scanner.MakeReachable(ip) is { } reach) { Log($"{host}: {reach}", false); continue; }

                // Several factory devices can share one IP. Each pass sets up whichever answers,
                // moves it away, and asks again — until nothing new answers there.
                for (var pass = 0; pass < 32; pass++)
                {
                    await FlushArpAsync(host);
                    object? result = first.Family == BrandFamily.Hikvision
                        ? await SetupHikvisionAsync(host)
                        : await SetupDahuaAsync(host, first);
                    if (result is null) break;                         // nothing (more) to do here
                    if (!SetupChangeIp) { done++; (result as IDisposable)?.Dispose(); break; }  // can't reach a second one without moving the first

                    var newIp = await NextFreeIpAsync();
                    if (newIp is null) { Log("No free IP left in that range. Stopped.", false); return; }
                    var moved = result switch
                    {
                        ICameraDriver d => await MoveAsync(d, newIp),
                        Netrix.Devices.Cameras.Dahua.DahuaRpcSession rpc => await MoveAsync(rpc, newIp),
                        _ => false,
                    };
                    (result as IDisposable)?.Dispose();
                    if (!moved) break;
                    done++;
                    await Task.Delay(1500);
                    await Task.Delay(1500);
                }
                foreach (var t in group) { t.NeedsSetup = false; t.IsChecked = false; t.Refresh(); }
            }
            Show(done == 0 ? "Nothing was set up. See the log below." : $"Set up {done} device(s). Scan again to see them at their new IPs.", done == 0);
        }
        finally
        {
            IsBusy = false;
            RefreshNewDevices();
        }

        // Pick the new password for Connect, so the next step is one click.
        if (done > 0)
        {
            SelectedCredential = CredentialChoices.FirstOrDefault();
            Username = "admin";
            SetTypedPassword(SetupPassword);
        }
    }

    /// <summary>Activates the Hikvision/Prama device answering at <paramref name="host"/>; returns a logged-in driver, or null when there's nothing to do.</summary>
    private async Task<ICameraDriver?> SetupHikvisionAsync(string host)
    {
        var status = await HikvisionActivation.GetStatusAsync(host);
        if (status == HikvisionActivation.Status.NotActivated)
        {
            try
            {
                await HikvisionActivation.ActivateAsync(host, SetupPassword);
                Log($"{host}: activated", true);
            }
            catch (DeviceException ex)
            {
                Log($"{host}: activation failed — {ex.Message}", false);
                return null;
            }
        }
        else if (status == HikvisionActivation.Status.Unknown)
        {
            return null; // nobody (left) at this IP, or not a Hikvision activation endpoint
        }
        return await LoginAsync(host, BrandFamily.Hikvision, status == HikvisionActivation.Status.Activated);
    }

    /// <summary>
    /// Dahua / CP Plus: tries Netrix's own first-time setup, and falls back to the device's setup page in the
    /// browser. Returns a logged-in CGI driver, or an RPC session when the CGI API is off (new firmware), or null.
    /// </summary>
    private async Task<object?> SetupDahuaAsync(string host, CameraTarget target)
    {
        var name = target.Model ?? target.Brand ?? "the device";
        if (await DahuaLoginAsync(host) is { } already) { Log($"{host}: already set up with this password", true); return already; }

        Log($"{host}: setting up {name}…", null);
        var (ok, detail) = await Netrix.Devices.Cameras.Dahua.DahuaRpcSession.TryInitialiseAsync(host, SetupPassword);
        if (!ok && detail.StartsWith("it didn't answer", StringComparison.Ordinal))
        {
            Log($"{host}: nothing (more) answering", null);
            return null;
        }
        if (ok)
        {
            Log($"{host}: initialised by Netrix", true);
        }
        else
        {
            Log($"{host}: automatic setup didn't work — {detail}. Opening its setup page.", null);
            try { Process.Start(new ProcessStartInfo($"http://{host}/") { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { }
            var go = Views.Dialog.Confirm($"Initialise {name} at {host}",
                "Its setup page is open in your browser.\n\n1. Choose the region and time zone.\n2. Set the admin password to the same one you typed in Netrix.\n3. Skip or fill the recovery email, then finish.\n\nPress Continue when the page shows the login screen.",
                "Continue", Views.DialogKind.Info);
            if (!go) { Log($"{host}: skipped", null); return null; }
        }

        if (await DahuaLoginAsync(host) is { } session)
        {
            if (!ok) Log($"{host}: initialised", true);
            return session;
        }
        Log($"{host}: can't log in with the new password. Check it was typed the same in the browser.", false);
        return null;
    }

    /// <summary>Logs in to a Dahua / CP Plus as admin: the CGI driver when CGI is on, else the web page's RPC.</summary>
    private async Task<object?> DahuaLoginAsync(string host)
    {
        if (await LoginAsync(host, BrandFamily.Dahua, quiet: true) is { } driver) return driver;
        var rpc = new Netrix.Devices.Cameras.Dahua.DahuaRpcSession(new DeviceEndpoint(host, "admin", SetupPassword));
        if (await rpc.LoginAsync() == Netrix.Devices.Cameras.Dahua.RpcLogin.Ok) return rpc;
        rpc.Dispose();
        return null;
    }

    private async Task<bool> MoveAsync(Netrix.Devices.Cameras.Dahua.DahuaRpcSession rpc, string newIp)
    {
        var host = rpc.Endpoint.Host;
        if (!await rpc.SetStaticIpAsync(newIp, SetupMask.Trim(), string.IsNullOrWhiteSpace(SetupGateway) ? null : SetupGateway.Trim()))
        {
            Log($"{host}: couldn't change the IP. Change it on the device's page, or turn on CGI and use the Settings tab.", false);
            return false;
        }
        Log($"{host} → {newIp}", true);
        _scanner.MakeReachable(IPAddress.Parse(newIp));
        return true;
    }

    private async Task<ICameraDriver?> LoginAsync(string host, BrandFamily family, bool quiet)
    {
        var driver = CameraDriverFactory.Create(family, new DeviceEndpoint(host, "admin", SetupPassword));
        try
        {
            await driver.GetInfoAsync();
            if (quiet && family == BrandFamily.Hikvision) Log($"{host}: already activated with this password", true);
            return driver;
        }
        catch (DeviceException ex)
        {
            driver.Dispose();
            if (!quiet || family == BrandFamily.Hikvision)
                Log(ex.IsAuthFailure ? $"{host}: already set up with a different password — skipped" : $"{host}: {ex.Message}", false);
            return null;
        }
    }

    private async Task<bool> MoveAsync(ICameraDriver driver, string newIp)
    {
        var host = driver.Endpoint.Host;
        try
        {
            var current = await driver.GetNetworkAsync();
            try
            {
                await driver.SetNetworkAsync(new NetworkSettings(false, newIp, SetupMask.Trim(),
                    string.IsNullOrWhiteSpace(SetupGateway) ? null : SetupGateway.Trim(), current.Dns1, current.Dns2));
            }
            catch (DeviceException ex) when (ex.Message.Contains("didn't answer", StringComparison.Ordinal))
            {
                // It moved before replying.
            }
            Log($"{host} → {newIp}{(driver.NeedsReboot ? " (reboots to apply)" : "")}", true);
            _scanner.MakeReachable(IPAddress.Parse(newIp));
            return true;
        }
        catch (DeviceException ex)
        {
            Log($"{host}: couldn't change the IP — {ex.Message}", false);
            return false;
        }
        finally
        {
            driver.Dispose();
        }
    }

    private uint _setupNext;

    /// <summary>The next IP from the start address that doesn't answer a ping.</summary>
    private async Task<string?> NextFreeIpAsync()
    {
        if (!Ipv4Subnet.TryParse($"{SetupStartIp} {SetupMask}", out var subnet)) return null;
        for (; _setupNext < subnet.Value.Broadcast; _setupNext++)
        {
            var ip = Ipv4Subnet.FromUInt32(_setupNext).ToString();
            if (!await IsIpInUseAsync(ip)) { _setupNext++; return ip; }
            Log($"{ip} is already in use — skipped", null);
        }
        return null;
    }

    /// <summary>Forget the MAC Windows cached for the factory IP, so the next device there gets answered.</summary>
    private static Task FlushArpAsync(string ip) =>
        Netrix.Discovery.Tools.PcNetwork.RunAsync("arp", ["-d", ip], CancellationToken.None, 5);

    [RelayCommand]
    private void OpenDevicePage(CameraTarget? target)
    {
        if (target is null) return;
        try { Process.Start(new ProcessStartInfo($"http://{target.Host}/") { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    // ---- Recording check (Overview) -----------------------------------------------------------

    public ObservableCollection<SetupLine> RecordingChecks { get; } = [];

    [RelayCommand(CanExecute = nameof(CanBatch))]
    private Task CheckRecordingAsync() => _driver is null ? Task.CompletedTask : RunAsync(async () =>
    {
        RecordingChecks.Clear();
        var to = DateTime.Now;
        var from = to.AddHours(-2);
        var channels = Channels.Where(c => c.Online != false).ToList();
        if (channels.Count == 0) { RecordingChecks.Add(new("No online channels to check.", null)); return; }
        var unknown = 0;
        foreach (var ch in channels)
        {
            var has = await _driver.HasRecordingAsync(ch.Number, from, to);
            if (has is null) unknown++;
            RecordingChecks.Add(new($"{ch.Number:00}  {ch.Name}", has));
        }
        var missing = RecordingChecks.Count(r => r.Ok == false);
        Show(unknown == channels.Count
                ? "This device didn't answer the recording search. Check playback on the device itself."
                : missing == 0 ? $"All {channels.Count} online channel(s) recorded in the last 2 hours."
                : $"{missing} channel(s) have no recording in the last 2 hours — check the schedule and disk.",
            unknown != channels.Count && missing > 0);
    });

    // ---- Calculators --------------------------------------------------------------------------

    public CctvCalculator Calc { get; } = new();
}
