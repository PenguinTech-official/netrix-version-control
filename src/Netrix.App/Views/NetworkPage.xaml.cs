using System.Windows.Controls;

namespace Netrix.App.Views;

public partial class NetworkPage : UserControl
{
    public NetworkPage()
    {
        InitializeComponent();
        // Fill the Wi-Fi list the first time the page is shown.
        Loaded += (_, _) =>
        {
            if (DataContext is ViewModels.NetworkViewModel { Wifi.Count: 0 } vm && !vm.IsLoadingList) vm.LoadListCommand.Execute(null);
        };
    }
}
