using System.Windows;
using Netrix.App.Services;
using Netrix.App.ViewModels;

namespace Netrix.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        Loaded += async (_, _) => await _viewModel.LoadAsync();
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.CurrentPage)) Views.Ui.PlayEnter(PageHost);
        };
    }
}
