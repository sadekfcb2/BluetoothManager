using System.Collections.ObjectModel;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BluetoothManager.App.ViewModels;

public sealed partial class DashboardViewModel : ObservableObject
{
    private readonly IDeviceMonitoringService _monitoringService;
    private readonly IBluetoothRadioService _radioService;
    private readonly IAutoReconnectEngine _reconnectEngine;
    private readonly IConnectionHistoryRepository _historyRepository;
    private readonly IAppSettingsService _settingsService;

    [ObservableProperty] private string _adapterName = "Checking adapter...";
    [ObservableProperty] private string _radioStateLabel = "Unknown";
    [ObservableProperty] private string _radioStatusMessage = string.Empty;
    [ObservableProperty] private string _radioAddress = string.Empty;
    [ObservableProperty] private bool _isBluetoothEnabled;
    [ObservableProperty] private bool _isAdapterAvailable;
    [ObservableProperty] private bool _canToggleRadio;
    [ObservableProperty] private bool _isTogglingRadio;

    [ObservableProperty] private int _pairedDevicesCount;
    [ObservableProperty] private int _connectedDevicesCount;
    [ObservableProperty] private int _waitingForConnectionCount;
    [ObservableProperty] private int _autoReconnectEnabledCount;

    [ObservableProperty] private bool _isAutoReconnectGloballyEnabled = true;
    [ObservableProperty] private string _engineStatusLabel = "Active";
    [ObservableProperty] private string _actionBannerMessage = string.Empty;
    [ObservableProperty] private bool _isRefreshing;

    public ObservableCollection<ConnectionHistoryEntry> RecentActivity { get; } = [];
    public ObservableCollection<BluetoothDeviceInfo> PriorityDevices { get; } = [];

    public DashboardViewModel(
        IDeviceMonitoringService monitoringService,
        IBluetoothRadioService radioService,
        IAutoReconnectEngine reconnectEngine,
        IConnectionHistoryRepository historyRepository,
        IAppSettingsService settingsService)
    {
        _monitoringService = monitoringService;
        _radioService = radioService;
        _reconnectEngine = reconnectEngine;
        _historyRepository = historyRepository;
        _settingsService = settingsService;
    }

    public async Task RefreshAllAsync()
    {
        UpdateRadioStatus(_radioService.CurrentStatus);
        UpdateDeviceStats(_monitoringService.GetDevicesSnapshot());
        IsAutoReconnectGloballyEnabled = _settingsService.Current.AutoReconnectGloballyEnabled;
        EngineStatusLabel = IsAutoReconnectGloballyEnabled
            ? (IsBluetoothEnabled ? "Monitoring & Ready" : "Paused (Radio Off)")
            : "Paused by User";

        var recent = await _historyRepository.GetRecentAsync(limit: 12);
        RecentActivity.Clear();
        foreach (var entry in recent)
        {
            RecentActivity.Add(entry);
        }
    }

    public void UpdateRadioStatus(RadioStatusInfo status)
    {
        AdapterName = status.AdapterName;
        IsBluetoothEnabled = status.IsEnabled;
        IsAdapterAvailable = status.IsAdapterAvailable;
        CanToggleRadio = status.CanToggleState;
        RadioAddress = string.IsNullOrWhiteSpace(status.RadioAddress) ? string.Empty : $"Adapter Address: {status.RadioAddress}";
        RadioStatusMessage = status.StatusMessage ?? string.Empty;

        RadioStateLabel = status.State switch
        {
            BluetoothRadioState.On => "Enabled",
            BluetoothRadioState.Off => "Turned Off",
            BluetoothRadioState.Disabled => "Disabled",
            BluetoothRadioState.NotPresent => "No Adapter",
            BluetoothRadioState.AccessDenied => "Access Denied",
            _ => "Unknown"
        };

        EngineStatusLabel = IsAutoReconnectGloballyEnabled
            ? (IsBluetoothEnabled ? "Monitoring & Ready" : "Paused (Radio Off)")
            : "Paused by User";
    }

    public void UpdateDeviceStats(IReadOnlyList<BluetoothDeviceInfo> devices)
    {
        PairedDevicesCount = devices.Count(d => d.IsPaired);
        ConnectedDevicesCount = devices.Count(d => d.ConnectionState == ConnectionState.Connected);
        AutoReconnectEnabledCount = devices.Count(d => d.AutoReconnectEnabled);
        WaitingForConnectionCount = devices.Count(d =>
            d.AutoReconnectEnabled
            && d.ConnectionState != ConnectionState.Connected
            && d.SupportLevel != ConnectionSupportLevel.OsManagedOrPeripheralInitiated);

        PriorityDevices.Clear();
        foreach (var dev in devices
                     .Where(d => d.AutoReconnectEnabled || d.ConnectionState == ConnectionState.Connected)
                     .OrderBy(d => d.Priority)
                     .ThenByDescending(d => d.ConnectionState == ConnectionState.Connected)
                     .Take(5))
        {
            PriorityDevices.Add(dev);
        }
    }

    public void PrependActivity(ConnectionHistoryEntry entry)
    {
        RecentActivity.Insert(0, entry);
        while (RecentActivity.Count > 12)
        {
            RecentActivity.RemoveAt(RecentActivity.Count - 1);
        }
    }

    [RelayCommand]
    private async Task ToggleBluetoothRadioAsync()
    {
        if (IsTogglingRadio || !IsAdapterAvailable)
        {
            return;
        }

        IsTogglingRadio = true;
        ActionBannerMessage = string.Empty;
        try
        {
            var target = !IsBluetoothEnabled;
            var (success, message) = await _radioService.SetEnabledAsync(target);
            UpdateRadioStatus(_radioService.CurrentStatus);
            ActionBannerMessage = message;
            if (!success)
            {
                return;
            }
        }
        finally
        {
            IsTogglingRadio = false;
        }
    }

    [RelayCommand]
    private async Task ToggleGlobalAutoReconnectAsync()
    {
        var updated = _settingsService.Current.Clone();
        updated.AutoReconnectGloballyEnabled = !updated.AutoReconnectGloballyEnabled;
        await _settingsService.SaveAsync(updated);
        IsAutoReconnectGloballyEnabled = updated.AutoReconnectGloballyEnabled;
        EngineStatusLabel = IsAutoReconnectGloballyEnabled
            ? (IsBluetoothEnabled ? "Monitoring & Ready" : "Paused (Radio Off)")
            : "Paused by User";
        ActionBannerMessage = IsAutoReconnectGloballyEnabled
            ? "Automatic reconnection enabled globally."
            : "Automatic reconnection paused globally.";
    }

    [RelayCommand]
    private async Task RefreshNowAsync()
    {
        if (IsRefreshing) return;
        IsRefreshing = true;
        try
        {
            await _radioService.RefreshAsync();
            await _monitoringService.RefreshDevicesAsync();
            _reconnectEngine.TriggerEvaluationPass();
            await RefreshAllAsync();
            ActionBannerMessage = "Refreshed Bluetooth adapter and paired devices.";
        }
        finally
        {
            IsRefreshing = false;
        }
    }
}
