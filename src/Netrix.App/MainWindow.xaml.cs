using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using Netrix.App.ViewModels;

namespace Netrix.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
        Loaded += async (_, _) => await _viewModel.LoadAsync();
        StateChanged += (_, _) => FitToScreen();
        SourceInitialized += (_, _) => FitToScreen();
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.CurrentPage)) Views.Ui.PlayEnter(PageHost);
        };
    }

    /// <summary>
    /// With a custom title bar Windows draws a maximized window a frame-width past every screen edge;
    /// pad the content by that much so nothing is cut off.
    /// </summary>
    private void FitToScreen()
    {
        var maximized = WindowState == WindowState.Maximized;
        if (maximized)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var x = (GetSystemMetrics(SmCxFrame) + GetSystemMetrics(SmCxPaddedBorder)) / dpi.DpiScaleX;
            var y = (GetSystemMetrics(SmCyFrame) + GetSystemMetrics(SmCxPaddedBorder)) / dpi.DpiScaleY;
            Frame.Margin = new Thickness(x, y, x, y);
        }
        else Frame.Margin = new Thickness(0);
        MaxButton.Content = maximized ? "M2,0 H10 V8 M0,2 H8 V10 H0 Z" : "M0,0 H10 V10 H0 Z";
        MaxButton.ToolTip = maximized ? "Restore down" : "Maximize";
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void OnMaximize(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void OnClose(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private const int SmCxFrame = 32, SmCyFrame = 33, SmCxPaddedBorder = 92;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
