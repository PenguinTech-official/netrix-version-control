using System.Windows;
using System.Windows.Controls;
using Netrix.App.ViewModels;

namespace Netrix.App.Views;

/// <summary>
/// PasswordBox values can't be data-bound (by design, so they don't linger in bindings),
/// so the page hands them to the view model directly and clears the boxes straight after.
/// </summary>
public partial class SitesPage : UserControl
{
    public SitesPage() => InitializeComponent();

    private SitesViewModel Vm => (SitesViewModel)DataContext;

    private async void CreateVault_Click(object sender, RoutedEventArgs e)
    {
        var password = NewMaster.Password;
        var confirm = NewMasterConfirm.Password;
        NewMaster.Clear();
        NewMasterConfirm.Clear();
        await Vm.SetUpVaultAsync(password, confirm);
    }

    private async void Unlock_Click(object sender, RoutedEventArgs e)
    {
        var password = UnlockBox.Password;
        UnlockBox.Clear();
        await Vm.UnlockVaultAsync(password);
    }

    private async void SaveCredential_Click(object sender, RoutedEventArgs e)
    {
        var password = CredPassword.Password;
        CredPassword.Clear();
        await Vm.SaveCredentialAsync(password);
    }

    private void CancelCredential_Click(object sender, RoutedEventArgs e) => CredPassword.Clear();
}
