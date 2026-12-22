using System.IO;
using System.Windows;
using BluetoothManager.App.Services;
using BluetoothManager.App.ViewModels;
using BluetoothManager.App.Views;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Infrastructure.Audio;
using BluetoothManager.Infrastructure.Bluetooth;
using BluetoothManager.Infrastructure.Connection;
using BluetoothManager.Infrastructure.DeviceDiscovery;
using BluetoothManager.Infrastructure.Logging;
using BluetoothManager.Infrastructure.Persistence;
using BluetoothManager.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BluetoothManager.App;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\BluetoothManager_SingleInstance_Mutex_v1";

    private Mutex? _singleInstanceMutex;
    private ServiceProvider? _serviceProvider;
    private MainWindow? _mainWindow;
    private bool _isExplicitExit;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                "Bluetooth Manager is already running in the background. Check your Windows system tray.",
                "Bluetooth Manager",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        var appDataRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BluetoothManager");
        var dbPath = Path.Combine(appDataRoot, "bluetooth_manager.db");
        var settingsPath = Path.Combine(appDataRoot, "appsettings.json");
        var logDir = Path.Combine(appDataRoot, "logs");

        var services = new ServiceCollection();
        ConfigureServices(services, dbPath, settingsPath, logDir);
        _serviceProvider = services.BuildServiceProvider();

        var logger = _serviceProvider.GetRequiredService<ILogger<App>>();
        RegisterGlobalExceptionHandlers(logger);

        try
        {
            var settingsService = _serviceProvider.GetRequiredService<IAppSettingsService>();
            var settings = await settingsService.LoadAsync();

            var themeService = _serviceProvider.GetRequiredService<ThemeService>();
            themeService.ApplyTheme(settings.Theme);

            var trayService = _serviceProvider.GetRequiredService<TrayIconService>();
            trayService.Initialize();
            trayService.OpenRequested += ShowMainWindow;
            trayService.ExitRequested += () => _ = ExitApplicationAsync();
            trayService.ReconnectNowRequested += () =>
            {
                var engine = _serviceProvider.GetRequiredService<IAutoReconnectEngine>();
                engine.TriggerEvaluationPass();
            };
            trayService.ToggleAutoReconnectRequested += () => _ = ToggleGlobalAutoReconnectFromTrayAsync();

            var monitoringService = _serviceProvider.GetRequiredService<IDeviceMonitoringService>();
            await monitoringService.StartAsync();

            var mainVm = _serviceProvider.GetRequiredService<MainWindowViewModel>();
            await mainVm.InitializeAsync();

            _mainWindow = new MainWindow(mainVm, themeService, settingsService, () => _isExplicitExit);
            MainWindow = _mainWindow;

            var startMinimized = e.Args.Any(a =>
                a.Equals("--minimized", StringComparison.OrdinalIgnoreCase)
                || a.Equals("/minimized", StringComparison.OrdinalIgnoreCase));

            if (!startMinimized)
            {
                ShowMainWindow();
            }
            else
            {
                logger.LogInformation("Started minimized to system tray.");
            }
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Fatal error during Bluetooth Manager startup.");
            System.Windows.MessageBox.Show(
                $"Bluetooth Manager failed to initialize:\n\n{ex.Message}",
                "Bluetooth Manager Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            await ExitApplicationAsync();
        }
    }

    private static void ConfigureServices(
        IServiceCollection services,
        string dbPath,
        string settingsPath,
        string logDir)
    {
        var fileLoggerProvider = new RollingFileLoggerProvider(logDir, LogLevel.Information);
        services.AddSingleton<ILogManager>(fileLoggerProvider);
        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddProvider(fileLoggerProvider);
        });

        // Infrastructure — Persistence
        services.AddSingleton(sp => new SqliteDatabaseContext(
            dbPath,
            sp.GetRequiredService<ILogger<SqliteDatabaseContext>>()));
        services.AddSingleton<IDeviceRepository, SqliteDeviceRepository>();
        services.AddSingleton<IConnectionHistoryRepository, SqliteConnectionHistoryRepository>();
        services.AddSingleton<ISettingsRepository, SqliteSettingsRepository>();
        services.AddSingleton<IAppSettingsService>(sp => new JsonAppSettingsService(
            settingsPath,
            sp.GetRequiredService<ISettingsRepository>(),
            sp.GetRequiredService<ILogger<JsonAppSettingsService>>()));

        // Infrastructure — System & Windows Bluetooth / Core Audio
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IStartupRegistrationService, WindowsStartupRegistrationService>();
        services.AddSingleton<ISystemPowerMonitor, WindowsSystemPowerMonitor>();
        services.AddSingleton<IAudioEndpointService, WindowsAudioEndpointService>();
        services.AddSingleton<IBluetoothRadioController, WinRtBluetoothRadioController>();
        services.AddSingleton<IBluetoothDeviceDiscovery, WinRtDeviceDiscoveryService>();
        services.AddSingleton<IBluetoothPairingService, WinRtBluetoothPairingService>();
        services.AddSingleton<IBluetoothBatteryService, WindowsBluetoothBatteryService>();

        // Connection strategies (Composite selects highest-precedence documented Windows API)
        services.AddSingleton<IConnectionStrategy, BluetoothAudioConnectionStrategy>();
        services.AddSingleton<IConnectionStrategy, AudioPlaybackConnectionStrategy>();
        services.AddSingleton<IConnectionStrategy, BleGattConnectionStrategy>();
        services.AddSingleton<IConnectionStrategy, ClassicRfcommConnectionStrategy>();
        services.AddSingleton<IBluetoothConnectionManager, CompositeBluetoothConnectionManager>();

        // Desktop UI Services
        services.AddSingleton<ThemeService>();
        services.AddSingleton<TrayIconService>();
        services.AddSingleton<INotificationPresenter>(sp => sp.GetRequiredService<TrayIconService>());

        // Application Services
        services.AddSingleton<INotificationService, NotificationService>();
        services.AddSingleton<IBluetoothRadioService, BluetoothRadioService>();
        services.AddSingleton<IAutoReconnectEngine, AutoReconnectEngine>();
        services.AddSingleton<IDeviceMonitoringService, DeviceMonitoringService>();

        // ViewModels
        services.AddSingleton<DashboardViewModel>();
        services.AddSingleton<DevicesViewModel>();
        services.AddSingleton<PairDeviceViewModel>();
        services.AddSingleton<ActivityViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<MainWindowViewModel>();
    }

    private void ShowMainWindow()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_mainWindow is null) return;

            if (!_mainWindow.IsVisible)
            {
                _mainWindow.Show();
            }

            if (_mainWindow.WindowState == WindowState.Minimized)
            {
                _mainWindow.WindowState = WindowState.Normal;
            }

            _mainWindow.Activate();
            _mainWindow.Topmost = true;
            _mainWindow.Topmost = false;
            _mainWindow.Focus();
        });
    }

    private async Task ToggleGlobalAutoReconnectFromTrayAsync()
    {
        if (_serviceProvider is null) return;
        var settingsService = _serviceProvider.GetRequiredService<IAppSettingsService>();
        var copy = settingsService.Current.Clone();
        copy.AutoReconnectGloballyEnabled = !copy.AutoReconnectGloballyEnabled;
        await settingsService.SaveAsync(copy);
    }

    public async Task ExitApplicationAsync()
    {
        if (_isExplicitExit)
        {
            return;
        }

        _isExplicitExit = true;

        try
        {
            if (_serviceProvider is not null)
            {
                var monitoring = _serviceProvider.GetService<IDeviceMonitoringService>();
                if (monitoring is not null) await monitoring.DisposeAsync();

                var engine = _serviceProvider.GetService<IAutoReconnectEngine>();
                if (engine is not null) await engine.DisposeAsync();

                var discovery = _serviceProvider.GetService<IBluetoothDeviceDiscovery>();
                if (discovery is not null) await discovery.DisposeAsync();

                var pairing = _serviceProvider.GetService<IBluetoothPairingService>();
                if (pairing is not null) await pairing.DisposeAsync();

                var connectionManager = _serviceProvider.GetService<IBluetoothConnectionManager>();
                if (connectionManager is not null) await connectionManager.DisposeAsync();

                var radioService = _serviceProvider.GetService<IBluetoothRadioService>();
                if (radioService is not null) await radioService.DisposeAsync();

                var radioController = _serviceProvider.GetService<IBluetoothRadioController>();
                if (radioController is not null) await radioController.DisposeAsync();

                var audio = _serviceProvider.GetService<IAudioEndpointService>();
                audio?.Dispose();

                var power = _serviceProvider.GetService<ISystemPowerMonitor>();
                power?.Dispose();

                var mainVm = _serviceProvider.GetService<MainWindowViewModel>();
                mainVm?.Dispose();

                var tray = _serviceProvider.GetService<TrayIconService>();
                tray?.Dispose();

                await _serviceProvider.DisposeAsync();
                _serviceProvider = null;
            }
        }
        catch
        {
            // Ignore shutdown disposal errors
        }
        finally
        {
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;

            Dispatcher.Invoke(() => Shutdown(0));
        }
    }

    private void RegisterGlobalExceptionHandlers(ILogger logger)
    {
        DispatcherUnhandledException += (_, args) =>
        {
            logger.LogError(args.Exception, "Unhandled WPF dispatcher exception.");
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                logger.LogCritical(ex, "Unhandled AppDomain exception.");
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            logger.LogError(args.Exception, "Unobserved task exception.");
            args.SetObserved();
        };
    }
}
