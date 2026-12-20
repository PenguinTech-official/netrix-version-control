using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Netrix.App.Services;
using Netrix.App.ViewModels.Cameras;
using Netrix.Core.Brands;
using Netrix.Core.Export;
using Netrix.Core.Models;
using Netrix.Data;
using Netrix.Data.Vault;
using Netrix.Devices.Alarm.Texecom;
using Netrix.Devices.Cameras;

namespace Netrix.App.ViewModels.Alarm;

public enum AlarmMode { Texecom, SmartDevices }

public enum TexecomSection { Zones, Areas, Log }

public sealed partial class ZoneRow(ZoneInfo info) : ObservableObject
{
    public ZoneInfo Info { get; } = info;
    public int Number => Info.Number;
    public string Name => Info.Name.Length > 0 ? Info.Name : $"Zone {Info.Number}";
    public string Type => Info.TypeText;
    public string Areas => AreaText(Info.Areas);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(IsActive), nameof(IsTrouble))]
    private ZoneState _state;

    [ObservableProperty] private bool _tested;
    [ObservableProperty] private int _activations;
    [ObservableProperty] private DateTime? _lastActive;

    public string StateText => State.Text;
    public bool IsActive => State.Condition == ZoneCondition.Active;
    public bool IsTrouble => State.Condition is ZoneCondition.Tamper or ZoneCondition.Short || State.Fault || State.Masked;

    internal static string AreaText(ulong bits)
    {
        var list = Enumerable.Range(0, 64).Where(i => (bits & (1UL << i)) != 0).Select(i => ((char)('A' + i % 26)).ToString() + (i >= 26 ? (i / 26).ToString() : "")).ToList();
        return list.Count == 0 ? "—" : string.Join(" ", list);
    }
}

public sealed partial class AreaRow(AreaInfo info) : ObservableObject
{
    public AreaInfo Info { get; } = info;
    public int Number => Info.Number;
    public string Letter => ZoneRow.AreaText(1UL << (Info.Number - 1));
    public string Name => Info.Name.Length > 0 ? Info.Name : $"Area {Info.Number}";
    public string Delays => $"Exit {Info.ExitDelay}s · Entry {Info.Entry1Delay}s";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(IsAlarm), nameof(IsArmed))]
    private AreaCondition _state;

    [ObservableProperty] private bool _isChecked;

    public string StateText => TexecomCodes.Area(State);
    public bool IsAlarm => State == AreaCondition.InAlarm;
    public bool IsArmed => State is AreaCondition.Armed or AreaCondition.PartArmed or AreaCondition.PartArmed1 or AreaCondition.PartArmed2 or AreaCondition.PartArmed3;
}

public sealed record LogRow(TexecomLogEntry Entry, string Detail)
{
    public DateTime Time => Entry.Time;
    public string Event => Entry.TypeText;
    public string Group => Entry.GroupText;
}

/// <summary>Texecom Premier Elite panels (through SmartCom / ComIP) and Ravoz / Tuya smart devices.</summary>
public sealed partial class AlarmViewModel : ObservableObject
{
    private readonly AppState _app;
    private readonly SiteRepository _repo;
    private readonly VaultService _vault;
    private readonly ScannerViewModel _scanner;
    private TexecomPanel? _panel;
    private string _typedUdl = "";

    public AlarmViewModel(AppState app, SiteRepository repo, VaultService vault, ScannerViewModel scanner)
    {
        _app = app;
        _repo = repo;
        _vault = vault;
        _scanner = scanner;
        _app.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppState.ActiveSite))
            {
                _ = RefreshTargetsAsync();
                _ = LoadTuyaAsync();
            }
        };
        TuyaDevices.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasTuyaDevices));
        Targets.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasTargets));
        _vault.StateChanged += state => Application.Current?.Dispatcher.InvokeAsync(LoadTuyaAsync);
    }

    public string Title => "Alarm & IoT";

    [ObservableProperty] private AlarmMode _mode = AlarmMode.Texecom;

    public sealed record ModeItem(AlarmMode Mode, string Label);

    public IReadOnlyList<ModeItem> Modes { get; } = [new(AlarmMode.Texecom, "Texecom panel"), new(AlarmMode.SmartDevices, "Ravoz / Tuya devices")];

    [ObservableProperty] private string? _message;
    [ObservableProperty] private bool _messageIsError;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(SyncClockCommand), nameof(RefreshZonesCommand), nameof(ArmFullCommand),
        nameof(ArmPart1Command), nameof(ArmPart2Command), nameof(ArmPart3Command), nameof(DisarmCommand), nameof(ResetCommand),
        nameof(LoadLogCommand), nameof(FindTuyaCommand), nameof(FetchCloudKeysCommand), nameof(RefreshTuyaCommand), nameof(SetDpCommand))]
    private bool _isBusy;

    private bool NotBusy() => !IsBusy;

    // ---- Device list ---------------------------------------------------------------------

    public ObservableCollection<CameraTarget> Targets { get; } = [];
    public ObservableCollection<CredentialChoice> CredentialChoices { get; } = [];
    public bool HasTargets => Targets.Count > 0;

    [ObservableProperty] private CameraTarget? _selectedTarget;
    [ObservableProperty] private string _addHost = "";

    partial void OnSelectedTargetChanged(CameraTarget? value)
    {
        if (value is null || IsConnected) return;
        Host = value.Host;
        SelectedCredential = CredentialChoices.FirstOrDefault(c => c.Credential?.Id == value.CredentialId) ?? SelectedCredential ?? CredentialChoices.FirstOrDefault();
    }

    public static bool IsAlarmPanel(DeviceKind kind, BrandFamily family, IEnumerable<int> ports) =>
        kind == DeviceKind.AlarmPanel || family == BrandFamily.Texecom || ports.Contains(TexecomPanel.DefaultPort);

    [RelayCommand]
    public async Task RefreshTargetsAsync()
    {
        var keep = SelectedTarget?.Host;
        var byHost = new Dictionary<string, CameraTarget>(StringComparer.OrdinalIgnoreCase);
        var current = SelectedCredential?.Credential?.Id;
        CredentialChoices.Clear();
        CredentialChoices.Add(new CredentialChoice(null, "Type the UDL password"));
        if (_app.ActiveSite is { } summary && await _repo.GetSiteAsync(summary.Id) is { } site)
        {
            foreach (var c in site.Credentials.Where(c => c.Kind is CredentialKind.Device or CredentialKind.DeviceGroup && !TuyaStore.IsTuya(c)).OrderBy(c => c.Title))
                CredentialChoices.Add(new CredentialChoice(c, $"{c.Title} (saved)"));
            foreach (var d in site.Devices.Where(d => d.IpAddress is not null && IsAlarmPanel(d.Kind, d.Family, Ports(d.OpenPorts))))
                byHost[d.IpAddress!] = new CameraTarget
                {
                    Host = d.IpAddress!, Brand = d.Brand, Family = d.Family, Kind = DeviceKind.AlarmPanel, Model = d.Model, Mac = d.MacAddress,
                    Name = d.DisplayName, CredentialId = d.CredentialId, Source = "Site", OpenPorts = Ports(d.OpenPorts),
                };
        }
        foreach (var row in _scanner.Devices)
        {
            var d = row.Device;
            if (!IsAlarmPanel(d.Kind, d.Family, d.OpenPorts) || byHost.ContainsKey(d.Ip.ToString())) continue;
            byHost[d.Ip.ToString()] = new CameraTarget
            {
                Host = d.Ip.ToString(), Brand = d.Brand, Family = d.Family, Kind = DeviceKind.AlarmPanel, Model = d.Model, Mac = d.Mac,
                OpenPorts = d.OpenPorts.ToList(), Source = "Scan",
            };
        }
        foreach (var added in Targets.Where(t => t.Source == "Added" && !byHost.ContainsKey(t.Host))) byHost[added.Host] = added;
        Targets.Clear();
        foreach (var t in byHost.Values.OrderBy(t => IPAddress.TryParse(t.Host, out var ip) ? Netrix.Core.Networking.Ipv4Subnet.ToUInt32(ip) : uint.MaxValue))
            Targets.Add(t);
        SelectedCredential = CredentialChoices.FirstOrDefault(c => c.Credential?.Id == current) ?? CredentialChoices[0];
        SelectedTarget = Targets.FirstOrDefault(t => t.Host == keep) ?? SelectedTarget ?? Targets.FirstOrDefault();
        OnPropertyChanged(nameof(HasTargets));
    }

    internal static List<int> Ports(string? text) =>
        (text ?? "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Select(p => int.TryParse(p, out var v) ? v : 0).Where(p => p > 0).ToList();

    [RelayCommand]
    private void AddDevice()
    {
        var host = AddHost.Trim();
        if (!IPAddress.TryParse(host, out _))
        {
            Show("Enter the SmartCom / ComIP IP address, like 192.168.1.30.", true);
            return;
        }
        var target = Targets.FirstOrDefault(t => t.Host == host);
        if (target is null)
        {
            target = new CameraTarget { Host = host, Source = "Added", Kind = DeviceKind.AlarmPanel, Brand = "Texecom" };
            Targets.Add(target);
        }
        SelectedTarget = target;
        AddHost = "";
        OnPropertyChanged(nameof(HasTargets));
    }

    // ---- Texecom connection --------------------------------------------------------------

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    private string _host = "";

    [ObservableProperty] private int _port = TexecomPanel.DefaultPort;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTypingUdl))]
    private CredentialChoice? _selectedCredential;

    public bool IsTypingUdl => SelectedCredential?.Credential is null;

    public void SetTypedUdl(string password) => _typedUdl = password;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected))]
    [NotifyCanExecuteChangedFor(nameof(SyncClockCommand), nameof(RefreshZonesCommand), nameof(ArmFullCommand), nameof(ArmPart1Command),
        nameof(ArmPart2Command), nameof(ArmPart3Command), nameof(DisarmCommand), nameof(ResetCommand), nameof(LoadLogCommand))]
    private PanelIdentity? _identity;

    public bool IsConnected => Identity is not null;

    [ObservableProperty] private string? _clockText;
    [ObservableProperty] private string? _powerText;
    [ObservableProperty] private string? _lcdText;
    [ObservableProperty] private TexecomSection _section = TexecomSection.Zones;

    public sealed record SectionItem(TexecomSection Section, string Label);

    public IReadOnlyList<SectionItem> Sections { get; } =
        [new(TexecomSection.Zones, "Zones & walk test"), new(TexecomSection.Areas, "Areas & arming"), new(TexecomSection.Log, "Event log")];

    private bool CanConnect() => !IsBusy && !string.IsNullOrWhiteSpace(Host);

    /// <summary>For screenshots and tests: connect without the 600 ms login delay.</summary>
    public static TimeSpan? LoginDelay { get; set; }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        if (!TryGetSecret(SelectedCredential, _typedUdl, "UDL password", out var udl)) return;
        await DisconnectAsync();
        await RunAsync(async () =>
        {
            var panel = await TexecomPanel.ConnectAsync(Host.Trim(), Port, udl, loginDelay: LoginDelay);
            _panel = panel;
            panel.ZoneChanged += (n, s) => OnUi(() => ApplyZone(n, s));
            panel.AreaChanged += a => OnUi(() => ApplyArea(a));
            panel.LogReceived += e => OnUi(() => LogRows.Insert(0, ToRow(e)));
            panel.Disconnected += reason => OnUi(async () =>
            {
                if (_panel != panel) return;
                await DisconnectAsync();
                Show(reason + " Connect again to continue.", true);
            });
            Identity = panel.Identity;
            Show($"Connected to {Identity.Model} ({Identity.Firmware}). Zone changes now show live.", false);
            await RememberAsync();
            await LoadPanelAsync(panel);
        });
    }

    private static void OnUi(Action action) => Application.Current?.Dispatcher.InvokeAsync(action);

    private static void OnUi(Func<Task> action) => Application.Current?.Dispatcher.InvokeAsync(action);

    private async Task LoadPanelAsync(TexecomPanel panel)
    {
        await LoadStatusAsync(panel);
        Zones.Clear();
        for (var z = 1; z <= panel.Identity.Zones; z++)
        {
            var info = await panel.GetZoneAsync(z);
            if (info.InUse) Zones.Add(new ZoneRow(info));
        }
        await RefreshZoneStates(panel);
        Areas.Clear();
        for (var a = 1; a <= panel.Identity.Areas; a++)
        {
            var info = await panel.GetAreaAsync(a);
            if (info.Name.Length > 0 || a == 1) Areas.Add(new AreaRow(info) { IsChecked = a == 1 });
        }
        await RefreshAreaStates(panel);
        UpdateWalkText();
    }

    private async Task LoadStatusAsync(TexecomPanel panel)
    {
        var clock = await panel.GetClockAsync();
        ClockText = $"{clock:dd MMM yyyy HH:mm:ss} ({CamerasViewModel.FormatDrift(clock - DateTime.Now)})";
        var p = await panel.GetPowerAsync();
        PowerText = $"System {p.SystemVolts:0.0} V · Battery {p.BatteryVolts:0.0} V";
        LcdText = await panel.GetLcdAsync();
    }

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        if (_panel is { } p)
        {
            _panel = null;
            await p.DisposeAsync();
        }
        Identity = null;
        ClockText = PowerText = LcdText = null;
    }

    private async Task RememberAsync()
    {
        if (_app.ActiveSite is not { } site || Identity is null) return;
        await _repo.UpsertDevicesAsync(site.Id,
        [
            new Device
            {
                IpAddress = Host.Trim(), Kind = DeviceKind.AlarmPanel, Brand = "Texecom", Family = BrandFamily.Texecom,
                Model = Identity.Model, Firmware = Identity.Firmware, CredentialId = SelectedCredential?.Credential?.Id,
                OpenPorts = Port.ToString(),
            },
        ]);
        if (SelectedTarget is { } t)
        {
            t.Model = Identity.Model;
            t.Status = "Connected";
            t.StatusOk = true;
            t.Refresh();
        }
    }

    private bool CanUsePanel() => !IsBusy && IsConnected;

    [RelayCommand(CanExecute = nameof(CanUsePanel))]
    private Task SyncClockAsync() => RunAsync(async () =>
    {
        await _panel!.SetClockAsync(DateTime.Now);
        await LoadStatusAsync(_panel);
        Show("Panel clock set to this PC's time.", false);
    });

    // ---- Zones & walk test ---------------------------------------------------------------

    public ObservableCollection<ZoneRow> Zones { get; } = [];

    [ObservableProperty] private bool _walkTestRunning;
    [ObservableProperty] private string? _walkTestText;

    [RelayCommand(CanExecute = nameof(CanUsePanel))]
    private Task RefreshZonesAsync() => RunAsync(async () =>
    {
        await RefreshZoneStates(_panel!);
        await LoadStatusAsync(_panel!);
    });

    private async Task RefreshZoneStates(TexecomPanel panel)
    {
        if (Zones.Count == 0) return;
        var states = await panel.GetZoneStatesAsync(1, Zones.Max(z => z.Number));
        foreach (var z in Zones) z.State = states[z.Number - 1];
    }

    internal void ApplyZone(int number, ZoneState state)
    {
        if (Zones.FirstOrDefault(z => z.Number == number) is not { } row) return;
        var wasActive = row.IsActive;
        row.State = state;
        if (row.IsActive && !wasActive)
        {
            row.LastActive = DateTime.Now;
            row.Activations++;
            if (WalkTestRunning) row.Tested = true;
            UpdateWalkText();
        }
    }

    [RelayCommand]
    private void ToggleWalkTest()
    {
        WalkTestRunning = !WalkTestRunning;
        if (WalkTestRunning)
        {
            foreach (var z in Zones)
            {
                z.Tested = false;
                z.Activations = 0;
            }
            Show("Walk test started: walk past each detector, open each door and test each glass-break. Zones tick off as they trigger. " +
                 "This only watches the panel; it doesn't put it in engineer walk-test mode.", false);
        }
        UpdateWalkText();
    }

    private void UpdateWalkText()
    {
        var detectors = Zones.Count;
        WalkTestText = WalkTestRunning
            ? $"Walk test: {Zones.Count(z => z.Tested)} of {detectors} zones tested"
            : $"{detectors} zones in use · {Zones.Count(z => z.IsActive)} active · {Zones.Count(z => z.IsTrouble)} with tamper or fault";
    }

    // ---- Areas & arming ------------------------------------------------------------------

    public ObservableCollection<AreaRow> Areas { get; } = [];

    private async Task RefreshAreaStates(TexecomPanel panel)
    {
        try
        {
            var states = await panel.GetAreaStatesAsync();
            foreach (var a in Areas) a.State = states[a.Number - 1];
        }
        catch (DeviceException)
        {
            // Older firmware without area flags: states arrive with the next area event.
        }
    }

    private void ApplyArea(AreaEvent e)
    {
        if (Areas.FirstOrDefault(a => a.Number == e.Area) is { } row) row.State = e.State;
        if (e.State == AreaCondition.InAlarm) Show($"Area {e.Area} is IN ALARM.", true);
    }

    [RelayCommand(CanExecute = nameof(CanUsePanel))]
    private Task ArmFullAsync() => ArmAsync(0, "Full arm");

    [RelayCommand(CanExecute = nameof(CanUsePanel))]
    private Task ArmPart1Async() => ArmAsync(1, "Part arm 1");

    [RelayCommand(CanExecute = nameof(CanUsePanel))]
    private Task ArmPart2Async() => ArmAsync(2, "Part arm 2");

    [RelayCommand(CanExecute = nameof(CanUsePanel))]
    private Task ArmPart3Async() => ArmAsync(3, "Part arm 3");

    private Task ArmAsync(int mode, string label) => AreaActionAsync(label, (p, areas) => p.ArmAsync(areas, mode),
        "The exit timer starts as if a user armed it at the keypad.");

    [RelayCommand(CanExecute = nameof(CanUsePanel))]
    private Task DisarmAsync() => AreaActionAsync("Disarm", (p, areas) => p.DisarmAsync(areas), null);

    [RelayCommand(CanExecute = nameof(CanUsePanel))]
    private Task ResetAsync() => AreaActionAsync("Reset", (p, areas) => p.ResetAsync(areas), "Clears a finished alarm if the panel allows a user reset.");

    private Task AreaActionAsync(string label, Func<TexecomPanel, int[], Task> action, string? note)
    {
        var areas = Areas.Where(a => a.IsChecked).ToList();
        if (areas.Count == 0)
        {
            Show("Tick the areas first.", true);
            return Task.CompletedTask;
        }
        var names = string.Join(", ", areas.Select(a => $"{a.Letter} {a.Name}"));
        if (MessageBox.Show($"{label} {names} on {Identity?.Model}?" + (note is null ? "" : "\n\n" + note), "Netrix",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return Task.CompletedTask;
        return RunAsync(async () =>
        {
            await action(_panel!, areas.Select(a => a.Number).ToArray());
            Show($"{label}: sent to {names}.", false);
            await Task.Delay(500);
            await RefreshAreaStates(_panel!);
        });
    }

    // ---- Event log -----------------------------------------------------------------------

    public ObservableCollection<LogRow> LogRows { get; } = [];

    [RelayCommand(CanExecute = nameof(CanUsePanel))]
    private Task LoadLogAsync() => RunAsync(async () =>
    {
        try
        {
            var entries = await _panel!.GetLogAsync(100);
            LogRows.Clear();
            foreach (var e in entries) LogRows.Add(ToRow(e));
            Show($"Read the newest {entries.Count} events from the panel.", false);
        }
        catch (NotSupportedException ex)
        {
            Show(ex.Message, true);
        }
    });

    private LogRow ToRow(TexecomLogEntry e)
    {
        var zone = e.Type is >= 1 and <= 21 or 68 or 104 or 105 ? Zones.FirstOrDefault(z => z.Number == e.Parameter)?.Name : null;
        var detail = zone is not null ? $"Zone {e.Parameter} {zone}"
            : e.Type is 31 or 37 or 38 or 42 or 43 or 77 or 78 or 79 or 80 or 83 or 84 or 114 or 115 ? $"User {e.Parameter}"
            : e.Parameter > 0 ? $"#{e.Parameter}" : "";
        if (e.Areas != 0) detail = (detail + " · Area " + ZoneRow.AreaText(e.Areas)).TrimStart(' ', '·');
        return new LogRow(e, detail);
    }

    [RelayCommand]
    private void ExportLog()
    {
        if (LogRows.Count == 0)
        {
            Show("Read the event log first.", true);
            return;
        }
        var dialog = new SaveFileDialog { Filter = "Excel workbook (*.xlsx)|*.xlsx", FileName = $"Texecom log {DateTime.Now:yyyy-MM-dd}.xlsx" };
        if (dialog.ShowDialog() != true) return;
        try
        {
            XlsxWriter.Write(dialog.FileName,
            [
                new XlsxSheet("Event log", ["Time", "Event", "Group", "Detail"],
                    LogRows.Select(r => new object?[] { r.Time, r.Event, r.Group, r.Detail }).ToList()),
            ]);
            Show("Saved " + Path.GetFileName(dialog.FileName), false);
        }
        catch (IOException ex)
        {
            Show("Couldn't save: " + ex.Message, true);
        }
    }

    // ---- Shared --------------------------------------------------------------------------

    private bool TryGetSecret(CredentialChoice? choice, string typed, string what, out string secret)
    {
        secret = typed;
        if (choice?.Credential is not { } c) return secret.Length > 0 || Fail($"Type the {what}.");
        if (!_vault.IsUnlocked) return Fail($"Unlock the vault on the Sites & vault page to use the saved {what}, or type it.");
        if (c.EncryptedSecret is not { Length: > 0 }) return Fail($"\"{c.Title}\" has no password saved.");
        secret = _vault.DecryptSecret(c.Id, c.EncryptedSecret);
        return true;

        bool Fail(string text)
        {
            Show(text, true);
            return false;
        }
    }

    private async Task RunAsync(Func<Task> action)
    {
        IsBusy = true;
        try
        {
            await action();
        }
        catch (DeviceException ex)
        {
            Show(ex.Message, true);
            if (ex.Message.Contains("Connect again", StringComparison.Ordinal)) await DisconnectAsync();
        }
        catch (Netrix.Devices.Tuya.TuyaException ex)
        {
            Show(ex.Message, true);
        }
        catch (ArgumentException ex)
        {
            Show(ex.Message, true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Show(string text, bool isError)
    {
        Message = text;
        MessageIsError = isError;
    }
}
