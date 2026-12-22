using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using BluetoothManager.App.Services;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BluetoothManager.App.ViewModels;

public sealed partial class DevicePriorityItemViewModel(BluetoothDeviceInfo device) : ObservableObject
{
    public string DeviceId { get; } = device.DeviceId;
    public string DisplayName { get; } = device.EffectiveDisplayName;
    public BluetoothDeviceCategory Category { get; } = device.Category;
    public bool AutoReconnectEnabled { get; } = device.AutoReconnectEnabled;
    public string? LocalDisplayName { get; } = device.LocalDisplayName;

    [ObservableProperty] private int _priority = device.Priority;
}

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly IAppSettingsService _settingsService;
    private readonly IStartupRegistrationService _startupService;
    private readonly IDeviceMonitoringService _monitoringService;
    private readonly IConnectionHistoryRepository _historyRepository;
    private readonly ILogManager _logManager;
    private readonly ThemeService _themeService;

    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _minimizeToTray = true;
    [ObservableProperty] private bool _runInBackground = true;
    [ObservableProperty] private bool _autoReconnectGloballyEnabled = true;
    [ObservableProperty] private bool _enableBleAdvertisementAssist = true;
    [ObservableProperty] private bool _autoTryDefaultPairingPin = true;

    [ObservableProperty] private int _retryInitialDelaySeconds = 5;
    [ObservableProperty] private double _retryBackoffMultiplier = 2.0;
    [ObservableProperty] private int _retryMaxDelaySeconds = 120;
    [ObservableProperty] private int _maxRetryCount = 5;
    [ObservableProperty] private int _connectionTimeoutSeconds = 15;
    [ObservableProperty] private int _maxConcurrentConnections = 2;

    [ObservableProperty] private AppTheme _selectedTheme = AppTheme.Dark;

    [ObservableProperty] private bool _enableNotifications = true;
    [ObservableProperty] private bool _notifyOnConnected = true;
    [ObservableProperty] private bool _notifyOnDisconnected = true;
    [ObservableProperty] private bool _notifyOnFailed = true;

    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private string _logDirectoryPath = string.Empty;
    [ObservableProperty] private string _settingsFilePath = string.Empty;

    public ObservableCollection<DevicePriorityItemViewModel> DevicePriorities { get; } = [];
    public IReadOnlyList<AppTheme> ThemeOptions { get; } = [AppTheme.Dark, AppTheme.Light];

    public string BackoffPreview
    {
        get
        {
            var policy = new RetryPolicyConfig
            {
                InitialDelaySeconds = RetryInitialDelaySeconds,
                BackoffMultiplier = RetryBackoffMultiplier,
                MaxDelaySeconds = RetryMaxDelaySeconds,
                MaxRetryCount = MaxRetryCount
            }.Sanitize();

            if (policy.MaxRetryCount == 0)
            {
                return "Single attempt only (no retries)";
            }

            var steps = Enumerable.Range(1, Math.Min(policy.MaxRetryCount, 8))
                .Select(n => $"{Math.Round(policy.CalculateDelay(n).TotalSeconds):0}s");
            var suffix = policy.MaxRetryCount > 8 ? " ..." : string.Empty;
            return $"Retry delays: {string.Join(" → ", steps)}{suffix}";
        }
    }

    public SettingsViewModel(
        IAppSettingsService settingsService,
        IStartupRegistrationService startupService,
        IDeviceMonitoringService monitoringService,
        IConnectionHistoryRepository historyRepository,
        ILogManager logManager,
        ThemeService themeService)
    {
        _settingsService = settingsService;
        _startupService = startupService;
        _monitoringService = monitoringService;
        _historyRepository = historyRepository;
        _logManager = logManager;
        _themeService = themeService;
        LogDirectoryPath = _logManager.LogDirectory;
        SettingsFilePath = _settingsService.SettingsFilePath;
    }

    public void LoadFromCurrent()
    {
        var s = _settingsService.Current;
        StartWithWindows = s.StartWithWindows || _startupService.IsRegisteredForStartup();
        MinimizeToTray = s.MinimizeToTray;
        RunInBackground = s.RunInBackground;
        AutoReconnectGloballyEnabled = s.AutoReconnectGloballyEnabled;
        EnableBleAdvertisementAssist = s.EnableBleAdvertisementAssist;
        AutoTryDefaultPairingPin = s.AutoTryDefaultPairingPin;

        RetryInitialDelaySeconds = s.RetryInitialDelaySeconds;
        RetryBackoffMultiplier = s.RetryBackoffMultiplier;
        RetryMaxDelaySeconds = s.RetryMaxDelaySeconds;
        MaxRetryCount = s.MaxRetryCount;
        ConnectionTimeoutSeconds = s.ConnectionTimeoutSeconds;
        MaxConcurrentConnections = s.MaxConcurrentConnections;

        SelectedTheme = s.Theme;

        EnableNotifications = s.EnableNotifications;
        NotifyOnConnected = s.NotifyOnConnected;
        NotifyOnDisconnected = s.NotifyOnDisconnected;
        NotifyOnFailed = s.NotifyOnFailed;

        RefreshDevicePriorities();
        OnPropertyChanged(nameof(BackoffPreview));
    }

    public void RefreshDevicePriorities()
    {
        DevicePriorities.Clear();
        foreach (var dev in _monitoringService.GetDevicesSnapshot().OrderBy(d => d.Priority).ThenBy(d => d.EffectiveDisplayName))
        {
            DevicePriorities.Add(new DevicePriorityItemViewModel(dev));
        }
    }

    partial void OnRetryInitialDelaySecondsChanged(int value) => OnPropertyChanged(nameof(BackoffPreview));
    partial void OnRetryBackoffMultiplierChanged(double value) => OnPropertyChanged(nameof(BackoffPreview));
    partial void OnRetryMaxDelaySecondsChanged(int value) => OnPropertyChanged(nameof(BackoffPreview));
    partial void OnMaxRetryCountChanged(int value) => OnPropertyChanged(nameof(BackoffPreview));

    partial void OnSelectedThemeChanged(AppTheme value)
    {
        _themeService.ApplyTheme(value);
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        var updated = new AppSettings
        {
            StartWithWindows = StartWithWindows,
            MinimizeToTray = MinimizeToTray,
            RunInBackground = RunInBackground,
            AutoReconnectGloballyEnabled = AutoReconnectGloballyEnabled,
            EnableBleAdvertisementAssist = EnableBleAdvertisementAssist,
            AutoTryDefaultPairingPin = AutoTryDefaultPairingPin,
            RetryInitialDelaySeconds = RetryInitialDelaySeconds,
            RetryBackoffMultiplier = RetryBackoffMultiplier,
            RetryMaxDelaySeconds = RetryMaxDelaySeconds,
            MaxRetryCount = MaxRetryCount,
            ConnectionTimeoutSeconds = ConnectionTimeoutSeconds,
            MaxConcurrentConnections = MaxConcurrentConnections,
            Theme = SelectedTheme,
            EnableNotifications = EnableNotifications,
            NotifyOnConnected = NotifyOnConnected,
            NotifyOnDisconnected = NotifyOnDisconnected,
            NotifyOnFailed = NotifyOnFailed
        };

        await _settingsService.SaveAsync(updated);
        var startupOk = _startupService.SetStartWithWindows(updated.StartWithWindows);

        foreach (var item in DevicePriorities)
        {
            await _monitoringService.UpdateDevicePreferencesAsync(
                item.DeviceId,
                item.AutoReconnectEnabled,
                Math.Clamp(item.Priority, 1, 100),
                item.LocalDisplayName);
        }

        _themeService.ApplyTheme(updated.Theme);
        LoadFromCurrent();

        StatusMessage = startupOk
            ? "Settings and device priorities saved."
            : "Settings saved (note: Windows startup registration could not be modified).";
    }

    [RelayCommand]
    private async Task ResetDefaultsAsync()
    {
        var defaults = new AppSettings();
        await _settingsService.SaveAsync(defaults);
        _startupService.SetStartWithWindows(defaults.StartWithWindows);
        _themeService.ApplyTheme(defaults.Theme);
        LoadFromCurrent();
        StatusMessage = "Restored default settings.";
    }

    [RelayCommand]
    private void MovePriorityUp(DevicePriorityItemViewModel? item)
    {
        if (item is null) return;
        item.Priority = Math.Max(1, item.Priority - 5);
    }

    [RelayCommand]
    private void MovePriorityDown(DevicePriorityItemViewModel? item)
    {
        if (item is null) return;
        item.Priority = Math.Min(100, item.Priority + 5);
    }

    [RelayCommand]
    private async Task ClearLogsAsync()
    {
        await _logManager.ClearLogsAsync();
        StatusMessage = "Application log files cleared.";
    }

    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        await _historyRepository.ClearAllAsync();
        StatusMessage = "Connection history cleared from SQLite database.";
    }

    [RelayCommand]
    private void OpenLogsFolder()
    {
        try
        {
            Directory.CreateDirectory(_logManager.LogDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = _logManager.LogDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Unable to open logs folder: {ex.Message}";
        }
    }
}
