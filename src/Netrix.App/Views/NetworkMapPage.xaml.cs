using System.Windows.Controls;
using Netrix.App.ViewModels;

namespace Netrix.App.Views;

public partial class NetworkMapPage : UserControl
{
    public NetworkMapPage()
    {
        InitializeComponent();
        Loaded += (_, _) => (DataContext as NetworkMapViewModel)?.OnOpened();
    }
}
