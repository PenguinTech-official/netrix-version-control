using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Netrix.App.Services;
using Netrix.Discovery.Adapters;
using Netrix.Discovery.Tools;

namespace Netrix.App.ViewModels;

/// <summary>This laptop's own network: internet check, quick fixes, Wi-Fi around you, saved Wi-Fi, routes and VLAN.</summary>
public sealed partial class NetworkViewModel : ObservableObject
{
    public NetworkViewModel() => RefreshAdapters();

    // ---- Adapter -----------------------------------------------------------------------------

    public ObservableCollection<NetworkAdapterInfo> Adapters { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(RenewCommand), nameof(RestartAdapterCommand), nameof(ApplyVlanCommand))]
    private NetworkAdapterInfo? _selectedAdapter;

    partial void OnSelectedAdapterChanged(NetworkAdapterInfo? value) => _ = LoadVlanAsync();

    [RelayCommand]
    private void RefreshAdapters()
    {
        var keep = SelectedAdapter?.Id;
        Adapters.Clear();
        foreach (var a in NetworkAdapters.List()) Adapters.Add(a);
        SelectedAdapter = Adapters.FirstOrDefault(a => a.Id == keep) ?? Adapters.FirstOrDefault();
    }

    private bool HasAdapter() => SelectedAdapter is not null && !IsBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(RenewCommand), nameof(RestartAdapterCommand), nameof(FlushDnsCommand), nameof(ResetStackCommand), nameof(ApplyVlanCommand))]
    private bool _isBusy;

    [ObservableProperty] private string? _message;

    // ---- Internet check ----------------------------------------------------------------------

    public ObservableCollection<CheckStep> Steps { get; } = [];

    [ObservableProperty] private bool _isChecking;

    [RelayCommand(CanExecute = nameof(HasAdapter))]
    private async Task CheckAsync()
    {
        RefreshAdapters();
        if (SelectedAdapter is null) return;
        Steps.Clear();
        IsChecking = true;
        try
        {
            await foreach (var step in PcNetwork.CheckAsync(SelectedAdapter)) Steps.Add(step);
        }
        finally
        {
            IsChecking = false;
        }
    }

    // ---- Quick fixes -------------------------------------------------------------------------

    private async Task FixAsync(string doing, Func<Task> action, string done)
    {
        IsBusy = true;
        Message = doing;
        try
        {
            await action();
            Message = done;
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            Message = ex.Message;
        }
        finally
        {
            IsBusy = false;
            RefreshAdapters();
        }
    }

    private bool NotBusy() => !IsBusy;

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private Task FlushDnsAsync() => FixAsync("Clearing the DNS cache…", () => PcNetwork.FlushDnsAsync(), "DNS cache cleared.");

    [RelayCommand(CanExecute = nameof(HasAdapter))]
    private Task RenewAsync() => FixAsync($"Asking DHCP for a new address on {SelectedAdapter!.Name}…", () => PcNetwork.RenewAsync(SelectedAdapter!.Name), $"Renewed. {SelectedAdapter!.Name} now has the address shown above.");

    [RelayCommand(CanExecute = nameof(HasAdapter))]
    private Task RestartAdapterAsync() => FixAsync($"Restarting {SelectedAdapter!.Name}…", () => PcNetwork.RestartAdapterAsync(SelectedAdapter!.Name), $"{SelectedAdapter!.Name} restarted.");

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task ResetStackAsync()
    {
        if (!Views.Dialog.Confirm("Reset the network stack?",
                "This resets Winsock and TCP/IP settings to Windows defaults. Static IPs on every adapter are cleared, and Windows needs a restart afterwards.",
                "Reset", Views.DialogKind.Danger)) return;
        await FixAsync("Resetting…", () => PcNetwork.ResetStackAsync(), "Reset done. Restart Windows to finish.");
    }

    [RelayCommand]
    private static void EditHosts() => Shell.Run("notepad.exe", $"\"{PcNetwork.HostsFilePath}\"");

    // ---- VLAN --------------------------------------------------------------------------------

    private string? _vlanKeyword;

    [ObservableProperty] private string _vlanId = "";
    [ObservableProperty] private string? _vlanNote;

    private async Task LoadVlanAsync()
    {
        _vlanKeyword = null;
        VlanId = "";
        VlanNote = null;
        var name = SelectedAdapter?.Name;
        if (name is null) return;
        try
        {
            var v = await PcNetwork.VlanAsync(name);
            if (SelectedAdapter?.Name != name) return;
            if (v is null) { VlanNote = "This adapter's driver has no VLAN setting. Use a USB/PCIe NIC whose driver supports tagging."; return; }
            _vlanKeyword = v.Value.Keyword;
            VlanId = v.Value.Value;
            VlanNote = "0 means untagged.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException) { VlanNote = ex.Message; }
        ApplyVlanCommand.NotifyCanExecuteChanged();
    }

    private bool CanApplyVlan() => HasAdapter() && _vlanKeyword is not null;

    [RelayCommand(CanExecute = nameof(CanApplyVlan))]
    private async Task ApplyVlanAsync()
    {
        if (!int.TryParse(VlanId.Trim(), out var id) || id is < 0 or > 4094) { Message = "Enter a VLAN ID from 0 (untagged) to 4094."; return; }
        var name = SelectedAdapter!.Name;
        await FixAsync($"Setting VLAN {id} on {name} (the adapter restarts)…", () => PcNetwork.SetVlanAsync(name, _vlanKeyword!, id),
            id == 0 ? $"{name} is untagged." : $"{name} now tags traffic with VLAN {id}.");
    }

    // ---- Lists -------------------------------------------------------------------------------

    /// <summary>"wifi", "saved" or "routes".</summary>
    [ObservableProperty] private string _list = "wifi";

    public ObservableCollection<WifiNetwork> Wifi { get; } = [];
    public ObservableCollection<SavedWifi> Saved { get; } = [];
    public ObservableCollection<RouteEntry> Routes { get; } = [];

    [ObservableProperty] private bool _isLoadingList;
    [ObservableProperty] private string? _listNote;

    partial void OnListChanged(string value) => _ = LoadListAsync();

    [RelayCommand]
    private void ShowList(string which) => List = which;

    [RelayCommand]
    private async Task LoadListAsync()
    {
        IsLoadingList = true;
        ListNote = null;
        try
        {
            switch (List)
            {
                case "wifi":
                    var nets = await PcNetwork.WifiNetworksAsync();
                    Wifi.Clear();
                    foreach (var n in nets) Wifi.Add(n);
                    ListNote = nets.Count == 0 ? "No Wi-Fi networks heard (Wi-Fi off, or no Wi-Fi adapter)." : ChannelAdvice(nets);
                    break;
                case "saved":
                    var saved = await PcNetwork.SavedWifiAsync();
                    Saved.Clear();
                    foreach (var s in saved) Saved.Add(s);
                    ListNote = saved.Count == 0 ? "No saved Wi-Fi networks." : null;
                    break;
                case "routes":
                    var routes = await PcNetwork.RoutesAsync();
                    Routes.Clear();
                    foreach (var r in routes) Routes.Add(r);
                    break;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.Text.Json.JsonException)
        {
            ListNote = ex.Message;
        }
        finally
        {
            IsLoadingList = false;
        }
    }

    /// <summary>Which 2.4 GHz channel (1, 6 or 11) is least crowded, for setting up a new access point.</summary>
    internal static string? ChannelAdvice(IReadOnlyList<WifiNetwork> nets)
    {
        var two = nets.Where(n => n.Channel is >= 1 and <= 14).ToList();
        if (two.Count == 0) return null;
        double Load(int ch) => two.Where(n => Math.Abs(n.Channel!.Value - ch) < 5).Sum(n => n.Signal / 100.0);
        var best = new[] { 1, 6, 11 }.OrderBy(Load).First();
        return $"Least crowded 2.4 GHz channel here: {best}.";
    }

    [RelayCommand]
    private static void Copy(string? text)
    {
        if (!string.IsNullOrEmpty(text)) Shell.CopySecret(text, TimeSpan.FromSeconds(30));
    }
}
