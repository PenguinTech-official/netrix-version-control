using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace Netrix.App.Views;

public partial class ScannerPage : UserControl
{
    public ScannerPage() => InitializeComponent();

    /// <summary>Slides the drawer in from the right edge when it opens.</summary>
    private void OnDrawerVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true || !SystemParameters.ClientAreaAnimation) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        DrawerShift.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, new DoubleAnimation(60, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        Drawer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
    }
}
