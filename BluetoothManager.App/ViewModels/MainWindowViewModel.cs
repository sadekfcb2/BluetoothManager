using System.Windows;
using BluetoothManager.App.Services;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Events;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BluetoothManager.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly IDeviceMonitoringService _monitoringService;
    private readonly IBluetoothRadioService _radioService;
    private readonly IAppSettingsService _settingsService;
    private readonly TrayIconService _trayIconService;

    public DashboardViewModel Dashboard { get; }
    public DevicesViewModel Devices { get; }
    public PairDeviceViewModel PairDevice { get; }
    public ActivityViewModel Activity { get; }
    public SettingsViewModel Settings { get; }

    [ObservableProperty] private ObservableObject _currentPage;
    [ObservableProperty] private string _selectedNavKey = "Dashboard";
    [ObservableProperty] private string _sidebarRadioStatus = "Checking...";
    [ObservableProperty] private bool _isSidebarRadioOn;
    [ObservableProperty] private int _sidebarConnectedCount;
    [ObservableProperty] private bool _isAutoReconnectActive = true;

    public MainWindowViewModel(
        IDeviceMonitoringService monitoringService,
        IBluetoothRadioService radioService,
        IAppSettingsService settingsService,
        TrayIconService trayIconService,
        DashboardViewModel dashboard,
        DevicesViewModel devices,
        PairDeviceViewModel pairDevice,
        ActivityViewModel activity,
        SettingsViewModel settings)
    {
        _monitoringService = monitoringService;
        _radioService = radioService;
        _settingsService = settingsService;
        _trayIconService = trayIconService;

        Dashboard = dashboard;
        Devices = devices;
        PairDevice = pairDevice;
        Activity = activity;
        Settings = settings;
        _currentPage = dashboard;

        PairDevice.NavigateToDevicesRequested += () => Navigate("Devices");
        Devices.NavigateToPairDeviceRequested += () => Navigate("PairDevice");

        _monitoringService.DeviceAddedOrUpdated += OnDeviceAddedOrUpdated;
        _monitoringService.DeviceRemoved += OnDeviceRemoved;
        _monitoringService.HistoryEntryRecorded += OnHistoryEntryRecorded;
        _radioService.RadioStateChanged += OnRadioStateChanged;
        _settingsService.SettingsChanged += OnSettingsChanged;
    }

    public async Task InitializeAsync()
    {
        Settings.LoadFromCurrent();
        await Dashboard.RefreshAllAsync();
        Devices.SyncDevices(_monitoringService.GetDevicesSnapshot());
        await Activity.LoadAsync();
        UpdateChromeIndicators();
    }

    [RelayCommand]
    private void Navigate(string pageKey)
    {
        // Always stop nearby inquiry scan when navigating away from Pair New Device (saves battery)
        if (SelectedNavKey == "PairDevice" && pageKey != "PairDevice" && PairDevice.IsScanning)
        {
            _ = PairDevice.StopScanAsync();
        }

        SelectedNavKey = pageKey;
        CurrentPage = pageKey switch
        {
            "Devices" => Devices,
            "PairDevice" => PairDevice,
            "Activity" => Activity,
            "Settings" => Settings,
            _ => Dashboard
        };

        if (pageKey == "Settings")
        {
            Settings.RefreshDevicePriorities();
        }
        else if (pageKey == "Activity")
        {
            _ = Activity.LoadAsync();
        }
    }

    private void OnDeviceAddedOrUpdated(object? sender, DeviceDiscoveredEventArgs e)
    {
        DispatchUi(() =>
        {
            Devices.UpsertDevice(e.Device);
            var snapshot = _monitoringService.GetDevicesSnapshot();
            Dashboard.UpdateDeviceStats(snapshot);
            UpdateChromeIndicators(snapshot);
        });
    }

    private void OnDeviceRemoved(object? sender, DeviceRemovedEventArgs e)
    {
        DispatchUi(() =>
        {
            Devices.RemoveDevice(e.DeviceId);
            var snapshot = _monitoringService.GetDevicesSnapshot();
            Dashboard.UpdateDeviceStats(snapshot);
            UpdateChromeIndicators(snapshot);
        });
    }

    private void OnHistoryEntryRecorded(object? sender, ConnectionHistoryEntry entry)
    {
        DispatchUi(() =>
        {
            Dashboard.PrependActivity(entry);
            Activity.PrependEntry(entry);
        });
    }

    private void OnRadioStateChanged(object? sender, RadioStateChangedEventArgs e)
    {
        DispatchUi(() =>
        {
            Dashboard.UpdateRadioStatus(e.CurrentStatus);
            UpdateChromeIndicators();
        });
    }

    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        DispatchUi(() =>
        {
            IsAutoReconnectActive = settings.AutoReconnectGloballyEnabled;
            Dashboard.IsAutoReconnectGloballyEnabled = settings.AutoReconnectGloballyEnabled;
            UpdateChromeIndicators();
        });
    }

    private void UpdateChromeIndicators(IReadOnlyList<BluetoothDeviceInfo>? snapshot = null)
    {
        var list = snapshot ?? _monitoringService.GetDevicesSnapshot();
        var radio = _radioService.CurrentStatus;
        IsSidebarRadioOn = radio.IsEnabled;
        SidebarRadioStatus = radio.State switch
        {
            BluetoothRadioState.On => "Bluetooth On",
            BluetoothRadioState.Off => "Bluetooth Off",
            BluetoothRadioState.Disabled => "Radio Disabled",
            BluetoothRadioState.NotPresent => "No Adapter",
            _ => "Bluetooth"
        };
        SidebarConnectedCount = list.Count(d => d.ConnectionState == ConnectionState.Connected);
        IsAutoReconnectActive = _settingsService.Current.AutoReconnectGloballyEnabled;

        _trayIconService.UpdateStatus(radio, IsAutoReconnectActive, list);
    }

    private static void DispatchUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        if (dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(action);
        }
    }

    public void Dispose()
    {
        _monitoringService.DeviceAddedOrUpdated -= OnDeviceAddedOrUpdated;
        _monitoringService.DeviceRemoved -= OnDeviceRemoved;
        _monitoringService.HistoryEntryRecorded -= OnHistoryEntryRecorded;
        _radioService.RadioStateChanged -= OnRadioStateChanged;
        _settingsService.SettingsChanged -= OnSettingsChanged;
        PairDevice.Dispose();
    }
}
