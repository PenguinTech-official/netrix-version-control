using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Netrix.App.Services;
using Netrix.App.ViewModels;
using Netrix.Core;
using Netrix.Data;

namespace Netrix.App;

public partial class App : Application
{
    private IHost? _host;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;

        if (!Elevation.IsAdministrator())
        {
            MessageBox.Show(
                "Netrix needs Administrator rights to scan networks and change adapter IPs.\n\n" +
                "Right-click Netrix and choose \"Run as administrator\".",
                "Netrix", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }

        AppPaths.EnsureCreated();

        _host = Host.CreateDefaultBuilder(e.Args)
            .ConfigureServices(services =>
            {
                services.AddNetrixData(AppPaths.DatabasePath);
                services.AddSingleton<MainViewModel>();
                services.AddSingleton<MainWindow>();
            })
            .Build();

        await _host.StartAsync();
        await _host.Services.InitializeNetrixDataAsync();

        MainWindow = _host.Services.GetRequiredService<MainWindow>();
        MainWindow.Show();
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            await _host.StopAsync(TimeSpan.FromSeconds(3));
            _host.Dispose();
        }
        base.OnExit(e);
    }

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show($"Unexpected error:\n\n{e.Exception.Message}", "Netrix",
            MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
