using System.Windows;
using System.Windows.Controls;
using Netrix.App.ViewModels.Alarm;

namespace Netrix.App.Views;

public partial class AlarmPage : UserControl
{
    public AlarmPage()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            if (DataContext is not AlarmViewModel vm) return;
            await vm.RefreshTargetsAsync();
            if (vm.Mode == AlarmMode.SmartDevices) await vm.LoadTuyaAsync();
        };
    }

    private AlarmViewModel? Vm => DataContext as AlarmViewModel;

    private void UdlBox_PasswordChanged(object sender, RoutedEventArgs e) => Vm?.SetTypedUdl(UdlBox.Password);

    private void SecretBox_PasswordChanged(object sender, RoutedEventArgs e) => Vm?.SetAccessSecret(SecretBox.Password);

    private void VersionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count == 1 && e.AddedItems[0] is string version && Vm?.SelectedTuya is { } row && row.Version != version)
            Vm.ChangeVersionCommand.Execute(version);
    }
}
