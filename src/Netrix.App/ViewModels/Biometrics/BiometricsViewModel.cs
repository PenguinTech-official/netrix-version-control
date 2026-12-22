using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
using Netrix.Devices.Biometrics;
using Netrix.Devices.Cameras;

namespace Netrix.App.ViewModels.Biometrics;

public enum BioSection { Overview, Users, Copy, Attendance }

public sealed class BioUserRow(BioUser user)
{
    public BioUser User { get; } = user;
    public string Id => User.Id;
    public string Name => User.Name;
    public string Role => User.Privilege switch
    {
        BioPrivilege.SuperAdmin => "Super admin",
        BioPrivilege.Admin => "Admin",
        BioPrivilege.Enroller => "Enroller",
        _ => "User",
    };
    public bool IsAdmin => User.IsAdmin;
    public string Card => User.Card;
    public string Notes => string.Join(" · ", new[] { User.Password.Length > 0 ? "Password" : null, User.Enabled ? null : "Disabled" }.Where(s => s is not null));
    public long SortKey => long.TryParse(User.Id, out var n) ? n : long.MaxValue;
}

public sealed record AttendanceRow(AttendanceLog Log, string Name)
{
    public DateTime Time => Log.Time;
    public string UserId => Log.UserId;
    public string Verify => Log.VerifyText;
    public string InOut => Log.InOutText;
}

public sealed record PrivilegeChoice(BioPrivilege Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>eSSL / ZKTeco terminals through ZKTeco's standalone SDK (zkemkeeper), hosted in the 32-bit helper.</summary>
public sealed partial class BiometricsViewModel : ObservableObject
{
    private const string BackupMagic = "NETRIXBIO";
    private readonly AppState _app;
    private readonly SiteRepository _repo;
    private readonly VaultService _vault;
    private readonly ScannerViewModel _scanner;
    private ZkDevice? _device;
    private string _typedCommKey = "";
    private string _backupPassword = "";

    public BiometricsViewModel(AppState app, SiteRepository repo, VaultService vault, ScannerViewModel scanner)
    {
        _app = app;
        _repo = repo;
        _vault = vault;
        _scanner = scanner;
        _app.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppState.ActiveSite)) _ = RefreshTargetsAsync();
        };
        RefreshSdk();
        if (SdkMissing) _ = AutoInstallBundledAsync();
    }

    public string Title => "Biometrics";

    /// <summary>Registers the SDK shipped with Netrix the first time it isn't found.</summary>
    private async Task AutoInstallBundledAsync()
    {
        try
        {
            SdkProgress = "Registering the ZKTeco SDK that came with Netrix…";
            if (await ZkSdkSetup.AutoInstallBundledAsync() is { } summary) Show($"{summary} was registered automatically.", false);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or UnauthorizedAccessException or IOException)
        {
            Show("Couldn't register the bundled ZKTeco SDK: " + ex.Message, true);
        }
        finally
        {
            SdkProgress = null;
            RefreshSdk();
        }
    }

    // ---- SDK -----------------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SdkMissing))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    private ZkSdkStatus _sdk = new(false, null, null, "Checking…");

    public bool SdkMissing => !Sdk.Installed;

    [ObservableProperty] private string? _sdkProgress;

    private void RefreshSdk()
    {
        try { Sdk = ZkSdk.Detect(); }
        catch (Exception ex) { Sdk = new ZkSdkStatus(false, null, null, "Couldn't check for the ZKTeco SDK: " + ex.Message); }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private Task InstallSdkAsync() => InstallSdk(null);

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private Task InstallSdkFromFolderAsync()
    {
        var dialog = new OpenFolderDialog { Title = "Choose the ZKTeco Standalone SDK folder (it contains zkemkeeper.dll)" };
        return dialog.ShowDialog() == true ? InstallSdk(dialog.FolderName) : Task.CompletedTask;
    }

    private Task InstallSdk(string? folder) => RunAsync(async () =>
    {
        try
        {
            var summary = await ZkSdkSetup.InstallAsync(folder, new Progress<string>(p => SdkProgress = p));
            Show($"{summary} is installed. You can connect to eSSL / ZKTeco devices now.", false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Show("Couldn't download the SDK from ZKTeco's GitHub. Check the internet connection, or use \"Use SDK from folder\".", true);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or UnauthorizedAccessException or FileNotFoundException or IOException)
        {
            Show("The SDK was not installed: " + ex.Message, true);
        }
        finally
        {
            SdkProgress = null;
            RefreshSdk();
        }
    });

    // ---- Device list ---------------------------------------------------------------------

    public ObservableCollection<CameraTarget> Targets { get; } = [];
    public ObservableCollection<CredentialChoice> CredentialChoices { get; } = [];
    public bool HasTargets => Targets.Count > 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    private CameraTarget? _selectedTarget;

    [ObservableProperty] private string _addHost = "";

    partial void OnSelectedTargetChanged(CameraTarget? value)
    {
        if (value is null) return;
        if (string.Equals(value.Host, Host, StringComparison.OrdinalIgnoreCase) && (IsConnected || IsBusy)) return;
        Host = value.Host;
        SelectedCredential = CredentialPicker.Pick(CredentialChoices, value.Host, value.CredentialId, SelectedCredential);
    }

    public static bool IsBiometric(DeviceKind kind, BrandFamily family, IEnumerable<int> ports) =>
        kind == DeviceKind.Biometric || family == BrandFamily.ZkTeco || ports.Contains(4370);

    [RelayCommand]
    public async Task RefreshTargetsAsync()
    {
        RefreshSdk();
        var keep = SelectedTarget?.Host;
        var checkedHosts = Targets.Where(t => t.IsChecked).Select(t => t.Host).ToHashSet();
        var byHost = new Dictionary<string, CameraTarget>(StringComparer.OrdinalIgnoreCase);

        var current = SelectedCredential?.Credential?.Id;
        CredentialChoices.Clear();
        CredentialChoices.Add(new CredentialChoice(null, "Type the Comm Key"));
        if (_app.ActiveSite is { } summary && await _repo.GetSiteAsync(summary.Id) is { } site)
        {
            foreach (var c in site.Credentials.Where(c => c.Kind is CredentialKind.Device or CredentialKind.DeviceGroup && !Netrix.App.ViewModels.Alarm.TuyaStore.IsTuya(c)).OrderBy(c => c.Title))
                CredentialChoices.Add(new CredentialChoice(c, $"{c.Title} (saved Comm Key)"));
            foreach (var d in site.Devices.Where(d => d.IpAddress is not null && IsBiometric(d.Kind, d.Family, ParsePorts(d.OpenPorts))))
                byHost[d.IpAddress!] = new CameraTarget
                {
                    Host = d.IpAddress!, Brand = d.Brand, Family = d.Family, Kind = DeviceKind.Biometric, Model = d.Model, Mac = d.MacAddress,
                    Name = d.DisplayName, CredentialId = d.CredentialId, Source = "Site", OpenPorts = ParsePorts(d.OpenPorts),
                };
        }
        foreach (var row in _scanner.Devices)
        {
            var d = row.Device;
            if (!IsBiometric(d.Kind, d.Family, d.OpenPorts)) continue;
            var ip = d.Ip.ToString();
            if (byHost.TryGetValue(ip, out var existing))
            {
                existing.Model ??= d.Model;
                continue;
            }
            byHost[ip] = new CameraTarget
            {
                Host = ip, Brand = d.Brand, Family = d.Family, Kind = DeviceKind.Biometric, Model = d.Model, Mac = d.Mac,
                OpenPorts = d.OpenPorts.ToList(), Source = "Scan",
            };
        }
        foreach (var added in Targets.Where(t => t.Source == "Added" && !byHost.ContainsKey(t.Host))) byHost[added.Host] = added;

        Targets.Clear();
        foreach (var t in byHost.Values.OrderBy(t => IPAddress.TryParse(t.Host, out var ip) ? Netrix.Core.Networking.Ipv4Subnet.ToUInt32(ip) : uint.MaxValue))
        {
            t.IsChecked = checkedHosts.Contains(t.Host);
            Targets.Add(t);
        }
        SelectedCredential = CredentialChoices.FirstOrDefault(c => c.Credential?.Id == current) ?? CredentialChoices[0];
        SelectedTarget = Targets.FirstOrDefault(t => t.Host == keep) ?? SelectedTarget ?? Targets.FirstOrDefault();
        OnPropertyChanged(nameof(HasTargets));
    }

    private static List<int> ParsePorts(string? text) =>
        (text ?? "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Select(p => int.TryParse(p, out var v) ? v : 0).Where(p => p > 0).ToList();

    [RelayCommand]
    private void AddDevice()
    {
        var host = AddHost.Trim();
        if (!IPAddress.TryParse(host, out _))
        {
            Show("Enter an IP address like 192.168.1.201.", true);
            return;
        }
        var target = Targets.FirstOrDefault(t => t.Host == host);
        if (target is null)
        {
            target = new CameraTarget { Host = host, Source = "Added", Kind = DeviceKind.Biometric };
            Targets.Add(target);
        }
        SelectedTarget = target;
        AddHost = "";
        OnPropertyChanged(nameof(HasTargets));
    }

    // ---- Connection ----------------------------------------------------------------------

    [ObservableProperty] private string _host = "";
    [ObservableProperty] private int _port = 4370;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTypingCommKey))]
    private CredentialChoice? _selectedCredential;

    public bool IsTypingCommKey => SelectedCredential?.Credential is null;

    /// <summary>The page passes the Comm Key box here.</summary>
    public void SetTypedCommKey(string key) => _typedCommKey = key;

    /// <summary>The page passes the backup PasswordBox here.</summary>
    public void SetBackupPassword(string password) => _backupPassword = password;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected), nameof(Model), nameof(CountsText), nameof(FormatText))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(SyncTimeCommand), nameof(RestartCommand), nameof(LoadUsersCommand),
        nameof(NewUserCommand), nameof(SaveUserCommand), nameof(DeleteUserCommand), nameof(EnrollFingerCommand), nameof(ClearAdminsCommand),
        nameof(CopyToTickedCommand), nameof(BackupUsersCommand), nameof(RestoreUsersCommand), nameof(DownloadLogsCommand), nameof(ClearLogsCommand))]
    private BioDeviceInfo? _info;

    public bool IsConnected => Info is not null;
    public string? Model => Info?.Model;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(SyncTimeCommand), nameof(RestartCommand), nameof(LoadUsersCommand),
        nameof(SaveUserCommand), nameof(DeleteUserCommand), nameof(EnrollFingerCommand), nameof(ClearAdminsCommand), nameof(CopyToTickedCommand),
        nameof(BackupUsersCommand), nameof(RestoreUsersCommand), nameof(DownloadLogsCommand), nameof(ExportLogsCommand), nameof(ClearLogsCommand),
        nameof(InstallSdkCommand), nameof(InstallSdkFromFolderCommand))]
    private bool _isBusy;

    private bool NotBusy() => !IsBusy;

    [ObservableProperty] private string? _message;
    [ObservableProperty] private bool _messageIsError;
    [ObservableProperty] private BioSection _section = BioSection.Overview;

    public sealed record SectionItem(BioSection Section, string Label);

    public IReadOnlyList<SectionItem> Sections { get; } =
    [
        new(BioSection.Overview, "Overview"), new(BioSection.Users, "Users & admins"),
        new(BioSection.Copy, "Copy & backup"), new(BioSection.Attendance, "Attendance"),
    ];

    private bool CanConnect() => !IsBusy && Sdk.Installed && !string.IsNullOrWhiteSpace(Host);

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        if (!TryGetCommKey(out var key)) return;
        await DisconnectAsync();
        await RunAsync(async () =>
        {
            _device = await OpenAsync(Host.Trim(), key);
            Info = _device.Info;
            Show($"Connected to {Info!.Brand} {Info.Model}.", false);
            await RememberAsync(Info);
            await LoadClockAsync();
            await LoadUsersCore();
        });
    }

    /// <summary>For tests and screenshots: replaces the zkemkeeper helper with a simulated device.</summary>
    public static Func<IZkChannel>? ChannelFactory { get; set; }

    private async Task<ZkDevice> OpenAsync(string host, int commKey) =>
        await ZkDevice.ConnectAsync(ChannelFactory?.Invoke() ?? ZkHelperProcess.Start(), host, Port, commKey);

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        if (_device is { } d)
        {
            _device = null;
            await d.DisposeAsync();
        }
        Info = null;
        DeviceTimeText = null;
        Users.Clear();
        _allUsers.Clear();
        SelectedUser = null;
    }

    private bool TryGetCommKey(out int key)
    {
        key = 0;
        var text = _typedCommKey.Trim();
        if (SelectedCredential?.Credential is { } c)
        {
            if (!_vault.IsUnlocked)
            {
                Show("Unlock the vault on the Sites & vault page to use a saved Comm Key, or type it.", true);
                return false;
            }
            if (c.EncryptedSecret is not { Length: > 0 })
            {
                Show($"\"{c.Title}\" has no Comm Key saved.", true);
                return false;
            }
            try { text = _vault.DecryptSecret(c.Id, c.EncryptedSecret).Trim(); }
            catch (CryptographicException)
            {
                Show("The saved Comm Key couldn't be decrypted.", true);
                return false;
            }
        }
        if (text.Length == 0) return true;
        if (!int.TryParse(text, out key) || key < 0 || key > 999999)
        {
            Show("The Comm Key is a number from 0 to 999999 (device menu COMM > Comm Key; usually 0).", true);
            return false;
        }
        return true;
    }

    private async Task RememberAsync(BioDeviceInfo info)
    {
        _scanner.LearnFromLogin(Host.Trim(), info.Brand, info.Model, info.SerialNumber, info.Firmware, DeviceKind.Biometric);
        if (_app.ActiveSite is not { } site) return;
        await _repo.UpsertDevicesAsync(site.Id,
        [
            new Device
            {
                IpAddress = Host.Trim(), MacAddress = info.MacAddress, Kind = DeviceKind.Biometric, Brand = info.Brand,
                Family = BrandFamily.ZkTeco, Model = info.Model, SerialNumber = info.SerialNumber, Firmware = info.Firmware,
                CredentialId = SelectedCredential?.Credential?.Id,
            },
        ]);
        if (SelectedTarget is { } t)
        {
            t.Model = info.Model;
            t.Brand = info.Brand;
            t.Status = "Connected";
            t.StatusOk = true;
            t.Refresh();
        }
    }

    // ---- Overview ------------------------------------------------------------------------

    [ObservableProperty] private string? _deviceTimeText;

    public string CountsText
    {
        get
        {
            if (Info?.Counts is not { } c) return "";
            static string Of(int? n, int? cap) => n is null ? "—" : cap is > 0 ? $"{n:N0} of {cap:N0}" : $"{n:N0}";
            var lines = new List<string>
            {
                $"Users: {Of(c.Users, c.UserCapacity)}",
                $"Admins: {c.Admins?.ToString() ?? "—"}",
                $"Fingerprints: {Of(c.Fingerprints, c.FingerprintCapacity)}",
            };
            if (Info.HasFace || c.Faces > 0) lines.Add($"Faces: {Of(c.Faces, c.FaceCapacity)}");
            lines.Add($"Attendance records: {Of(c.Logs, c.LogCapacity)}");
            return string.Join("\n", lines);
        }
    }

    public string FormatText => Info is null ? "" :
        $"Fingerprint format {Info.FingerprintAlgorithm ?? "?"}" + (Info.HasFace ? $", face format {Info.FaceAlgorithm ?? "?"}" : "");

    private async Task LoadClockAsync()
    {
        if (_device is null) return;
        var t = await _device.GetTimeAsync();
        var drift = t - DateTime.Now;
        DeviceTimeText = Math.Abs(drift.TotalSeconds) < 60
            ? $"{t:dd MMM yyyy HH:mm:ss} (matches this PC)"
            : $"{t:dd MMM yyyy HH:mm:ss} ({CamerasViewModel.FormatDrift(drift)} {(drift > TimeSpan.Zero ? "ahead of" : "behind")} this PC)";
    }

    [RelayCommand(CanExecute = nameof(ConnectedAndIdle))]
    private Task SyncTimeAsync() => RunAsync(async () =>
    {
        await _device!.SetTimeAsync(DateTime.Now);
        await LoadClockAsync();
        Show("Clock set to this PC's time.", false);
    });

    [RelayCommand(CanExecute = nameof(ConnectedAndIdle))]
    private Task RestartAsync()
    {
        if (!Confirm($"Restart {Model} at {Host}? It will be offline for about a minute.")) return Task.CompletedTask;
        return RunAsync(async () =>
        {
            await _device!.RestartAsync();
            await DisconnectAsync();
            Show("Restart sent. Connect again in about a minute.", false);
        });
    }

    private bool ConnectedAndIdle() => IsConnected && !IsBusy;

    // ---- Users ---------------------------------------------------------------------------

    private readonly List<BioUser> _allUsers = [];
    public ObservableCollection<BioUserRow> Users { get; } = [];

    public IReadOnlyList<PrivilegeChoice> Privileges { get; } =
    [
        new(BioPrivilege.User, "User"), new(BioPrivilege.Enroller, "Enroller"),
        new(BioPrivilege.Admin, "Admin"), new(BioPrivilege.SuperAdmin, "Super admin"),
    ];

    public IReadOnlyList<string> Fingers { get; } = FingerNames.All.Select(f => f.Name).ToList();

    [ObservableProperty] private string _userFilter = "";
    [ObservableProperty] private string _usersSummary = "";

    partial void OnUserFilterChanged(string value) => ApplyUserFilter();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteUserCommand), nameof(EnrollFingerCommand))]
    private BioUserRow? _selectedUser;

    [ObservableProperty] private string _editId = "";
    [ObservableProperty] private string _editName = "";
    [ObservableProperty] private PrivilegeChoice? _editPrivilege;
    [ObservableProperty] private string _editCard = "";
    [ObservableProperty] private string _editPassword = "";
    [ObservableProperty] private bool _editEnabled = true;
    [ObservableProperty] private int _enrollFinger = 6; // right index

    partial void OnSelectedUserChanged(BioUserRow? value)
    {
        if (value is null) return;
        var u = value.User;
        EditId = u.Id;
        EditName = u.Name;
        EditPrivilege = Privileges.First(p => p.Value == u.Privilege);
        EditCard = u.Card;
        EditPassword = u.Password;
        EditEnabled = u.Enabled;
    }

    [RelayCommand(CanExecute = nameof(ConnectedAndIdle))]
    private Task LoadUsersAsync() => RunAsync(LoadUsersCore);

    private async Task LoadUsersCore()
    {
        if (_device is null) return;
        var users = await _device.GetUsersAsync(templates: false, faces: false);
        _allUsers.Clear();
        _allUsers.AddRange(users);
        ApplyUserFilter();
    }

    private void ApplyUserFilter()
    {
        var f = UserFilter.Trim();
        var keep = SelectedUser?.Id;
        Users.Clear();
        foreach (var u in _allUsers
                     .Where(u => f.Length == 0 || u.Id.Contains(f, StringComparison.OrdinalIgnoreCase) || u.Name.Contains(f, StringComparison.OrdinalIgnoreCase)
                                 || u.Card.Contains(f, StringComparison.OrdinalIgnoreCase))
                     .Select(u => new BioUserRow(u)).OrderBy(r => r.SortKey).ThenBy(r => r.Id))
            Users.Add(u);
        SelectedUser = Users.FirstOrDefault(u => u.Id == keep);
        var admins = _allUsers.Count(u => u.IsAdmin);
        UsersSummary = $"{_allUsers.Count} user(s), {admins} admin(s)" + (admins == 0 && _allUsers.Count > 0 ? " — no admin: anyone can open the device menu" : "");
    }

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private void NewUser()
    {
        SelectedUser = null;
        var next = _allUsers.Select(u => long.TryParse(u.Id, out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
        EditId = next.ToString();
        EditName = "";
        EditPrivilege = Privileges[0];
        EditCard = "";
        EditPassword = "";
        EditEnabled = true;
    }

    [RelayCommand(CanExecute = nameof(ConnectedAndIdle))]
    private Task SaveUserAsync()
    {
        var user = new BioUser
        {
            Id = EditId.Trim(), Name = EditName.Trim(), Privilege = EditPrivilege?.Value ?? BioPrivilege.User,
            Card = EditCard.Trim(), Password = EditPassword.Trim(), Enabled = EditEnabled,
        };
        if (ZkDevice.Validate(user) is { } error)
        {
            Show(error, true);
            return Task.CompletedTask;
        }
        var existing = _allUsers.FirstOrDefault(u => u.Id == user.Id);
        if (existing is not null && SelectedUser?.Id != user.Id &&
            !Confirm($"User {user.Id} ({existing.Name}) already exists. Overwrite their name, role, card and password? Fingerprints stay."))
            return Task.CompletedTask;
        if (user.IsAdmin && existing?.IsAdmin != true &&
            !Confirm($"Make {user.Name} ({user.Id}) {(user.Privilege == BioPrivilege.SuperAdmin ? "a super admin" : "an admin")}? " +
                     "Admins can open the device menu, change settings and delete users."))
            return Task.CompletedTask;

        return RunAsync(async () =>
        {
            var problems = await _device!.SetUsersAsync([user], templates: false, faces: false);
            if (problems.Count > 0)
            {
                Show($"The device refused user {user.Id}: {problems[0].Reason}.", true);
                return;
            }
            await LoadUsersCore();
            SelectedUser = Users.FirstOrDefault(u => u.Id == user.Id);
            Show($"Saved user {user.Id} {user.Name}.", false);
        });
    }

    [RelayCommand(CanExecute = nameof(CanUseSelectedUser))]
    private Task DeleteUserAsync()
    {
        var u = SelectedUser!.User;
        if (!Confirm($"Delete user {u.Id} {u.Name} from {Model}, with their fingerprints, face and card? This can't be undone on the device.\n\n" +
                     "Tip: back up users first (Copy & backup tab)."))
            return Task.CompletedTask;
        return RunAsync(async () =>
        {
            await _device!.DeleteUserAsync(u.Id);
            await LoadUsersCore();
            Show($"Deleted user {u.Id}.", false);
        });
    }

    private bool CanUseSelectedUser() => ConnectedAndIdle() && SelectedUser is not null;

    [RelayCommand(CanExecute = nameof(CanUseSelectedUser))]
    private Task EnrollFingerAsync()
    {
        var u = SelectedUser!.User;
        return RunAsync(async () =>
        {
            await _device!.StartFingerEnrollAsync(u.Id, EnrollFinger);
            Show($"The device is waiting for {u.Name} ({u.Id}): place the {FingerNames.Name(EnrollFinger).ToLowerInvariant()} finger on the " +
                 "sensor 3 times. Any old template for that finger was replaced. For a face, enrol it in the device menu (User Mgt > Edit > Face).", false);
        });
    }

    [RelayCommand(CanExecute = nameof(ConnectedAndIdle))]
    private Task ClearAdminsAsync()
    {
        var admins = _allUsers.Count(u => u.IsAdmin);
        if (!Confirm($"Remove admin rights from all {admins} admin(s) on {Model}?\n\nUsers and fingerprints stay, but with no admin " +
                     "ANYONE can open the device menu until you make someone admin again. Use this when the admin is unknown or has left."))
            return Task.CompletedTask;
        return RunAsync(async () =>
        {
            await _device!.ClearAdministratorsAsync();
            await LoadUsersCore();
            Show("Admin rights removed. Make a new admin in the list now.", false);
        });
    }

    // ---- Copy & backup -------------------------------------------------------------------

    [ObservableProperty] private bool _copyFingers = true;
    [ObservableProperty] private bool _copyFaces = true;
    [ObservableProperty] private string? _copyReport;

    [RelayCommand(CanExecute = nameof(ConnectedAndIdle))]
    private Task CopyToTickedAsync()
    {
        var targets = Targets.Where(t => t.IsChecked && !string.Equals(t.Host, Host, StringComparison.OrdinalIgnoreCase)).ToList();
        if (targets.Count == 0)
        {
            Show("Tick the devices to copy to in the list on the left (not the one you are connected to).", true);
            return Task.CompletedTask;
        }
        if (!Confirm($"Copy all users{(CopyFingers ? " with fingerprints" : "")}{(CopyFaces ? " and faces" : "")} from {Model} ({Host}) to " +
                     $"{targets.Count} device(s): {string.Join(", ", targets.Select(t => t.Host))}?\n\nUsers with the same ID on those devices are overwritten. " +
                     "Netrix uses the same Comm Key for all of them."))
            return Task.CompletedTask;
        if (!TryGetCommKey(out var key)) return Task.CompletedTask;

        return RunAsync(async () =>
        {
            Show("Reading users and templates…", false);
            var users = await _device!.GetUsersAsync(CopyFingers, CopyFaces);
            var report = new StringBuilder();
            foreach (var t in targets)
            {
                t.Status = "Copying…";
                t.StatusOk = null;
                try
                {
                    await using var target = await OpenAsync(t.Host, key);
                    var (fingers, faces, note) = ZkDevice.CopyCompatibility(Info!, target.Info!);
                    var problems = await target.SetUsersAsync(users, CopyFingers && fingers, CopyFaces && faces);
                    var failedUsers = problems.Where(p => p.What == "user").Select(p => p.UserId).Distinct().Count();
                    var line = $"{t.Host} {target.Info!.Model}: {users.Count - failedUsers} of {users.Count} users copied";
                    if (note is not null) line += ". " + note;
                    if (problems.Count > 0) line += $" {problems.Count} item(s) not copied: " + string.Join("; ", problems.Take(5).Select(p => $"{p.UserId} {p.What} ({p.Reason})"))
                                                    + (problems.Count > 5 ? "…" : "");
                    report.AppendLine(line);
                    t.Status = note is null && problems.Count == 0 ? "Copied" : "Copied with notes";
                    t.StatusOk = true;
                }
                catch (DeviceException ex)
                {
                    report.AppendLine($"{t.Host}: not copied. {ex.Message}");
                    t.Status = "Failed";
                    t.StatusOk = false;
                }
            }
            CopyReport = report.ToString().TrimEnd();
            Show("Copy finished. See the report below.", false);
        });
    }

    private sealed record BioBackup(DateTimeOffset Created, string Host, BioDeviceInfo Source, IReadOnlyList<BioUser> Users);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    [RelayCommand(CanExecute = nameof(ConnectedAndIdle))]
    private Task BackupUsersAsync()
    {
        if (_backupPassword.Length < 8)
        {
            Show("Type a backup password (8+ characters) first. The file holds fingerprint data, so it is always encrypted.", true);
            return Task.CompletedTask;
        }
        var dialog = new SaveFileDialog
        {
            Filter = "Netrix biometric backup (*.nxbio)|*.nxbio",
            FileName = $"{Safe(Model ?? "device")}-{Host}-users-{DateTime.Now:yyyyMMdd-HHmm}.nxbio",
        };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        return RunAsync(async () =>
        {
            Show("Reading users, fingerprints and faces…", false);
            var users = await _device!.GetUsersAsync(templates: true, faces: true);
            var json = JsonSerializer.SerializeToUtf8Bytes(new BioBackup(DateTimeOffset.Now, Host, Info!, users), Json);
            var file = await Task.Run(() => EncryptedFile.Protect(BackupMagic, _backupPassword, json));
            await File.WriteAllBytesAsync(dialog.FileName, file);
            Show($"Backed up {users.Count} users ({users.Sum(u => u.Fingers.Count)} fingerprints, {users.Count(u => u.Face is not null)} faces) to {dialog.FileName}.", false);
        });
    }

    [RelayCommand(CanExecute = nameof(ConnectedAndIdle))]
    private Task RestoreUsersAsync()
    {
        var dialog = new OpenFileDialog { Filter = "Netrix biometric backup (*.nxbio)|*.nxbio" };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        return RunAsync(async () =>
        {
            BioBackup backup;
            try
            {
                var bytes = await File.ReadAllBytesAsync(dialog.FileName);
                var json = await Task.Run(() => EncryptedFile.Unprotect(BackupMagic, _backupPassword, bytes));
                backup = JsonSerializer.Deserialize<BioBackup>(json, Json) ?? throw new InvalidDataException("Empty backup.");
            }
            catch (CryptographicException)
            {
                Show("Wrong backup password, or the file is damaged.", true);
                return;
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                Show(ex.Message, true);
                return;
            }
            var (fingers, faces, note) = ZkDevice.CopyCompatibility(backup.Source, Info!);
            if (!Confirm($"Write {backup.Users.Count} users from the backup of {backup.Source.Model} ({backup.Host}, {backup.Created:dd MMM yyyy}) to " +
                         $"{Model} at {Host}?\n\nUsers with the same ID are overwritten.{(note is null ? "" : "\n\n" + note)}"))
                return;
            var problems = await _device!.SetUsersAsync(backup.Users, fingers, faces);
            await LoadUsersCore();
            CopyReport = problems.Count == 0 ? null : "Not restored: " + string.Join("; ", problems.Take(10).Select(p => $"{p.UserId} {p.What} ({p.Reason})"));
            Show($"Restored {backup.Users.Count} users{(problems.Count > 0 ? $" with {problems.Count} problem(s)" : "")}.{(note is null ? "" : " " + note)}", problems.Count > 0);
        });
    }

    // ---- Attendance ----------------------------------------------------------------------

    private List<AttendanceLog> _allLogs = [];
    public ObservableCollection<AttendanceRow> Logs { get; } = [];

    [ObservableProperty] private DateTime? _logsFrom = DateTime.Today.AddDays(-29);
    [ObservableProperty] private DateTime? _logsTo = DateTime.Today;
    [ObservableProperty] private string _logsSummary = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportLogsCommand), nameof(ClearLogsCommand))]
    private bool _logsLoaded;

    partial void OnLogsFromChanged(DateTime? value)
    {
        OnPropertyChanged(nameof(LogsFromText));
        ApplyLogFilter();
    }

    partial void OnLogsToChanged(DateTime? value)
    {
        OnPropertyChanged(nameof(LogsToText));
        ApplyLogFilter();
    }

    public string LogsFromText
    {
        get => LogsFrom?.ToString("yyyy-MM-dd") ?? "";
        set => LogsFrom = ParseDate(value, LogsFrom);
    }

    public string LogsToText
    {
        get => LogsTo?.ToString("yyyy-MM-dd") ?? "";
        set => LogsTo = ParseDate(value, LogsTo);
    }

    private static DateTime? ParseDate(string text, DateTime? fallback) =>
        string.IsNullOrWhiteSpace(text) ? null
        : DateTime.TryParse(text, System.Globalization.CultureInfo.CurrentCulture, System.Globalization.DateTimeStyles.None, out var d) ? d.Date
        : fallback;

    public IReadOnlyList<string> LogRanges { get; } = ["Last 30 days", "Last 7 days", "This month", "Last month", "All records"];

    [ObservableProperty] private string _logRange = "Last 30 days";

    partial void OnLogRangeChanged(string value)
    {
        var today = DateTime.Today;
        var month = new DateTime(today.Year, today.Month, 1);
        (LogsFrom, LogsTo) = value switch
        {
            "Last 7 days" => (today.AddDays(-6), today),
            "This month" => (month, today),
            "Last month" => (month.AddMonths(-1), month.AddDays(-1)),
            "All records" => ((DateTime?)null, (DateTime?)null),
            _ => (today.AddDays(-29), today),
        };
    }

    [RelayCommand(CanExecute = nameof(ConnectedAndIdle))]
    private Task DownloadLogsAsync() => RunAsync(async () =>
    {
        Show("Downloading attendance records…", false);
        if (_allUsers.Count == 0) await LoadUsersCore();
        _allLogs = (await _device!.GetLogsAsync()).ToList();
        LogsLoaded = true;
        ApplyLogFilter();
        Show($"Downloaded {_allLogs.Count:N0} records.", false);
    });

    private IEnumerable<AttendanceRow> FilteredLogs()
    {
        var names = _allUsers.GroupBy(u => u.Id).ToDictionary(g => g.Key, g => g.First().Name);
        var from = LogsFrom?.Date ?? DateTime.MinValue;
        var to = (LogsTo?.Date ?? DateTime.MaxValue.Date).AddDays(1);
        return _allLogs.Where(l => l.Time >= from && l.Time < to)
            .Select(l => new AttendanceRow(l, names.TryGetValue(l.UserId, out var n) ? n : ""));
    }

    private void ApplyLogFilter()
    {
        Logs.Clear();
        var rows = FilteredLogs().ToList();
        // Newest first; the grid virtualises, but keep the UI responsive on very large logs.
        foreach (var r in rows.OrderByDescending(r => r.Time).Take(20000)) Logs.Add(r);
        LogsSummary = !LogsLoaded ? "" :
            $"{rows.Count:N0} of {_allLogs.Count:N0} records in range" + (rows.Count > 20000 ? " (newest 20,000 shown; export has all)" : "");
    }

    private bool CanExportLogs() => LogsLoaded && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanExportLogs))]
    private void ExportLogs()
    {
        var dialog = new SaveFileDialog
        {
            Filter = "Excel workbook (*.xlsx)|*.xlsx|CSV file (*.csv)|*.csv",
            FileName = $"{Safe(Model ?? "device")}-{Host}-attendance-{DateTime.Now:yyyyMMdd}.xlsx",
        };
        if (dialog.ShowDialog() != true) return;
        var rows = FilteredLogs().OrderBy(r => r.Time).ToList();
        try
        {
            string[] headers = ["User ID", "Name", "Date & time", "Verified by", "State", "Work code", "Device"];
            var device = $"{Model} {Host}";
            if (dialog.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            {
                var sb = new StringBuilder(string.Join(',', headers)).Append("\r\n");
                foreach (var r in rows)
                    sb.AppendJoin(',', new[] { r.UserId, r.Name, r.Time.ToString("yyyy-MM-dd HH:mm:ss"), r.Verify, r.InOut, r.Log.WorkCode.ToString(), device }.Select(Csv)).Append("\r\n");
                File.WriteAllText(dialog.FileName, sb.ToString(), new UTF8Encoding(true));
            }
            else
            {
                XlsxWriter.Write(dialog.FileName, new XlsxSheet("Attendance", headers,
                    rows.Select(r => (IReadOnlyList<object?>)[r.UserId, r.Name, r.Time, r.Verify, r.InOut, r.Log.WorkCode, device])));
            }
            Show($"Exported {rows.Count:N0} records to {dialog.FileName}.", false);
        }
        catch (IOException ex)
        {
            Show("Couldn't save the file: " + ex.Message, true);
        }
    }

    [RelayCommand(CanExecute = nameof(CanClearLogs))]
    private Task ClearLogsAsync()
    {
        if (!Confirm($"Delete ALL {_allLogs.Count:N0} attendance records from {Model} at {Host}?\n\nThis can't be undone. Export them first if anyone " +
                     "(payroll, HR software) still needs them."))
            return Task.CompletedTask;
        return RunAsync(async () =>
        {
            await _device!.ClearLogsAsync();
            _allLogs = [];
            ApplyLogFilter();
            await _device.GetInfoAsync();
            Info = _device.Info;
            Show("Attendance records deleted from the device.", false);
        });
    }

    private bool CanClearLogs() => ConnectedAndIdle() && LogsLoaded;

    // ---- Helpers -------------------------------------------------------------------------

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
            if (_device is not null && ex.Message.Contains("Connect again", StringComparison.Ordinal)) await DisconnectAsync();
        }
        catch (IOException ex)
        {
            Show("Couldn't use the file: " + ex.Message, true);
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

    private static bool Confirm(string text) =>
        Views.Dialog.Confirm("Are you sure?", text, "Continue");

    private static string Safe(string text) => string.Concat(text.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    private static string Csv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value[0] is '=' or '+' or '-' or '@') value = "'" + value;
        return value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
    }
}
