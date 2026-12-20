using System.Windows;
using System.Windows.Controls;
using Netrix.App.ViewModels.Biometrics;

namespace Netrix.App.Views;

public partial class BiometricsPage : UserControl
{
    public BiometricsPage()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            if (DataContext is BiometricsViewModel vm) await vm.RefreshTargetsAsync();
        };
    }

    private void CommKeyBox_PasswordChanged(object sender, RoutedEventArgs e) =>
        (DataContext as BiometricsViewModel)?.SetTypedCommKey(CommKeyBox.Password);

    private void BackupPasswordBox_PasswordChanged(object sender, RoutedEventArgs e) =>
        (DataContext as BiometricsViewModel)?.SetBackupPassword(BackupPasswordBox.Password);
}
