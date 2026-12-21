using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Netrix.App.Services;
using Netrix.App.ViewModels;
using Netrix.Core;
using Netrix.Data;
using Netrix.Data.Vault;
using Netrix.Discovery.Adapters;

namespace Netrix.App;

public partial class App : Application
{
    private IHost? _host;
    private DispatcherTimer? _autoLock;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;

        if (!Elevation.IsAdministrator())
        {
            Views.Dialog.Show("Administrator rights needed",
                "Netrix needs Administrator rights to scan networks and change adapter IPs.\n\n" +
                "Right-click Netrix and choose \"Run as administrator\".", Views.DialogKind.Warning, "Close");
            Shutdown(1);
            return;
        }

        AppPaths.EnsureCreated();

        // "Netrix.exe --install-zksdk [folder]": install ZKTeco's SDK and exit (used by the Biometrics page and for setup).
        if (e.Args.Length > 0 && e.Args[0] == "--install-zksdk")
        {
            var code = await ZkSdkSetup.RunFromCommandLineAsync(e.Args.Length > 1 ? e.Args[1] : null);
            Shutdown(code);
            return;
        }

        _host = Host.CreateDefaultBuilder(e.Args)
            .ConfigureServices(services =>
            {
                services.AddNetrixData(AppPaths.DatabasePath);
                services.AddSingleton<SettingsStore>();
                services.AddSingleton<AppState>();
                services.AddSingleton<OuiService>();
                services.AddSingleton(_ => new TempIpManager(Path.Combine(AppPaths.DataDirectory, "temp-ips.json")));
                services.AddSingleton<ScannerViewModel>();
                services.AddSingleton<MonitorViewModel>();
                services.AddSingleton<ActivityLog>();
                services.AddSingleton<DashboardViewModel>();
                services.AddSingleton<SitesViewModel>();
                services.AddSingleton<SettingsViewModel>();
                services.AddSingleton<ViewModels.Tools.ToolsViewModel>();
                services.AddSingleton<VideoService>();
                services.AddSingleton<NetworkViewModel>();
                services.AddSingleton<ServersViewModel>();
                services.AddSingleton<NetworkMapViewModel>();
                services.AddSingleton<UpdateService>();
                services.AddSingleton<WatchDogViewModel>();
                services.AddSingleton<ViewModels.Cameras.CamerasViewModel>();
                services.AddSingleton<ViewModels.Biometrics.BiometricsViewModel>();
                services.AddSingleton<ViewModels.Alarm.AlarmViewModel>();
                services.AddSingleton<MainViewModel>();
                services.AddSingleton<MainWindow>();
            })
            .Build();

        await _host.StartAsync();
        await _host.Services.InitializeNetrixDataAsync(AppPaths.DatabasePath);
        await _host.Services.GetRequiredService<OuiService>().LoadAsync();

        // Temporary IPs left behind by a crash or power cut are removed now.
        _host.Services.GetRequiredService<TempIpManager>().RemoveAll();

        StartAutoLock();

        Themes.Theme.Apply(Resources, _host.Services.GetRequiredService<SettingsStore>().Current.DarkTheme);
        MainWindow = _host.Services.GetRequiredService<MainWindow>();
        MainWindow.Show();
        if (e.Args.Contains("--demo"))
        {
            _host.Services.GetRequiredService<ScannerViewModel>().LoadDemo();
            _host.Services.GetRequiredService<WatchDogViewModel>().LoadDemo();
        }
        else if (_host.Services.GetRequiredService<SettingsStore>().Current.WatchDogAutoStart)
        {
            // Give the scanner a moment to pick its adapter.
            var watchDog = _host.Services.GetRequiredService<WatchDogViewModel>();
            Dispatcher.BeginInvoke(watchDog.Start, DispatcherPriority.ApplicationIdle);
        }

        // Quietly look for a newer release; the sidebar's version card says so if there is one.
        if (_host.Services.GetRequiredService<SettingsStore>().Current.CheckUpdatesAtStart)
            _ = _host.Services.GetRequiredService<UpdateService>().CheckAsync(quiet: true);
    }

    private void StartAutoLock()
    {
        var vault = _host!.Services.GetRequiredService<VaultService>();
        var settings = _host.Services.GetRequiredService<SettingsStore>();
        _autoLock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _autoLock.Tick += (_, _) =>
        {
            var minutes = settings.Current.VaultAutoLockMinutes;
            if (minutes > 0 && vault.IsUnlocked && DateTimeOffset.Now - vault.LastActivity > TimeSpan.FromMinutes(minutes))
                vault.Lock();
        };
        _autoLock.Start();
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        _autoLock?.Stop();
        if (_host is not null)
        {
            _host.Services.GetService<VaultService>()?.Lock();
            try { _host.Services.GetService<TempIpManager>()?.RemoveAll(); }
            catch (Exception) { /* best effort on exit; retried at next start */ }
            var servers = _host.Services.GetService<ServersViewModel>();
            if (servers is not null) await servers.StopAllAsync();
            await _host.StopAsync(TimeSpan.FromSeconds(3));
            _host.Dispose();
        }
        base.OnExit(e);
    }

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Views.Dialog.Show("Something went wrong", e.Exception.Message, Views.DialogKind.Danger);
        e.Handled = true;
    }
}
