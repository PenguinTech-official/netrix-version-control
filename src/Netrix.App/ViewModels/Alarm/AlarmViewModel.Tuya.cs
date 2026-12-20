using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Netrix.Core.Models;
using Netrix.Devices.Tuya;

namespace Netrix.App.ViewModels.Alarm;

public sealed partial class TuyaRow : ObservableObject
{
    public required string Id { get; init; }
    public Credential? Credential { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    private string? _name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Subtitle))]
    private string? _ip;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Subtitle))]
    private string _version = "3.3";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Subtitle))]
    private bool _seenOnLan;

    public string? Product { get; set; }
    public string? Cid { get; set; }
    public string? GatewayId { get; set; }
    public string? GatewayName { get; set; }
    public bool HasKey => Credential?.EncryptedSecret is { Length: > 0 };
    public bool IsChild => GatewayId is not null && Cid is not null;

    [ObservableProperty] private string? _status;
    [ObservableProperty] private bool? _statusOk;

    public string Title => (IsChild ? "↳ " : "") + (Name ?? Id);

    public string Subtitle => IsChild
        ? $"Zigbee via {GatewayName ?? GatewayId}" + (Product is null ? "" : " · " + Product)
        : string.Join(" · ", new[] { Ip ?? "IP not seen yet", "v" + Version, Product, SeenOnLan ? null : "not found on LAN", HasKey ? null : "no key" }
            .Where(s => s is not null));

    public void Refresh()
    {
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(Title));
    }
}

public sealed partial class DpRow(string id, JsonNode? value) : ObservableObject
{
    public string Id { get; } = id;
    public int Number => int.TryParse(Id, out var n) ? n : 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ValueText), nameof(IsBool), nameof(IsOn), nameof(Label))]
    private JsonNode? _value = value;

    public bool IsBool => Value?.GetValueKind() is JsonValueKind.True or JsonValueKind.False;
    public bool IsOn => Value?.GetValueKind() == JsonValueKind.True;
    public string ValueText => IsBool ? (IsOn ? "ON" : "OFF") : Value?.ToJsonString() ?? "null";

    /// <summary>Common names on Tuya in-wall switch modules (Ravoz included); anything else shows its DP number.</summary>
    public string Label => Number switch
    {
        >= 1 and <= 8 when IsBool => $"Switch {Number}",
        >= 7 and <= 14 when !IsBool => $"Countdown {Number - 6} (s)",
        38 => "Power-on state",
        40 or 15 => "Indicator light",
        101 when IsBool => "Child lock",
        _ => $"DP {Id}",
    };
}

public sealed partial class AlarmViewModel
{
    public ObservableCollection<TuyaRow> TuyaDevices { get; } = [];
    public ObservableCollection<DpRow> Dps { get; } = [];
    public IReadOnlyList<string> Versions { get; } = ["3.1", "3.3", "3.4", "3.5"];
    public IReadOnlyList<(string Code, string Name, string Host)> Regions => TuyaCloud.Regions;
    public IReadOnlyList<string> RegionNames { get; } = TuyaCloud.Regions.Select(r => $"{r.Name} ({r.Host})").ToList();

    public bool HasTuyaDevices => TuyaDevices.Count > 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshTuyaCommand), nameof(SetDpCommand))]
    private TuyaRow? _selectedTuya;

    [ObservableProperty] private bool _showCloud;
    [ObservableProperty] private int _regionIndex;
    [ObservableProperty] private string _accessId = "";
    [ObservableProperty] private string? _tuyaProgress;
    [ObservableProperty] private string _dpId = "1";
    [ObservableProperty] private string _dpValue = "true";
    private string _accessSecret = "";

    public void SetAccessSecret(string secret) => _accessSecret = secret;

    [RelayCommand]
    private void ToggleCloud() => ShowCloud = !ShowCloud;

    partial void OnSelectedTuyaChanged(TuyaRow? value)
    {
        Dps.Clear();
        if (value is { HasKey: true } && (value.SeenOnLan || value.IsChild || value.Ip is not null) && !IsBusy) _ = RefreshTuyaAsync();
    }

    partial void OnModeChanged(AlarmMode value)
    {
        if (value == AlarmMode.SmartDevices && TuyaDevices.Count == 0) _ = LoadTuyaAsync();
    }

    /// <summary>Loads devices with keys saved for the active site.</summary>
    public async Task LoadTuyaAsync()
    {
        var seen = TuyaDevices.Where(t => t.SeenOnLan).ToDictionary(t => t.Id, t => t);
        var keep = SelectedTuya?.Id;
        TuyaDevices.Clear();
        if (_app.ActiveSite is { } summary && await _repo.GetSiteAsync(summary.Id) is { } site)
        {
            var cloud = site.Credentials.FirstOrDefault(c => c.Title == TuyaStore.CloudTitle);
            if (cloud is not null)
            {
                AccessId = cloud.Username ?? "";
                var host = cloud.Url;
                RegionIndex = Math.Max(0, TuyaCloud.Regions.ToList().FindIndex(r => r.Host == host));
            }
            var rows = site.Credentials.Select(c => (c, m: TuyaStore.Meta(c))).Where(x => x.m is not null).Select(x => new TuyaRow
            {
                Id = x.c.Username ?? "", Credential = x.c, Name = x.m!.Name, Ip = x.m.Ip, Version = x.m.Version ?? "3.3", Product = x.m.Product,
                Cid = x.m.Cid, GatewayId = x.m.Gateway,
            }).Where(r => r.Id.Length > 0).ToList();
            foreach (var r in rows)
            {
                if (r.GatewayId is not null) r.GatewayName = rows.FirstOrDefault(g => g.Id == r.GatewayId)?.Name;
                if (seen.TryGetValue(r.Id, out var s))
                {
                    r.Ip = s.Ip;
                    r.Version = s.Version;
                    r.SeenOnLan = true;
                    seen.Remove(r.Id);
                }
            }
            // Gateways first, each followed by its Zigbee children.
            foreach (var r in rows.Where(r => !r.IsChild).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
            {
                TuyaDevices.Add(r);
                foreach (var child in rows.Where(c => c.IsChild && c.GatewayId == r.Id).OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)) TuyaDevices.Add(child);
            }
            foreach (var orphan in rows.Where(r => r.IsChild && !TuyaDevices.Contains(r))) TuyaDevices.Add(orphan);
        }
        foreach (var s in seen.Values) TuyaDevices.Add(s); // found on the LAN, no key saved yet
        SelectedTuya = TuyaDevices.FirstOrDefault(t => t.Id == keep);
        OnPropertyChanged(nameof(HasTuyaDevices));
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private Task FindTuyaAsync() => RunAsync(async () =>
    {
        TuyaProgress = "Listening for Tuya devices for 15 seconds…";
        var found = 0;
        var beacons = await TuyaDiscovery.ListenAsync(TimeSpan.FromSeconds(15), b => OnUi(() =>
        {
            found++;
            TuyaProgress = $"Listening… {found} found";
            Merge(b);
        }));
        foreach (var b in beacons) Merge(b);
        TuyaProgress = null;
        var withoutKey = TuyaDevices.Count(t => t.SeenOnLan && !t.HasKey);
        Show(beacons.Count == 0
            ? "No Tuya devices answered. They must be on the same network and subnet as this PC (broadcasts don't cross routers or guest Wi-Fi)."
            : $"Found {beacons.Count} Tuya device(s) on the network." + (withoutKey > 0 ? $" {withoutKey} need a local key: use \"Get keys from Tuya cloud\"." : ""), beacons.Count == 0);
    });

    private void Merge(TuyaBeacon b)
    {
        var row = TuyaDevices.FirstOrDefault(t => t.Id == b.Id);
        if (row is null)
        {
            row = new TuyaRow { Id = b.Id, Name = null };
            TuyaDevices.Add(row);
            OnPropertyChanged(nameof(HasTuyaDevices));
        }
        row.Ip = b.Ip;
        row.Version = b.Version;
        row.SeenOnLan = true;
        row.Refresh();
        if (row.Credential is { } c && TuyaStore.Meta(c) is { } m && (m.Ip != b.Ip || m.Version != b.Version))
            _ = TuyaStore.UpdateMetaAsync(_repo, c, m with { Ip = b.Ip, Version = b.Version });
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task FetchCloudKeysAsync()
    {
        if (_app.ActiveSite is not { } site)
        {
            Show("Choose a site first; keys are saved to the site's vault.", true);
            return;
        }
        if (!_vault.IsUnlocked)
        {
            Show("Unlock the vault on the Sites & vault page first; local keys are stored encrypted in it.", true);
            return;
        }
        var region = TuyaCloud.Regions[Math.Clamp(RegionIndex, 0, TuyaCloud.Regions.Count - 1)];
        var cloudCred = (await _repo.GetSiteAsync(site.Id))?.Credentials.FirstOrDefault(c => c.Title == TuyaStore.CloudTitle);
        var secret = _accessSecret;
        if (secret.Length == 0 && cloudCred?.EncryptedSecret is { Length: > 0 } saved) secret = _vault.DecryptSecret(cloudCred.Id, saved);
        if (AccessId.Trim().Length == 0 || secret.Length == 0)
        {
            Show("Enter the cloud project's Access ID and Access Secret (iot.tuya.com → Cloud → your project → Overview).", true);
            return;
        }
        await RunAsync(async () =>
        {
            TuyaProgress = "Reading devices from the Tuya cloud…";
            try
            {
                var devices = await new TuyaCloud(region.Host, AccessId.Trim(), secret).GetDevicesAsync();
                var c = cloudCred ?? new Credential { SiteId = site.Id, Title = TuyaStore.CloudTitle, Kind = CredentialKind.App };
                c.Username = AccessId.Trim();
                c.Url = region.Host;
                c.EncryptedSecret = _vault.EncryptSecret(c.Id, secret);
                c.UpdatedAt = DateTimeOffset.UtcNow;
                await _repo.SaveCredentialAsync(c);
                var count = await TuyaStore.SaveCloudDevicesAsync(_repo, _vault, site.Id, devices);
                await LoadTuyaAsync();
                ShowCloud = false;
                Show($"Saved local keys for {count} device(s) ({devices.Count(d => d.IsSubDevice)} Zigbee) in this site's vault. " +
                     "Use \"Find on network\" to see which are reachable.", false);
            }
            finally
            {
                TuyaProgress = null;
            }
        });
    }

    private bool CanUseTuya() => !IsBusy && SelectedTuya is not null;

    private bool TryEndpoint(TuyaRow row, out TuyaEndpoint ep)
    {
        ep = null!;
        var host = row.IsChild ? TuyaDevices.FirstOrDefault(t => t.Id == row.GatewayId) : row;
        if (host is null) return Fail("This Zigbee device's gateway isn't in the list. Get keys from the cloud again.");
        if (host.Ip is null) return Fail($"{host.Name ?? host.Id} hasn't been seen on the network yet. Use \"Find on network\".");
        if (!host.HasKey) return Fail($"No local key for {host.Name ?? host.Id}. Use \"Get keys from Tuya cloud\".");
        if (!_vault.IsUnlocked) return Fail("Unlock the vault on the Sites & vault page to use saved local keys.");
        var key = _vault.DecryptSecret(host.Credential!.Id, host.Credential.EncryptedSecret!);
        ep = new TuyaEndpoint(host.Ip, host.Id, key, host.Version, row.IsChild ? row.Cid : null, row.IsChild ? row.Id : null);
        return true;

        bool Fail(string text)
        {
            Show(text, true);
            return false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseTuya))]
    private Task RefreshTuyaAsync()
    {
        if (SelectedTuya is not { } row || !TryEndpoint(row, out var ep)) return Task.CompletedTask;
        return RunAsync(async () =>
        {
            try
            {
                await using var d = await TuyaDevice.ConnectAsync(ep);
                ShowDps(await d.GetStatusAsync());
                row.Status = "Online";
                row.StatusOk = true;
                Show($"Read {Dps.Count} data points from {row.Name ?? row.Id}.", false);
            }
            catch (TuyaException)
            {
                row.Status = "Not answering";
                row.StatusOk = false;
                throw;
            }
        });
    }

    private void ShowDps(Dictionary<string, JsonNode?> dps)
    {
        Dps.Clear();
        foreach (var (k, v) in dps.OrderBy(p => int.TryParse(p.Key, out var n) ? n : int.MaxValue)) Dps.Add(new DpRow(k, v));
    }

    [RelayCommand]
    private Task ToggleDpAsync(DpRow? dp)
    {
        if (dp is not { IsBool: true } || SelectedTuya is not { } row || IsBusy || !TryEndpoint(row, out var ep)) return Task.CompletedTask;
        return SendDpAsync(ep, row, dp.Id, JsonValue.Create(!dp.IsOn));
    }

    [RelayCommand(CanExecute = nameof(CanUseTuya))]
    private Task SetDpAsync()
    {
        if (SelectedTuya is not { } row || !TryEndpoint(row, out var ep)) return Task.CompletedTask;
        JsonNode? value;
        try { value = JsonNode.Parse(DpValue.Trim()); }
        catch (JsonException) { value = JsonValue.Create(DpValue.Trim()); } // plain text, e.g. a mode name
        if (!int.TryParse(DpId.Trim(), out _))
        {
            Show("The DP id is a number, like 1.", true);
            return Task.CompletedTask;
        }
        return SendDpAsync(ep, row, DpId.Trim(), value);
    }

    private Task SendDpAsync(TuyaEndpoint ep, TuyaRow row, string id, JsonNode? value) => RunAsync(async () =>
    {
        await using var d = await TuyaDevice.ConnectAsync(ep);
        var after = await d.SetAsync(new Dictionary<string, JsonNode?> { [id] = value });
        if (after is not null)
        {
            foreach (var (k, v) in after)
            {
                if (Dps.FirstOrDefault(x => x.Id == k) is { } existing) existing.Value = v;
                else Dps.Add(new DpRow(k, v));
            }
        }
        else if (Dps.FirstOrDefault(x => x.Id == id) is { } local)
        {
            local.Value = value?.DeepClone();
        }
        row.Status = "Online";
        row.StatusOk = true;
        Show($"{row.Name ?? row.Id}: DP {id} set to {value?.ToJsonString() ?? "null"}.", false);
    });

    [RelayCommand]
    private void ChangeVersion(string? version)
    {
        if (SelectedTuya is not { } row || version is null) return;
        row.Version = version;
        if (row.Credential is { } c && TuyaStore.Meta(c) is { } m) _ = TuyaStore.UpdateMetaAsync(_repo, c, m with { Version = version });
    }
}
