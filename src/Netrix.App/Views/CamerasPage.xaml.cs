using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Netrix.App.ViewModels.Cameras;

namespace Netrix.App.Views;

public partial class CamerasPage : UserControl
{
    public CamerasPage()
    {
        InitializeComponent();
        CamerasViewModel? current = null;
        void ClearNvrPassword() => NvrCamPasswordBox.Clear();
        Loaded += (_, _) =>
        {
            if (current is not null || DataContext is not CamerasViewModel vm) return;
            current = vm;
            vm.NvrCamAdded += ClearNvrPassword;
        };
        Unloaded += (_, _) =>
        {
            if (current is not null) current.NvrCamAdded -= ClearNvrPassword;
            current = null;
        };
        Loaded += async (_, _) =>
        {
            if (DataContext is CamerasViewModel vm) await vm.RefreshTargetsAsync();
        };
        // Leaving the page stops video so it doesn't keep streaming in the background.
        Unloaded += (_, _) => (DataContext as CamerasViewModel)?.StopLive();
    }

    private void NewUserPasswordBox_PasswordChanged(object sender, RoutedEventArgs e) =>
        (DataContext as CamerasViewModel)?.SetNewUserPassword(NewUserPasswordBox.Password);

    private void NvrCamPasswordBox_PasswordChanged(object sender, RoutedEventArgs e) =>
        (DataContext as CamerasViewModel)?.SetNvrCamPassword(NvrCamPasswordBox.Password);

    private void NvrCandidatePicker_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (DataContext is CamerasViewModel vm && NvrCandidatePicker.SelectedItem is CameraTarget t) vm.UseTargetForNvrCommand.Execute(t);
    }

    private async void Ptz_Down(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (DataContext is not CamerasViewModel vm || sender is not FrameworkElement { Tag: string tag }) return;
        if (tag == "stop")
        {
            await vm.PtzStopAsync();
            return;
        }
        var v = tag.Split(',').Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray();
        await vm.PtzStartAsync(v[0], v[1], v[2]);
    }

    private async void Ptz_Up(object sender, RoutedEventArgs e)
    {
        if (DataContext is CamerasViewModel vm) await vm.PtzStopAsync();
    }

    private void PasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is CamerasViewModel vm) vm.SetTypedPassword(PasswordBox.Password);
    }
}

/// <summary>Shows the "not connected" hint on device tabs, but not on Batch (which logs in per device).</summary>
public sealed class NotConnectedHint : IMultiValueConverter
{
    public static NotConnectedHint Instance { get; } = new();

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [bool connected, CameraSection section] && !connected && section is not (CameraSection.Batch or CameraSection.Setup or CameraSection.Calculators)
            ? Visibility.Visible
            : Visibility.Collapsed;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
