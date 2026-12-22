using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Netrix.Devices.Cameras;

namespace Netrix.App.ViewModels.Cameras;

public sealed record NvrProtocolChoice(NvrCameraProtocol Protocol, string Label)
{
    public override string ToString() => Label;
}

/// <summary>NVR / DVR: the IP cameras on its channels.</summary>
public sealed partial class CamerasViewModel
{
    public bool HasNvrCameras => Features.HasFlag(CameraFeatures.NvrCameras);

    public ObservableCollection<NvrCamera> NvrCameras { get; } = [];
    [ObservableProperty] private NvrCamera? _selectedNvrCamera;

    public IReadOnlyList<NvrProtocolChoice> NvrProtocols { get; } =
    [
        new(NvrCameraProtocol.Dahua, "CP Plus / Dahua (private)"),
        new(NvrCameraProtocol.Hikvision, "Hikvision / Prama (private)"),
        new(NvrCameraProtocol.Onvif, "ONVIF (any brand)"),
    ];

    [ObservableProperty] private string _nvrCamAddress = "";
    [ObservableProperty] private string _nvrCamPort = "";
    [ObservableProperty] private string _nvrCamUser = "admin";
    [ObservableProperty] private string _nvrCamName = "";
    [ObservableProperty] private NvrProtocolChoice? _nvrCamProtocol;
    private string _nvrCamPassword = "";

    /// <summary>A camera was added: the page empties its password box.</summary>
    public event Action? NvrCamAdded;

    /// <summary>The page passes the camera's PasswordBox here.</summary>
    public void SetNvrCamPassword(string password) => _nvrCamPassword = password;

    partial void OnNvrCamProtocolChanged(NvrProtocolChoice? value)
    {
        if (value is not null) NvrCamPort = NvrCameraSpec.DefaultPort(value.Protocol).ToString();
    }

    private void RefreshNvr()
    {
        OnPropertyChanged(nameof(HasNvrCameras));
        NvrCameras.Clear();
        NvrCamProtocol = _driver?.Family == Netrix.Core.Brands.BrandFamily.Hikvision ? NvrProtocols[1] : NvrProtocols[0];
    }

    /// <summary>Fills the add form from a camera picked in the scan list.</summary>
    [RelayCommand]
    private void UseTargetForNvr(CameraTarget? target)
    {
        if (target is null) return;
        NvrCamAddress = target.Host;
        NvrCamName = target.Model ?? "";
        NvrCamProtocol = target.Family switch
        {
            Netrix.Core.Brands.BrandFamily.Hikvision => NvrProtocols[1],
            Netrix.Core.Brands.BrandFamily.Dahua => NvrProtocols[0],
            _ => NvrProtocols[2],
        };
    }

    /// <summary>Cameras from the last scan that aren't on this NVR yet, for one-click filling of the form.</summary>
    public IEnumerable<CameraTarget> NvrCandidates =>
        Targets.Where(t => t.Host != _driver?.Endpoint.Host && t.Kind is not (Netrix.Core.Models.DeviceKind.Nvr or Netrix.Core.Models.DeviceKind.Dvr)
                           && NvrCameras.All(c => c.Address != t.Host));

    [RelayCommand]
    private Task LoadNvrCamerasAsync() => _driver is null || !HasNvrCameras ? Task.CompletedTask : RunAsync(LoadNvrCore);

    private async Task LoadNvrCore()
    {
        NvrCameras.Clear();
        foreach (var c in await _driver!.GetNvrCamerasAsync()) NvrCameras.Add(c);
        OnPropertyChanged(nameof(NvrCandidates));
    }

    [RelayCommand]
    private Task AddNvrCameraAsync()
    {
        if (_driver is null) return Task.CompletedTask;
        var address = NvrCamAddress.Trim();
        if (!IPAddress.TryParse(address, out _)) { Show("Type the camera's IP address.", true); return Task.CompletedTask; }
        var protocol = NvrCamProtocol?.Protocol ?? NvrCameraProtocol.Onvif;
        if (!int.TryParse(NvrCamPort.Trim(), out var port) || port is < 1 or > 65535) port = NvrCameraSpec.DefaultPort(protocol);
        if (string.IsNullOrWhiteSpace(NvrCamUser) || _nvrCamPassword.Length == 0) { Show("Type the camera's user name and password.", true); return Task.CompletedTask; }
        if (NvrCameras.Any(c => c.Address == address)) { Show($"{address} is already on channel {NvrCameras.First(c => c.Address == address).Channel}.", true); return Task.CompletedTask; }

        var spec = new NvrCameraSpec(address, port, NvrCamUser.Trim(), _nvrCamPassword, protocol, string.IsNullOrWhiteSpace(NvrCamName) ? null : NvrCamName.Trim());
        return RunAsync(async () =>
        {
            await _driver.AddNvrCameraAsync(spec);
            _nvrCamPassword = "";
            NvrCamAdded?.Invoke();
            await Task.Delay(1500);
            await LoadNvrCore();
            var added = NvrCameras.FirstOrDefault(c => c.Address == address);
            Show(added is null
                ? $"The NVR accepted {address} but doesn't list it yet. Reload in a few seconds."
                : $"Added {address} on channel {added.Channel}. It shows Online once the NVR logs in to it.", false);
            NvrCamAddress = "";
            NvrCamName = "";
        });
    }

    [RelayCommand]
    private Task RemoveNvrCameraAsync()
    {
        if (_driver is null || SelectedNvrCamera is not { } cam) return Task.CompletedTask;
        if (!Views.Dialog.Confirm($"Remove channel {cam.Channel}?", $"{cam.Name ?? cam.Address} is taken off {Info?.Model}. Its recordings stay on the disk until overwritten.", "Remove"))
            return Task.CompletedTask;
        return RunAsync(async () =>
        {
            await _driver.RemoveNvrCameraAsync(cam);
            await LoadNvrCore();
            Show($"Removed channel {cam.Channel}.", false);
        });
    }
}
