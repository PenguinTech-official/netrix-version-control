using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace Netrix.App.Views;

public partial class ScannerPage : UserControl
{
    public ScannerPage()
    {
        InitializeComponent();
        // Leaving the page (side menu, dashboard link…) closes the drawer, so it's shut when you come back.
        Unloaded += (_, _) => (DataContext as ViewModels.ScannerViewModel)?.CloseDrawerCommand.Execute(null);
    }

    /// <summary>
    /// A click anywhere outside the open drawer only closes it: the click isn't passed on, so it doesn't
    /// also open another device or press a button. The Subnets / Conflicts tiles toggle it themselves.
    /// </summary>
    private void OnPagePreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (DataContext is not ViewModels.ScannerViewModel { IsDrawerOpen: true } vm) return;
        for (var d = e.OriginalSource as DependencyObject; d is not null; d = Parent(d))
        {
            if (d == Drawer || d == SeriesTile || d == ConflictsTile) return;
        }
        vm.CloseDrawerCommand.Execute(null);
        e.Handled = true;
    }

    private static DependencyObject? Parent(DependencyObject d) =>
        d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
            ? System.Windows.Media.VisualTreeHelper.GetParent(d)
            : LogicalTreeHelper.GetParent(d);

    /// <summary>Slides the drawer in from the right edge when it opens.</summary>
    private void OnDrawerVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true || !SystemParameters.ClientAreaAnimation) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        DrawerShift.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, new DoubleAnimation(60, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        Drawer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
    }
}
