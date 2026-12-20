using System.Collections.ObjectModel;
using System.Net.NetworkInformation;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Netrix.App.Services;
using Netrix.Discovery.Adapters;
using Netrix.Discovery.Tools;

namespace Netrix.App.ViewModels.Tools;

public partial class ToolsViewModel : ObservableObject
{
    private readonly SettingsStore _settings;

    public ToolsViewModel(SettingsStore settings, VideoService video)
    {
        _settings = settings;
        foreach (var p in settings.Current.IpProfiles ?? [.. IpProfile.Defaults()]) Profiles.Add(p);

        Panels =
        [
            new PingPanel(), new PortPanel(), new StreamPanel(video), new TracePanel(), new DnsPanel(), new SnmpPanel(),
            new PacketPanel(), new WolPanel(() => SelectedAdapter), new TrafficPanel(() => SelectedAdapter),
            new TimePanel(), new WhoisPanel(), new SubnetPanel(),
        ];
        _selectedPanel = Panels[0];
        RefreshAdapters();
    }

    // ---- Adapter -------------------------------------------------------------------------

    public ObservableCollection<NetworkAdapterInfo> Adapters { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentConfig))]
    [NotifyCanExecuteChangedFor(nameof(ApplyProfileCommand), nameof(SaveCurrentAsProfileCommand))]
    private NetworkAdapterInfo? _selectedAdapter;

    partial void OnSelectedAdapterChanged(NetworkAdapterInfo? value)
    {
        if (value is null) return;
        _settings.Current.ToolsAdapterId = value.Id;
        _settings.Save();
    }

    public string CurrentConfig
    {
        get
        {
            var a = SelectedAdapter;
            if (a is null) return "No adapter selected.";
            var parts = new List<string>
            {
                a.IsUp ? "Connected" : "Disconnected",
                a.DhcpEnabled ? "DHCP" : "Static",
                a.Addresses.Count == 0 ? "no IPv4" : string.Join(", ", a.Addresses.Select(x => $"{x.Address}/{x.Subnet.PrefixLength}")),
            };
            if (a.Gateways.Count > 0) parts.Add($"gw {string.Join(", ", a.Gateways)}");
            if (a.DnsServers.Count > 0) parts.Add($"DNS {string.Join(", ", a.DnsServers)}");
            if (a.Mac is not null) parts.Add(a.Mac);
            return string.Join(" · ", parts);
        }
    }

    [RelayCommand]
    private void RefreshAdapters()
    {
        var keepId = SelectedAdapter?.Id ?? _settings.Current.ToolsAdapterId;
        Adapters.Clear();
        foreach (var a in NetworkAdapters.List().Where(a => a.Type != NetworkInterfaceType.Ppp)) Adapters.Add(a);
        SelectedAdapter = Adapters.FirstOrDefault(a => a.Id == keepId) ?? Adapters.FirstOrDefault();
    }

    // ---- IP profiles ---------------------------------------------------------------------

    public ObservableCollection<IpProfile> Profiles { get; } = [];

    [ObservableProperty] private string? _message;
    [ObservableProperty] private bool _messageIsError;
    [ObservableProperty] private bool _isApplying;

    private bool HasAdapter() => SelectedAdapter is not null && !IsApplying;

    [RelayCommand(CanExecute = nameof(HasAdapter))]
    private async Task ApplyProfileAsync(IpProfile profile)
    {
        var adapter = SelectedAdapter!;
        var error = profile.Validate();
        if (error is not null) { Show(error, true); return; }

        if (!Views.Dialog.Confirm($"Change \"{adapter.Name}\"?",
                $"{profile.Summary}\n\nThe connection on this adapter will drop for a moment.", "Apply", Views.DialogKind.Question)) return;

        IsApplying = true;
        ApplyProfileCommand.NotifyCanExecuteChanged();
        try
        {
            var result = await NicConfigurator.ApplyAsync(adapter.InterfaceIndex, profile);
            Show(result.Connected || profile.UseDhcp
                ? $"{adapter.Name} is now set to {profile.Summary}."
                : $"{adapter.Name} is set to {profile.Summary}. It isn't connected, so the address goes live when you plug in the cable.", false);
            await Task.Delay(profile.UseDhcp ? 3000 : 1000); // let Windows settle before re-reading
        }
        catch (InvalidOperationException ex)
        {
            Show($"Windows refused the change: {ex.Message}", true);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Show($"Couldn't run PowerShell: {ex.Message}", true);
        }
        finally
        {
            IsApplying = false;
            ApplyProfileCommand.NotifyCanExecuteChanged();
            RefreshAdapters();
        }
    }

    // Editor
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private string _editName = "";
    [ObservableProperty] private bool _editUseDhcp;
    [ObservableProperty] private string? _editAddress;
    [ObservableProperty] private string? _editGateway;
    [ObservableProperty] private string? _editDns1;
    [ObservableProperty] private string? _editDns2;
    private IpProfile? _editing;

    [RelayCommand]
    private void NewProfile() => BeginEdit(null, new IpProfile { Name = "", Address = "192.168.1.250/24" });

    [RelayCommand]
    private void EditProfile(IpProfile profile) => BeginEdit(profile, profile);

    [RelayCommand(CanExecute = nameof(HasAdapter))]
    private void SaveCurrentAsProfile()
    {
        var a = SelectedAdapter!;
        var first = a.Addresses.FirstOrDefault();
        BeginEdit(null, new IpProfile
        {
            Name = $"{a.Name} (saved {DateTime.Now:d MMM})",
            UseDhcp = a.DhcpEnabled,
            Address = first is null ? null : $"{first.Address}/{first.Subnet.PrefixLength}",
            Gateway = a.Gateways.FirstOrDefault()?.ToString(),
            Dns1 = a.DnsServers.ElementAtOrDefault(0)?.ToString(),
            Dns2 = a.DnsServers.ElementAtOrDefault(1)?.ToString(),
        });
    }

    private void BeginEdit(IpProfile? original, IpProfile values)
    {
        _editing = original;
        EditName = values.Name;
        EditUseDhcp = values.UseDhcp;
        EditAddress = values.Address;
        EditGateway = values.Gateway;
        EditDns1 = values.Dns1;
        EditDns2 = values.Dns2;
        Message = null;
        IsEditing = true;
    }

    [RelayCommand]
    private void CancelEdit() => IsEditing = false;

    [RelayCommand]
    private void SaveProfile()
    {
        var p = new IpProfile
        {
            Name = EditName.Trim(), UseDhcp = EditUseDhcp,
            Address = EditUseDhcp ? null : EditAddress?.Trim(),
            Gateway = EditUseDhcp ? null : EditGateway?.Trim(),
            Dns1 = EditUseDhcp ? null : EditDns1?.Trim(),
            Dns2 = EditUseDhcp ? null : EditDns2?.Trim(),
        };
        var error = p.Validate();
        if (error is not null) { Show(error, true); return; }

        var index = _editing is null ? -1 : Profiles.IndexOf(_editing);
        if (index >= 0) Profiles[index] = p; else Profiles.Add(p);
        Persist();
        IsEditing = false;
        Show($"Saved \"{p.Name}\".", false);
    }

    [RelayCommand]
    private void DeleteProfile(IpProfile profile)
    {
        if (!Views.Dialog.Confirm($"Delete the profile \"{profile.Name}\"?", "The saved IP settings are removed from the list.", "Delete", Views.DialogKind.Danger)) return;
        Profiles.Remove(profile);
        Persist();
    }

    private void Persist()
    {
        _settings.Current.IpProfiles = [.. Profiles];
        _settings.Save();
    }

    private void Show(string text, bool isError)
    {
        Message = text;
        MessageIsError = isError;
    }

    // ---- Small tools ---------------------------------------------------------------------

    public IReadOnlyList<ToolPanel> Panels { get; }

    [ObservableProperty] private ToolPanel _selectedPanel;

    /// <summary>Stops any video when you leave the stream tool.</summary>
    partial void OnSelectedPanelChanged(ToolPanel? oldValue, ToolPanel newValue)
    {
        if (oldValue is StreamPanel s && newValue != s) s.StopVideoCommand.Execute(null);
    }

    /// <summary>Opens a tool with a host already filled in (used from the scanner later).</summary>
    public void UseHost(string host)
    {
        foreach (var p in Panels)
        {
            switch (p)
            {
                case PingPanel ping: ping.Host = host; break;
                case TracePanel trace: trace.Host = host; break;
                case PortPanel port: port.Host = host; break;
                case StreamPanel stream: stream.Host = host; break;
                case SnmpPanel snmp: snmp.Host = host; break;
                case PacketPanel packet: packet.Host = host; break;
            }
        }
    }
}
