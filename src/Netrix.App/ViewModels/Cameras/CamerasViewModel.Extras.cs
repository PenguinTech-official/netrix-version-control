using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Netrix.Devices.Cameras;

namespace Netrix.App.ViewModels.Cameras;

public sealed record UserLevelChoice(CameraUserLevel Level, string Label)
{
    public override string ToString() => Label;
}

/// <summary>PTZ, picture settings and the device's own user accounts.</summary>
public sealed partial class CamerasViewModel
{
    public bool HasPtz => Features.HasFlag(CameraFeatures.Ptz);
    public bool HasImage => Features.HasFlag(CameraFeatures.Image);
    public bool HasUsers => Features.HasFlag(CameraFeatures.Users);

    private void RefreshExtras()
    {
        OnPropertyChanged(nameof(HasPtz));
        OnPropertyChanged(nameof(HasImage));
        OnPropertyChanged(nameof(HasUsers));
        CameraUsers.Clear();
        ImageLoaded = false;
    }

    // ---- PTZ -----------------------------------------------------------------------------

    [ObservableProperty] private double _ptzSpeed = 0.5;
    [ObservableProperty] private int _presetNumber = 1;
    private bool _ptzMoving;

    /// <summary>Called while a PTZ button is held (directions -1..1, scaled by the speed slider).</summary>
    public async Task PtzStartAsync(double pan, double tilt, double zoom)
    {
        if (_driver is null || !HasPtz) return;
        try
        {
            _ptzMoving = true;
            await _driver.PtzMoveAsync(LiveChannel?.Number ?? 1, pan * PtzSpeed, tilt * PtzSpeed, zoom * PtzSpeed);
        }
        catch (Exception ex) when (ex is DeviceException or NotSupportedException)
        {
            _ptzMoving = false;
            Show("PTZ: " + ex.Message, true);
        }
    }

    public async Task PtzStopAsync()
    {
        if (_driver is null || !_ptzMoving) return;
        _ptzMoving = false;
        try
        {
            await _driver.PtzStopAsync(LiveChannel?.Number ?? 1);
        }
        catch (Exception ex) when (ex is DeviceException or NotSupportedException)
        {
            Show("PTZ stop: " + ex.Message, true);
        }
    }

    [RelayCommand]
    private Task GotoPresetAsync() => _driver is null ? Task.CompletedTask : RunAsync(async () =>
    {
        await _driver.PtzGotoPresetAsync(LiveChannel?.Number ?? 1, PresetNumber);
        Show($"Moving to preset {PresetNumber}.", false);
    });

    // ---- Picture -------------------------------------------------------------------------

    [ObservableProperty] private bool _imageLoaded;
    [ObservableProperty] private double _imgBrightness = 50;
    [ObservableProperty] private double _imgContrast = 50;
    [ObservableProperty] private double _imgSaturation = 50;
    [ObservableProperty] private double _imgSharpness = 50;
    [ObservableProperty] private bool _imgHasSharpness;

    [RelayCommand]
    private Task LoadImageAsync() => _driver is null || StreamChannel is null ? Task.CompletedTask : RunAsync(async () =>
    {
        var s = await _driver.GetImageAsync(StreamChannel.Number);
        ImgBrightness = s.Brightness ?? 50;
        ImgContrast = s.Contrast ?? 50;
        ImgSaturation = s.Saturation ?? 50;
        ImgSharpness = s.Sharpness ?? 50;
        ImgHasSharpness = s.Sharpness is not null;
        ImageLoaded = true;
    });

    [RelayCommand]
    private Task SaveImageAsync() => _driver is null || StreamChannel is null ? Task.CompletedTask : RunAsync(async () =>
    {
        await _driver.SetImageAsync(new ImageSettings(StreamChannel.Number, (int)ImgBrightness, (int)ImgContrast, (int)ImgSaturation,
            ImgHasSharpness ? (int)ImgSharpness : null));
        Show($"Picture settings saved for {StreamChannel.Name}.", false);
    });

    // ---- Device users --------------------------------------------------------------------

    public ObservableCollection<CameraUser> CameraUsers { get; } = [];

    public IReadOnlyList<UserLevelChoice> UserLevels { get; } =
    [
        new(CameraUserLevel.User, "User / viewer"), new(CameraUserLevel.Operator, "Operator"), new(CameraUserLevel.Administrator, "Administrator"),
    ];

    [ObservableProperty] private CameraUser? _selectedCameraUser;
    [ObservableProperty] private string _newUserName = "";
    [ObservableProperty] private UserLevelChoice? _newUserLevel;
    private string _newUserPassword = "";

    /// <summary>The page passes the new-user PasswordBox here.</summary>
    public void SetNewUserPassword(string password) => _newUserPassword = password;

    [RelayCommand]
    private Task LoadCameraUsersAsync() => _driver is null || !HasUsers ? Task.CompletedTask : RunAsync(async () =>
    {
        CameraUsers.Clear();
        foreach (var u in await _driver.GetUsersAsync()) CameraUsers.Add(u);
        NewUserLevel ??= UserLevels[0];
    });

    [RelayCommand]
    private Task AddCameraUserAsync()
    {
        if (_driver is null) return Task.CompletedTask;
        var name = NewUserName.Trim();
        if (CameraUserRules.Validate(name, _newUserPassword) is { } error)
        {
            Show(error, true);
            return Task.CompletedTask;
        }
        var level = NewUserLevel?.Level ?? CameraUserLevel.User;
        if (level == CameraUserLevel.Administrator &&
            MessageBox.Show($"Give {name} full administrator rights on {Info?.Model}?", "Netrix", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return Task.CompletedTask;
        return RunAsync(async () =>
        {
            await _driver.AddUserAsync(name, _newUserPassword, level);
            Show($"Added user {name}. Save the password in the vault if you'll need it again.", false);
            NewUserName = "";
            await LoadCameraUsersCore();
        });
    }

    [RelayCommand]
    private Task SetCameraUserPasswordAsync()
    {
        if (_driver is null || SelectedCameraUser is not { } user) return Task.CompletedTask;
        if (CameraUserRules.Validate(user.Name, _newUserPassword) is { } error)
        {
            Show(error, true);
            return Task.CompletedTask;
        }
        var self = string.Equals(user.Name, _driver.Endpoint.Username, StringComparison.Ordinal);
        if (MessageBox.Show($"Set a new password for {user.Name} on {Info?.Model}?" + (self ? "\n\nThis is the account Netrix is logged in with: you'll need the new password to connect again." : ""),
                "Netrix", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return Task.CompletedTask;
        return RunAsync(async () =>
        {
            await _driver.SetUserPasswordAsync(user, _newUserPassword);
            Show($"Password changed for {user.Name}." + (self ? " Update the saved password in the vault, then connect again." : ""), false);
            if (self) await DisconnectAsync();
        });
    }

    [RelayCommand]
    private Task DeleteCameraUserAsync()
    {
        if (_driver is null || SelectedCameraUser is not { } user) return Task.CompletedTask;
        if (MessageBox.Show($"Delete user {user.Name} from {Info?.Model}? Anyone using that login (apps, NVR, VMS) will be locked out.",
                "Netrix", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return Task.CompletedTask;
        return RunAsync(async () =>
        {
            await _driver.DeleteUserAsync(user);
            Show($"Deleted user {user.Name}.", false);
            await LoadCameraUsersCore();
        });
    }

    private async Task LoadCameraUsersCore()
    {
        if (_driver is null) return;
        CameraUsers.Clear();
        foreach (var u in await _driver.GetUsersAsync()) CameraUsers.Add(u);
    }
}
