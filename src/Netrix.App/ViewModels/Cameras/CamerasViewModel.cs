using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibVLCSharp.Shared;
using Microsoft.Win32;
using Netrix.App.Services;
using Netrix.Core.Brands;
using Netrix.Core.Models;
using Netrix.Data;
using Netrix.Data.Vault;
using Netrix.Devices.Cameras;

namespace Netrix.App.ViewModels.Cameras;

public enum CameraSection { Overview, Live, Settings, NvrCameras, Users, Maintenance, Setup, Batch, Calculators }

public sealed partial class CamerasViewModel : ObservableObject, IDisposable
{
    private readonly AppState _app;
    private readonly SiteRepository _repo;
    private readonly VaultService _vault;
    private readonly ScannerViewModel _scanner;
    private readonly VideoService _video;
    private ICameraDriver? _driver;
    private string _password = "";

    public CamerasViewModel(AppState app, SiteRepository repo, VaultService vault, ScannerViewModel scanner, VideoService video)
    {
        _app = app;
        _repo = repo;
        _vault = vault;
        _scanner = scanner;
        _video = video;
        _app.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppState.ActiveSite)) _ = RefreshTargetsAsync();
        };
    }

    public string Title => "Cameras & NVR";

    // ---- Device list ---------------------------------------------------------------------

    public ObservableCollection<CameraTarget> Targets { get; } = [];
    public ObservableCollection<CredentialChoice> CredentialChoices { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    private CameraTarget? _selectedTarget;

    [ObservableProperty] private string _addHost = "";

    partial void OnSelectedTargetChanged(CameraTarget? value)
    {
        if (value is null) return;
        // A list refresh re-selects the same device; keep the port and login that are working.
        if (string.Equals(value.Host, Host, StringComparison.OrdinalIgnoreCase) && (IsConnected || IsBusy)) return;
        Host = value.Host;
        Port = CameraDriverFactory.SuggestPort(value.Family, value.OpenPorts);
        UseHttps = Port is 443 or 8443 || (value.OpenPorts.Contains(443) && !value.OpenPorts.Contains(80) && Port != 2020);
        if (UseHttps && Port == 80) Port = 443;
        SelectedCredential = CredentialPicker.Pick(CredentialChoices, value.Host, value.CredentialId, SelectedCredential);
    }

    [RelayCommand]
    public async Task RefreshTargetsAsync()
    {
        var keep = SelectedTarget?.Host;
        var checkedHosts = Targets.Where(t => t.IsChecked).Select(t => t.Host).ToHashSet();
        var byHost = new Dictionary<string, CameraTarget>(StringComparer.OrdinalIgnoreCase);

        CredentialChoices.Clear();
        CredentialChoices.Add(new CredentialChoice(null, "Type username and password"));

        if (_app.ActiveSite is { } summary && await _repo.GetSiteAsync(summary.Id) is { } site)
        {
            foreach (var c in site.Credentials.Where(c => c.Kind is CredentialKind.Device or CredentialKind.DeviceGroup && !Netrix.App.ViewModels.Alarm.TuyaStore.IsTuya(c)).OrderBy(c => c.Title))
                CredentialChoices.Add(new CredentialChoice(c, $"{c.Title} ({c.Username ?? "no user"})"));

            foreach (var d in site.Devices.Where(d => d.IpAddress is not null && CameraTarget.IsVideoDevice(d.Kind, d.Family)))
            {
                byHost[d.IpAddress!] = new CameraTarget
                {
                    Host = d.IpAddress!, Brand = d.Brand, Family = d.Family, Kind = d.Kind, Model = d.Model, Mac = d.MacAddress,
                    Name = d.DisplayName, CredentialId = d.CredentialId, Source = "Site",
                    OpenPorts = ParsePorts(d.OpenPorts),
                };
            }
        }

        foreach (var row in _scanner.Devices)
        {
            var d = row.Device;
            if (!CameraTarget.IsVideoDevice(d.Kind, d.Family)) continue;
            var ip = d.Ip.ToString();
            var fresh = NeedsSetup(d);
            if (byHost.TryGetValue(ip, out var existing))
            {
                existing.OpenPorts = d.OpenPorts.ToList();
                existing.Model ??= d.Model;
                existing.NeedsSetup = fresh;
                continue;
            }
            byHost[ip] = new CameraTarget
            {
                Host = ip, Brand = d.Brand, Family = d.Family, Kind = d.Kind, Model = d.Model, Mac = d.Mac,
                OpenPorts = d.OpenPorts.ToList(), Source = "Scan", NeedsSetup = fresh, Serial = d.SerialNumber,
            };
        }

        foreach (var added in Targets.Where(t => t.Source == "Added" && !byHost.ContainsKey(t.Host))) byHost[added.Host] = added;

        Targets.Clear();
        foreach (var t in byHost.Values.OrderBy(t => IPAddress.TryParse(t.Host, out var ip) ? Netrix.Core.Networking.Ipv4Subnet.ToUInt32(ip) : uint.MaxValue))
        {
            t.IsChecked = checkedHosts.Contains(t.Host);
            Targets.Add(t);
        }
        SelectedTarget = Targets.FirstOrDefault(t => t.Host == keep) ?? SelectedTarget ?? Targets.FirstOrDefault();
        SelectedCredential ??= CredentialChoices[0];
        OnPropertyChanged(nameof(HasTargets));
        RefreshNewDevices();
    }

    private static bool NeedsSetup(Netrix.Discovery.Model.DiscoveredDevice d) =>
        d.Family is BrandFamily.Hikvision or BrandFamily.Dahua &&
        d.Notes.Any(n => n.StartsWith("Not activated", StringComparison.OrdinalIgnoreCase) || n.StartsWith("Not initialised", StringComparison.OrdinalIgnoreCase));

    public bool HasTargets => Targets.Count > 0;

    private static IReadOnlyCollection<int> ParsePorts(string? text) =>
        (text ?? "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Select(p => int.TryParse(p, out var v) ? v : 0).Where(p => p > 0).ToList();

    [RelayCommand]
    private void AddDevice()
    {
        var host = AddHost.Trim();
        if (!IPAddress.TryParse(host, out _) && Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            Message = "Enter an IP address like 192.168.1.64.";
            return;
        }
        var target = Targets.FirstOrDefault(t => t.Host == host);
        if (target is null)
        {
            target = new CameraTarget { Host = host, Source = "Added" };
            Targets.Add(target);
        }
        SelectedTarget = target;
        AddHost = "";
        OnPropertyChanged(nameof(HasTargets));
    }

    // ---- Connection ----------------------------------------------------------------------

    [ObservableProperty] private string _host = "";
    [ObservableProperty] private int _port = 80;
    [ObservableProperty] private bool _useHttps;
    [ObservableProperty] private string _username = "admin";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTypingPassword))]
    private CredentialChoice? _selectedCredential;

    public bool IsTypingPassword => SelectedCredential?.Credential is null;

    partial void OnSelectedCredentialChanged(CredentialChoice? value)
    {
        if (value?.Credential?.Username is { } user) Username = user;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected), nameof(IsDisconnected))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(PlayCommand), nameof(SnapshotCommand), nameof(SyncTimeCommand),
        nameof(ApplyNetworkCommand), nameof(SaveStreamCommand), nameof(BackupConfigCommand), nameof(ChooseFirmwareCommand), nameof(RebootCommand))]
    private CameraInfo? _info;

    public bool IsConnected => Info is not null;
    public bool IsDisconnected => Info is null;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(DisconnectCommand), nameof(SyncTimeCommand), nameof(ApplyNetworkCommand), nameof(SaveStreamCommand),
        nameof(BackupConfigCommand), nameof(StartUpgradeCommand), nameof(RebootCommand), nameof(BatchSyncTimeCommand), nameof(BatchChangeIpCommand), nameof(SetupDevicesCommand), nameof(CheckRecordingCommand))]
    private bool _isBusy;

    [ObservableProperty] private string? _message;
    [ObservableProperty] private bool _messageIsError;

    [ObservableProperty] private CameraSection _section = CameraSection.Overview;

    public sealed record SectionItem(CameraSection Section, string Label);

    public IReadOnlyList<SectionItem> Sections { get; } =
    [
        new(CameraSection.Overview, "Overview"), new(CameraSection.Live, "Live view"), new(CameraSection.Settings, "Settings"),
        new(CameraSection.NvrCameras, "NVR cameras"), new(CameraSection.Users, "Users"), new(CameraSection.Maintenance, "Backup & firmware"),
        new(CameraSection.Setup, "New devices"), new(CameraSection.Batch, "Batch"), new(CameraSection.Calculators, "Calculators"),
    ];

    partial void OnSectionChanged(CameraSection value)
    {
        if (value != CameraSection.Live)
        {
            _ = PtzStopAsync();
            StopLive();
        }
        if (value == CameraSection.Users && IsConnected && CameraUsers.Count == 0) _ = LoadCameraUsersAsync();
        if (value == CameraSection.NvrCameras && IsConnected && NvrCameras.Count == 0) _ = LoadNvrCamerasAsync();
        if (value == CameraSection.Settings && IsConnected && HasImage && !ImageLoaded && !IsBusy) _ = LoadImageAsync();
        if (value == CameraSection.Setup)
        {
            RefreshNewDevices();
            // Only ones the scan says are new; "Show all" also lists working devices, which are never ticked for you.
            if (!NewDevices.Any(t => t.IsChecked)) foreach (var t in NewDevices.Where(t => t.NeedsSetup)) t.IsChecked = true;
        }
    }

    public string? Protocol => _driver?.Protocol;
    public CameraFeatures Features => _driver?.Features ?? CameraFeatures.None;

    /// <summary>The page passes the PasswordBox text here (PasswordBox can't be bound).</summary>
    public void SetTypedPassword(string password) => _password = password;

    private bool CanConnect() => !IsBusy && !string.IsNullOrWhiteSpace(Host);

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        if (!TryGetPassword(out var password)) return;
        await DisconnectAsync();
        await RunAsync(async () =>
        {
            var endpoint = new DeviceEndpoint(Host.Trim(), Username.Trim(), password, Port, UseHttps);
            // Found on another IP series by the scan: add a temporary IP so this PC can reach it.
            if (System.Net.IPAddress.TryParse(endpoint.Host, out var ip) && await _scanner.MakeReachableAsync(ip) is { } unreachable)
                Show(unreachable, true);
            var (driver, info) = await CameraDriverFactory.ConnectAsync(endpoint, SelectedTarget?.Family ?? BrandFamily.Unknown);
            _driver = driver;
            Info = info;
            OnPropertyChanged(nameof(Protocol));
            OnPropertyChanged(nameof(Features));
            RefreshExtras();
            var brand = (info.Manufacturer ?? SelectedTarget?.Brand ?? "").ToLowerInvariant();
            var maker = brand.Contains("hik") || brand.Contains("prama") ? "Hikvision / Prama"
                : brand.Contains("dahua") || brand.Contains("cp plus") || brand.Contains("cpplus") || brand.Contains("cp-plus") ? "CP Plus / Dahua" : null;
            if (driver.Family == BrandFamily.Onvif && maker is not null)
                Show($"Connected over ONVIF, which only gives basic settings (no firmware upgrade, NVR cameras or users). " +
                     (maker.StartsWith("CP", StringComparison.Ordinal)
                         ? "For everything, turn on CGI: web page → Settings → Network → System Service (or Security → System Service) → tick CGI → Apply, then connect again."
                         : "For everything, turn on ISAPI / HTTP: web page → Configuration → Network → Advanced → Integration Protocol → enable ISAPI, then connect again."), true);
            else if (Netrix.Devices.Http.DeviceHttp.SentPlainPassword(endpoint.Host))
                Show($"Connected over {driver.Protocol}. This device takes the password unprotected, so others on this network could read it. " +
                     "Use HTTPS if it has it, or set its web login to Digest.", true);
            else
                Show($"Connected over {driver.Protocol}.", false);
            await RememberAsync(info);
            await LoadOverviewAsync();
            // Already on a tab that normally loads when it's opened.
            if (Section == CameraSection.NvrCameras && HasNvrCameras) await LoadNvrCore();
            if (Section == CameraSection.Users && HasUsers) await LoadCameraUsersCore();
        });
    }

    private bool TryGetPassword(out string password)
    {
        password = _password;
        if (SelectedCredential?.Credential is not { } c) return true;
        if (!_vault.IsUnlocked)
        {
            Show("Unlock the vault on the Sites & vault page to use saved passwords, or choose \"Type username and password\".", true);
            return false;
        }
        if (c.EncryptedSecret is not { Length: > 0 })
        {
            Show($"\"{c.Title}\" has no password saved.", true);
            return false;
        }
        password = _vault.DecryptSecret(c.Id, c.EncryptedSecret);
        _vault.Touch();
        return true;
    }

    /// <summary>Saves what we learned (model, serial, firmware, which saved password works) to the active site.</summary>
    private async Task RememberAsync(CameraInfo info)
    {
        _scanner.LearnFromLogin(Host.Trim(), info.Manufacturer, info.Model, info.SerialNumber, info.Firmware, info.Kind);
        if (_app.ActiveSite is not { } site) return;
        var device = new Device
        {
            IpAddress = Host.Trim(), MacAddress = info.MacAddress, Kind = info.Kind,
            Brand = info.Manufacturer, Family = info.Family == BrandFamily.Onvif ? BrandFamily.Onvif : info.Family,
            Model = info.Model, SerialNumber = info.SerialNumber, Firmware = info.Firmware, DisplayName = info.DeviceName,
            CredentialId = SelectedCredential?.Credential?.Id,
        };
        await _repo.UpsertDevicesAsync(site.Id, [device]);
        if (SelectedTarget is { } t)
        {
            t.Model = info.Model;
            t.Brand = info.Manufacturer;
            t.Kind = info.Kind;
            t.Name = info.DeviceName;
            t.CredentialId = device.CredentialId ?? t.CredentialId;
            t.Refresh();
        }
    }

    // Not while busy: it would cut off a firmware upload or a setting half-way.
    private bool CanDisconnect() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    public async Task DisconnectAsync()
    {
        StopLive();
        _driver?.Dispose();
        _driver = null;
        Info = null;
        Channels.Clear();
        Disks.Clear();
        Streams.Clear();
        ResetFirmware();
        OnPropertyChanged(nameof(Protocol));
        OnPropertyChanged(nameof(Features));
        await Task.CompletedTask;
    }

    // ---- Overview ------------------------------------------------------------------------

    public ObservableCollection<VideoChannel> Channels { get; } = [];
    public ObservableCollection<StorageDisk> Disks { get; } = [];

    [ObservableProperty] private string? _overviewNotes;

    private async Task LoadOverviewAsync()
    {
        var notes = new List<string>();
        try
        {
            foreach (var c in await _driver!.GetChannelsAsync()) Channels.Add(c);
            LiveChannel = Channels.FirstOrDefault(c => c.Online != false) ?? Channels.FirstOrDefault();
            StreamChannel = LiveChannel;
        }
        catch (DeviceException ex) { notes.Add("Channels: " + ex.Message); }

        try
        {
            foreach (var d in await _driver!.GetStorageAsync()) Disks.Add(d);
        }
        catch (DeviceException ex) { notes.Add("Storage: " + ex.Message); }

        await LoadTimeAsync(notes);
        await LoadNetworkAsync(notes);
        OverviewNotes = notes.Count == 0 ? null : string.Join("\n", notes);
        OnPropertyChanged(nameof(OnlineSummary));
    }

    public string OnlineSummary => Channels.Count == 0
        ? "No channels"
        : $"{Channels.Count} channel(s) · {Channels.Count(c => c.Online == true)} online · {Channels.Count(c => c.Online == false)} offline";

    // ---- Live view -----------------------------------------------------------------------

    [ObservableProperty] private MediaPlayer? _player;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PlayCommand), nameof(SnapshotCommand))]
    private VideoChannel? _liveChannel;

    [ObservableProperty] private bool _useSubStream = true;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private string? _liveStatus;

    private bool CanPlay() => IsConnected && LiveChannel?.MainStream is not null;

    [RelayCommand(CanExecute = nameof(CanPlay))]
    private void Play()
    {
        var channel = LiveChannel!;
        var uri = UseSubStream ? channel.SubStream ?? channel.MainStream : channel.MainStream;
        if (uri is null) return;
        try
        {
            Player ??= CreatePlayer();
            using var media = _video.CreateRtspMedia(uri, _driver!.Endpoint.Username, _driver.Endpoint.Password);
            Player.Play(media);
            IsPlaying = true;
            LiveStatus = $"Connecting to {channel.Name} ({(UseSubStream ? "sub" : "main")} stream)…";
        }
        catch (Exception ex) when (ex is VLCException or DllNotFoundException or InvalidOperationException)
        {
            LiveStatus = "The video player couldn't start: " + ex.Message;
        }
    }

    private MediaPlayer CreatePlayer()
    {
        var player = _video.CreatePlayer();
        player.Playing += (_, _) => Application.Current.Dispatcher.BeginInvoke(() => LiveStatus = $"Live · {LiveChannel?.Name}");
        player.EncounteredError += (_, _) => Application.Current.Dispatcher.BeginInvoke(() =>
        {
            IsPlaying = false;
            LiveStatus = "No video. Check the channel is online and RTSP is on (port 554). Try the sub stream for slow links.";
        });
        player.EndReached += (_, _) => Application.Current.Dispatcher.BeginInvoke(() =>
        {
            IsPlaying = false;
            LiveStatus = "The stream ended.";
        });
        return player;
    }

    partial void OnLiveChannelChanged(VideoChannel? value)
    {
        if (IsPlaying) Play();
    }

    partial void OnUseSubStreamChanged(bool value)
    {
        if (IsPlaying) Play();
    }

    [RelayCommand]
    public void StopLive()
    {
        Player?.Stop();
        IsPlaying = false;
        LiveStatus = null;
    }

    [RelayCommand(CanExecute = nameof(CanPlay))]
    private async Task SnapshotAsync()
    {
        var channel = LiveChannel!;
        await RunAsync(async () =>
        {
            var jpg = await _driver!.GetSnapshotAsync(channel.Number);
            var dialog = new SaveFileDialog
            {
                Filter = "JPEG image|*.jpg",
                FileName = $"{Safe(Info?.Model ?? Host)}_ch{channel.Number}_{DateTime.Now:yyyyMMdd_HHmmss}.jpg",
            };
            if (dialog.ShowDialog() != true) return;
            await File.WriteAllBytesAsync(dialog.FileName, jpg);
            Show($"Snapshot saved ({jpg.Length / 1024} KB).", false);
        });
    }

    // ---- Shared --------------------------------------------------------------------------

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
        }
        catch (NotSupportedException ex)
        {
            Show(ex.Message, true);
        }
        catch (IOException ex)
        {
            Show("Couldn't save the file: " + ex.Message, true);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            Show("The saved password couldn't be decrypted.", true);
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

    internal static string Safe(string text) =>
        string.Concat(text.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == ' ' ? '_' : c));

    public void Dispose()
    {
        StopLive();
        Player?.Dispose();
        _driver?.Dispose();
    }
}
