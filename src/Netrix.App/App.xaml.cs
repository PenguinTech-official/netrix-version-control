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

    private Mutex? _singleInstance;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, a) => { if (a.ExceptionObject is Exception ex) CrashLog.Write("Netrix crashed", ex); };
        TaskScheduler.UnobservedTaskException += (_, a) => { CrashLog.Write("Background task failed", a.Exception); a.SetObserved(); };
        try
        {
            await StartAsync(e);
        }
        catch (Exception ex)
        {
            CrashLog.Write("Start-up failed", ex);
            Views.Dialog.Show("Netrix couldn't start",
                $"{ex.Message}\n\nDetails are in {CrashLog.FilePath}\nCopies of your sites and passwords are in {AppPaths.BackupsDirectory}", Views.DialogKind.Danger, "Close");
            Shutdown(1);
        }
    }

    private async Task StartAsync(StartupEventArgs e)
    {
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

        // A second Netrix would remove the first one's temporary IPs and overwrite its settings.
        if (!BecomeOnlyInstance(wait: e.Args.Contains("--restarted") ? TimeSpan.FromSeconds(20) : TimeSpan.Zero))
        {
            if (!ShowRunningInstance())
                Views.Dialog.Show("Netrix is already open", "Close the other Netrix first. If you can't see it, end it in Task Manager.", Views.DialogKind.Info, "Close");
            Shutdown(0);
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
            _ = Dispatcher.BeginInvoke(watchDog.Start, DispatcherPriority.ApplicationIdle);
        }

        // Quietly look for a newer release; the sidebar's version card says so if there is one.
        if (_host.Services.GetRequiredService<SettingsStore>().Current.CheckUpdatesAtStart)
            _ = _host.Services.GetRequiredService<UpdateService>().CheckAsync(quiet: true);
    }

    private bool BecomeOnlyInstance(TimeSpan wait)
    {
        try
        {
            _singleInstance = new Mutex(false, @"Global\Netrix-8D0B7C52");
            return _singleInstance.WaitOne(wait);
        }
        catch (AbandonedMutexException) { return true; }          // the other one crashed or was ended
        catch (UnauthorizedAccessException) { return true; }       // can't tell; better to run than not
    }

    /// <summary>Brings the Netrix that is already open to the front.</summary>
    private static bool ShowRunningInstance()
    {
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        foreach (var other in System.Diagnostics.Process.GetProcessesByName(me.ProcessName))
            using (other)
            {
                if (other.Id == me.Id || other.MainWindowHandle == IntPtr.Zero) continue;
                if (IsIconic(other.MainWindowHandle)) ShowWindow(other.MainWindowHandle, 9); // SW_RESTORE
                return SetForegroundWindow(other.MainWindowHandle);
            }
        return false;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);

    /// <summary>Windows was locked or is going to sleep: someone else could open the laptop next.</summary>
    private void LockVaultWhenAway()
    {
        if (_host!.Services.GetRequiredService<SettingsStore>().Current.VaultAutoLockMinutes > 0)
            _host.Services.GetRequiredService<VaultService>().Lock();
    }

    private void OnSessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        if (e.Reason is Microsoft.Win32.SessionSwitchReason.SessionLock or Microsoft.Win32.SessionSwitchReason.ConsoleDisconnect) Dispatcher.BeginInvoke(LockVaultWhenAway);
    }

    private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Suspend) Dispatcher.BeginInvoke(LockVaultWhenAway);
    }

    private void StartAutoLock()
    {
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;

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
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        Shell.ClearSecret();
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

    private static (string Text, DateTime At) _lastError;
    private static bool _showingError;

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        // The same error from a timer would open a box every few seconds, on top of each other.
        var repeated = _lastError.Text == e.Exception.Message && DateTime.Now - _lastError.At < TimeSpan.FromMinutes(1);
        if (!repeated) CrashLog.Write("Unexpected error", e.Exception);
        _lastError = (e.Exception.Message, DateTime.Now);
        if (repeated || _showingError) return;
        _showingError = true;
        try { Views.Dialog.Show("Something went wrong", $"{e.Exception.Message}\n\nDetails are in {CrashLog.FilePath}", Views.DialogKind.Danger); }
        finally { _showingError = false; }
    }
}
