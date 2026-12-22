using System.Collections.ObjectModel;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BluetoothManager.App.ViewModels;

public sealed partial class DevicesViewModel : ObservableObject
{
    private readonly IDeviceMonitoringService _monitoringService;
    private readonly IConnectionHistoryRepository _historyRepository;
    private readonly Dictionary<string, DeviceCardViewModel> _cardMap = new(StringComparer.OrdinalIgnoreCase);

    public event Action? NavigateToPairDeviceRequested;

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _selectedFilter = "All Devices";
    [ObservableProperty] private string _selectedSort = "Priority";
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private string _statusBanner = string.Empty;

    // Selected Device Details Inspector state
    [ObservableProperty] private DeviceCardViewModel? _selectedDevice;
    [ObservableProperty] private bool _isInspectorOpen;
    [ObservableProperty] private string _editLocalName = string.Empty;
    [ObservableProperty] private int _editPriority = 50;
    [ObservableProperty] private bool _editAutoReconnect;
    [ObservableProperty] private bool _editAutoRePairOnDisconnect;
    [ObservableProperty] private int _selectedDeviceFailureCount;
    [ObservableProperty] private string _inspectorFeedback = string.Empty;

    // Live Auto Re-Pair listener banner state
    [ObservableProperty] private bool _isAutoRePairListenerActive;
    [ObservableProperty] private bool _isAutoRePairListenerPaused;
    [ObservableProperty] private bool _hasAutoRePairDevices;
    [ObservableProperty] private string _autoRePairBannerText = string.Empty;

    // Delete / Unpair Confirmation Modal state
    [ObservableProperty] private bool _isDeleteConfirmOpen;
    [ObservableProperty] private DeviceCardViewModel? _deleteTargetDevice;
    [ObservableProperty] private bool _isDeletingDevice;

    // Quick Rename / Custom Alias Modal state
    [ObservableProperty] private bool _isRenameModalOpen;
    [ObservableProperty] private DeviceCardViewModel? _renameTargetDevice;
    [ObservableProperty] private string _renameInputText = string.Empty;

    public ObservableCollection<DeviceCardViewModel> FilteredDevices { get; } = [];
    public ObservableCollection<ConnectionHistoryEntry> SelectedDeviceHistory { get; } = [];

    public IReadOnlyList<string> FilterOptions { get; } =
    [
        "All Devices",
        "Connected",
        "Disconnected",
        "Auto-Reconnect On",
        "Audio Devices",
        "Bluetooth Classic",
        "Bluetooth LE"
    ];

    public IReadOnlyList<string> SortOptions { get; } =
    [
        "Priority",
        "Status",
        "Name (A-Z)",
        "Last Connected"
    ];

    public bool HasNoDevices => FilteredDevices.Count == 0;

    public DevicesViewModel(
        IDeviceMonitoringService monitoringService,
        IConnectionHistoryRepository historyRepository)
    {
        _monitoringService = monitoringService;
        _historyRepository = historyRepository;
        _monitoringService.AutoRePairListenerStateChanged += OnAutoRePairListenerStateChanged;
    }

    private void OnAutoRePairListenerStateChanged(object? sender, bool active)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(UpdateAutoRePairBanner);
    }

    private void UpdateAutoRePairBanner()
    {
        IsAutoRePairListenerActive = _monitoringService.IsAutoRePairListenerActive;
        IsAutoRePairListenerPaused = _monitoringService.IsAutoRePairListenerPaused;

        var waitingDevices = _cardMap.Values
            .Where(d => d.AutoRePairOnDisconnect && !d.IsConnected)
            .Select(d => d.DisplayName)
            .ToList();

        HasAutoRePairDevices = _cardMap.Values.Any(d => d.AutoRePairOnDisconnect);

        if (waitingDevices.Count == 0)
        {
            AutoRePairBannerText = HasAutoRePairDevices
                ? "Auto Re-Pair: all whitelisted controllers are connected (discovery scan stopped)."
                : string.Empty;
        }
        else if (IsAutoRePairListenerPaused)
        {
            AutoRePairBannerText = $"Auto Re-Pair listener paused for: {string.Join(", ", waitingDevices)}.";
        }
        else
        {
            AutoRePairBannerText = $"Auto Re-Pair listening for: {string.Join(", ", waitingDevices)} — press Pairing Mode (SHARE + PS). Scan stops immediately once paired.";
        }
    }

    [RelayCommand]
    private void ToggleAutoRePairListenerPause()
    {
        _monitoringService.SetAutoRePairListenerPaused(!_monitoringService.IsAutoRePairListenerPaused);
        UpdateAutoRePairBanner();
    }

    public void SyncDevices(IReadOnlyList<BluetoothDeviceInfo> snapshot)
    {
        var liveIds = new HashSet<string>(snapshot.Select(d => d.DeviceId), StringComparer.OrdinalIgnoreCase);

        foreach (var stale in _cardMap.Keys.Where(id => !liveIds.Contains(id)).ToList())
        {
            _cardMap.Remove(stale);
            if (SelectedDevice?.DeviceId.Equals(stale, StringComparison.OrdinalIgnoreCase) == true)
            {
                CloseInspector();
            }
        }

        foreach (var model in snapshot)
        {
            UpsertDevice(model, refreshView: false);
        }

        ApplyFilterAndSort();
    }

    public void UpsertDevice(BluetoothDeviceInfo model, bool refreshView = true)
    {
        if (_cardMap.TryGetValue(model.DeviceId, out var existing))
        {
            existing.UpdateFromModel(model);
        }
        else
        {
            _cardMap[model.DeviceId] = new DeviceCardViewModel(
                model,
                ConnectDeviceAsync,
                DisconnectDeviceAsync,
                ToggleAutoReconnectAsync,
                OpenInspector,
                OpenRenameModal,
                OpenDeleteConfirmation);
        }

        if (refreshView)
        {
            ApplyFilterAndSort();
        }
    }

    public void RemoveDevice(string deviceId)
    {
        _cardMap.Remove(deviceId);
        if (SelectedDevice?.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase) == true)
        {
            CloseInspector();
        }

        ApplyFilterAndSort();
    }

    partial void OnSearchQueryChanged(string value) => ApplyFilterAndSort();
    partial void OnSelectedFilterChanged(string value) => ApplyFilterAndSort();
    partial void OnSelectedSortChanged(string value) => ApplyFilterAndSort();

    private void ApplyFilterAndSort()
    {
        IEnumerable<DeviceCardViewModel> query = _cardMap.Values;

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            var term = SearchQuery.Trim();
            query = query.Where(d =>
                d.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || d.OriginalDeviceName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || d.BluetoothAddress.Contains(term, StringComparison.OrdinalIgnoreCase)
                || d.CategoryLabel.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        query = SelectedFilter switch
        {
            "Connected" => query.Where(d => d.IsConnected),
            "Disconnected" => query.Where(d => !d.IsConnected),
            "Auto-Reconnect On" => query.Where(d => d.AutoReconnectEnabled),
            "Audio Devices" => query.Where(d => d.Category is BluetoothDeviceCategory.Headphones
                                                or BluetoothDeviceCategory.Headset
                                                or BluetoothDeviceCategory.Speaker
                                                or BluetoothDeviceCategory.AudioOther),
            "Bluetooth Classic" => query.Where(d => d.DeviceType is BluetoothProtocolType.Classic or BluetoothProtocolType.DualMode),
            "Bluetooth LE" => query.Where(d => d.DeviceType is BluetoothProtocolType.LowEnergy or BluetoothProtocolType.DualMode),
            _ => query
        };

        query = SelectedSort switch
        {
            "Status" => query.OrderByDescending(d => d.IsConnected).ThenBy(d => d.Priority).ThenBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase),
            "Name (A-Z)" => query.OrderBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase),
            "Last Connected" => query.OrderByDescending(d => d.LastConnected ?? DateTimeOffset.MinValue).ThenBy(d => d.Priority),
            _ => query.OrderBy(d => d.Priority).ThenByDescending(d => d.IsConnected).ThenBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase)
        };

        var sorted = query.ToList();
        FilteredDevices.Clear();
        foreach (var item in sorted)
        {
            FilteredDevices.Add(item);
        }

        OnPropertyChanged(nameof(HasNoDevices));
        UpdateAutoRePairBanner();
    }

    private async Task ConnectDeviceAsync(DeviceCardViewModel card)
    {
        StatusBanner = $"Connecting to {card.DisplayName}...";
        InspectorFeedback = string.Empty;
        var outcome = await _monitoringService.ConnectDeviceAsync(card.DeviceId);
        StatusBanner = $"{card.DisplayName}: {outcome.Message}";
        if (SelectedDevice?.DeviceId == card.DeviceId)
        {
            InspectorFeedback = string.IsNullOrWhiteSpace(outcome.ErrorDetails)
                ? outcome.Message
                : $"{outcome.Message} — {outcome.ErrorDetails}";
            await LoadSelectedDeviceHistoryAsync(card.DeviceId);
        }
    }

    private async Task DisconnectDeviceAsync(DeviceCardViewModel card)
    {
        StatusBanner = $"Disconnecting {card.DisplayName}...";
        InspectorFeedback = string.Empty;
        var outcome = await _monitoringService.DisconnectDeviceAsync(card.DeviceId);
        StatusBanner = $"{card.DisplayName}: {outcome.Message}";
        if (SelectedDevice?.DeviceId == card.DeviceId)
        {
            InspectorFeedback = string.IsNullOrWhiteSpace(outcome.ErrorDetails)
                ? outcome.Message
                : $"{outcome.Message} — {outcome.ErrorDetails}";
            await LoadSelectedDeviceHistoryAsync(card.DeviceId);
        }
    }

    private async Task ToggleAutoReconnectAsync(DeviceCardViewModel card, bool enabled)
    {
        await _monitoringService.UpdateDevicePreferencesAsync(
            card.DeviceId,
            enabled,
            card.Priority,
            card.LocalDisplayName);

        if (SelectedDevice?.DeviceId == card.DeviceId)
        {
            EditAutoReconnect = enabled;
        }

        StatusBanner = enabled
            ? $"Automatic reconnection enabled for {card.DisplayName}."
            : $"Automatic reconnection disabled for {card.DisplayName}.";
    }

    private void OpenInspector(DeviceCardViewModel card)
    {
        SelectedDevice = card;
        EditLocalName = card.LocalDisplayName ?? string.Empty;
        EditPriority = card.Priority;
        EditAutoReconnect = card.AutoReconnectEnabled;
        EditAutoRePairOnDisconnect = card.AutoRePairOnDisconnect;
        InspectorFeedback = string.Empty;
        IsInspectorOpen = true;
        _ = LoadSelectedDeviceHistoryAsync(card.DeviceId);
    }

    private async Task LoadSelectedDeviceHistoryAsync(string deviceId)
    {
        var history = await _historyRepository.GetRecentAsync(limit: 40, deviceId: deviceId);
        var failures = await _historyRepository.GetFailureCountAsync(deviceId);

        SelectedDeviceFailureCount = failures;
        SelectedDeviceHistory.Clear();
        foreach (var item in history)
        {
            SelectedDeviceHistory.Add(item);
        }
    }

    [RelayCommand]
    private void CloseInspector()
    {
        IsInspectorOpen = false;
        SelectedDevice = null;
        InspectorFeedback = string.Empty;
    }

    [RelayCommand]
    private void SetPriorityPreset(string presetValue)
    {
        if (int.TryParse(presetValue, out var parsed))
        {
            EditPriority = Math.Clamp(parsed, 1, 100);
        }
    }

    [RelayCommand]
    private async Task SaveDevicePreferencesAsync()
    {
        if (SelectedDevice is null) return;

        var clampedPriority = Math.Clamp(EditPriority, 1, 100);
        EditPriority = clampedPriority;

        await _monitoringService.UpdateDevicePreferencesAsync(
            SelectedDevice.DeviceId,
            EditAutoReconnect,
            clampedPriority,
            EditLocalName,
            EditAutoRePairOnDisconnect);

        InspectorFeedback = EditAutoRePairOnDisconnect
            ? "Saved! Auto Unpair & Re-Pair is enabled for this MAC address (stops scanning automatically once paired)."
            : "Device preferences saved (Windows pairing records preserved).";
        StatusBanner = $"Updated preferences for {SelectedDevice.DisplayName}.";
    }

    private void OpenRenameModal(DeviceCardViewModel card)
    {
        RenameTargetDevice = card;
        RenameInputText = card.LocalDisplayName ?? string.Empty;
        IsRenameModalOpen = true;
    }

    [RelayCommand]
    private void CancelRenameModal()
    {
        IsRenameModalOpen = false;
        RenameTargetDevice = null;
        RenameInputText = string.Empty;
    }

    [RelayCommand]
    private async Task ClearRenameAliasAsync()
    {
        if (RenameTargetDevice is null) return;
        RenameInputText = string.Empty;
        await SaveRenameModalAsync();
    }

    [RelayCommand]
    private async Task SaveRenameModalAsync()
    {
        if (RenameTargetDevice is null) return;

        var target = RenameTargetDevice;
        var alias = string.IsNullOrWhiteSpace(RenameInputText) ? null : RenameInputText.Trim();

        await _monitoringService.UpdateDevicePreferencesAsync(
            target.DeviceId,
            target.AutoReconnectEnabled,
            target.Priority,
            alias,
            target.AutoRePairOnDisconnect);

        if (SelectedDevice?.DeviceId == target.DeviceId)
        {
            EditLocalName = alias ?? string.Empty;
        }

        IsRenameModalOpen = false;
        RenameTargetDevice = null;
        StatusBanner = alias is not null
            ? $"Saved custom alias '{alias}' for {target.OriginalDeviceName} ({target.BluetoothAddress})."
            : $"Restored original name '{target.OriginalDeviceName}'.";
    }

    private void OpenDeleteConfirmation(DeviceCardViewModel card)
    {
        DeleteTargetDevice = card;
        IsDeleteConfirmOpen = true;
    }

    [RelayCommand]
    private void OpenDeleteConfirmationForSelected()
    {
        if (SelectedDevice is not null)
        {
            OpenDeleteConfirmation(SelectedDevice);
        }
    }

    [RelayCommand]
    private void CancelDeleteConfirmation()
    {
        if (IsDeletingDevice) return;
        IsDeleteConfirmOpen = false;
        DeleteTargetDevice = null;
    }

    [RelayCommand]
    private async Task ConfirmUnpairAndDeleteAsync()
    {
        if (DeleteTargetDevice is null || IsDeletingDevice) return;

        IsDeletingDevice = true;
        var target = DeleteTargetDevice;
        try
        {
            StatusBanner = $"Unpairing and removing '{target.DisplayName}' from Windows...";
            var outcome = await _monitoringService.UnpairAndDeleteDeviceAsync(target.DeviceId);

            if (outcome.IsSuccess)
            {
                if (SelectedDevice?.DeviceId == target.DeviceId)
                {
                    CloseInspector();
                }

                IsDeleteConfirmOpen = false;
                DeleteTargetDevice = null;
                StatusBanner = outcome.Message;
            }
            else
            {
                IsDeleteConfirmOpen = false;
                DeleteTargetDevice = null;
                StatusBanner = outcome.Message;
                if (SelectedDevice?.DeviceId == target.DeviceId)
                {
                    InspectorFeedback = outcome.Message;
                }
            }
        }
        finally
        {
            IsDeletingDevice = false;
        }
    }

    [RelayCommand]
    private async Task ConfirmRemoveLocalProfileOnlyAsync()
    {
        if (DeleteTargetDevice is null || IsDeletingDevice) return;

        IsDeletingDevice = true;
        var target = DeleteTargetDevice;
        try
        {
            await _monitoringService.RemoveLocalDeviceProfileAsync(target.DeviceId);
            if (SelectedDevice?.DeviceId == target.DeviceId)
            {
                CloseInspector();
            }

            IsDeleteConfirmOpen = false;
            DeleteTargetDevice = null;
            StatusBanner = $"Removed local profile for '{target.DisplayName}'. Windows Bluetooth pairing was preserved.";
        }
        finally
        {
            IsDeletingDevice = false;
        }
    }

    [RelayCommand]
    private async Task RemoveLocalProfileAsync()
    {
        if (SelectedDevice is null) return;

        var name = SelectedDevice.DisplayName;
        var id = SelectedDevice.DeviceId;
        await _monitoringService.RemoveLocalDeviceProfileAsync(id);
        CloseInspector();
        StatusBanner = $"Removed local profile for '{name}'. Windows Bluetooth pairing was NOT deleted.";
    }

    [RelayCommand]
    private void OpenPairNewDevice() => NavigateToPairDeviceRequested?.Invoke();

    [RelayCommand]
    private async Task RefreshDevicesAsync()
    {
        if (IsRefreshing) return;
        IsRefreshing = true;
        try
        {
            await _monitoringService.RefreshDevicesAsync();
            SyncDevices(_monitoringService.GetDevicesSnapshot());
            StatusBanner = "Paired Bluetooth device list refreshed.";
        }
        finally
        {
            IsRefreshing = false;
        }
    }
}
