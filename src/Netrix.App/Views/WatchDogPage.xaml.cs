using System.Windows.Controls;
using System.Windows.Media;

namespace Netrix.App.Views;

public partial class WatchDogPage : UserControl
{
    private ViewModels.WatchDogViewModel? _hooked;

    public WatchDogPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (DataContext is not ViewModels.WatchDogViewModel vm) return;
            vm.MarkSeen();
            Update(vm);
            if (_hooked == vm) return;
            _hooked = vm;
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(vm.IsRunning)) Update(vm);
                if (e.PropertyName == nameof(vm.Unseen) && IsLoaded && vm.Unseen > 0) vm.MarkSeen();
            };
        };
    }

    /// <summary>Start / Stop button and the status dot.</summary>
    private void Update(ViewModels.WatchDogViewModel vm)
    {
        Label.Text = vm.IsRunning ? "Stop" : "Start";
        Glyph.Data = (Geometry)FindResource(vm.IsRunning ? "I.Stop" : "I.Play");
        Dot.Fill = (Brush)FindResource(vm.IsRunning ? "SuccessBrush" : "TextMutedBrush");
    }
}
