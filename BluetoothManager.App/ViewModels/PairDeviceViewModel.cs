using System.Collections.ObjectModel;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BluetoothManager.App.ViewModels;

public sealed partial class NearbyDeviceItemViewModel : ObservableObject
{
    private readonly Func<NearbyDeviceItemViewModel, Task> _pairCallback;

    public string DeviceId { get; }

    [ObservableProperty] private string _displayName = string.Empty;
    [ObservableProperty] private string _bluetoothAddress = "Unknown";
    [ObservableProperty] private BluetoothProtocolType _deviceType;
    [ObservableProperty] private BluetoothDeviceCategory _category;
    [ObservableProperty] private short? _signalStrengthDbm;
    [ObservableProperty] private bool _hasFriendlyName;
    [ObservableProperty] private bool _isPairing;

    public string ProtocolBadge => DeviceType switch
    {
        BluetoothProtocolType.Classic => "Classic",
        BluetoothProtocolType.LowEnergy => "BLE",
        BluetoothProtocolType.DualMode => "Dual",
        _ => "BT"
    };

    public string CategoryLabel => Category switch
    {
        BluetoothDeviceCategory.AudioOther => "Audio Device",
        BluetoothDeviceCategory.HealthSensor => "Health Sensor",
        BluetoothDeviceCategory.SerialPort => "Serial / RFCOMM",
        BluetoothDeviceCategory.Unknown => "Bluetooth Device",
        _ => Category.ToString()
    };

    public string SignalLabel => SignalStrengthDbm.HasValue
        ? $"{SignalStrengthDbm.Value} dBm"
        : string.Empty;

    public NearbyDeviceItemViewModel(
        DiscoveredNearbyDevice model,
        Func<NearbyDeviceItemViewModel, Task> pairCallback)
    {
        DeviceId = model.DeviceId;
        _pairCallback = pairCallback;
        Update(model);
    }

    public void Update(DiscoveredNearbyDevice model)
    {
        DisplayName = model.DisplayName;
        BluetoothAddress = string.IsNullOrWhiteSpace(model.BluetoothAddress) ? "Address hidden" : model.BluetoothAddress;
        DeviceType = model.DeviceType;
        Category = model.Category;
        SignalStrengthDbm = model.SignalStrengthDbm;
        HasFriendlyName = model.HasFriendlyName;

        OnPropertyChanged(nameof(ProtocolBadge));
        OnPropertyChanged(nameof(CategoryLabel));
        OnPropertyChanged(nameof(SignalLabel));
    }

    [RelayCommand]
    private async Task PairAsync()
    {
        if (IsPairing) return;
        IsPairing = true;
        try
        {
            await _pairCallback(this);
        }
        finally
        {
            IsPairing = false;
        }
    }
}

public sealed partial class PairDeviceViewModel : ObservableObject, IDisposable
{
    private const int DefaultScanDurationSeconds = 45;

    private readonly IBluetoothPairingService _pairingService;
    private readonly IDeviceMonitoringService _monitoringService;
    private readonly IBluetoothRadioService _radioService;
    private readonly IAppSettingsService _settingsService;
    private readonly Dictionary<string, NearbyDeviceItemViewModel> _discoveredMap = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _scanAutoStopCts;
    private TaskCompletionSource<PairingPromptResponse>? _activePromptTcs;
    private string? _lastPairedDeviceId;
    private string? _lastPairedDeviceName;
    private bool _suppressAutoPinSettingSave;
    private bool _manualScanOwned;
    private bool _disposed;

    public event Action? NavigateToDevicesRequested;

    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private bool _isPairingInProgress;
    [ObservableProperty] private int _scanSecondsRemaining;
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _selectedProtocolFilter = "All Protocols";
    [ObservableProperty] private bool _showUnnamedDevices;
    [ObservableProperty] private bool _autoTryDefaultPin0000 = true;
    [ObservableProperty] private string _statusBanner = string.Empty;
    [ObservableProperty] private bool _isStatusError;
    [ObservableProperty] private bool _showEnableAutoReconnectAction;

    // Interactive pairing ceremony modal state
    [ObservableProperty] private bool _isPairingPromptVisible;
    [ObservableProperty] private string _promptTitle = string.Empty;
    [ObservableProperty] private string _promptMessage = string.Empty;
    [ObservableProperty] private string _promptPinDisplay = string.Empty;
    [ObservableProperty] private string _promptEnteredPin = string.Empty;
    [ObservableProperty] private bool _isPinEntryMode;
    [ObservableProperty] private bool _isDisplayPinOnlyMode;

    public ObservableCollection<NearbyDeviceItemViewModel> FilteredNearbyDevices { get; } = [];

    public IReadOnlyList<string> ProtocolFilterOptions { get; } =
    [
        "All Protocols",
        "Bluetooth Classic",
        "Bluetooth LE"
    ];

    public bool HasNoDiscoveredDevices => FilteredNearbyDevices.Count == 0;
    public int TotalDiscoveredCount => _discoveredMap.Count;

    public string ScanStatusText => IsScanning
        ? $"Scanning for nearby Bluetooth devices... ({ScanSecondsRemaining}s remaining)"
        : TotalDiscoveredCount > 0
            ? $"Scan stopped — {FilteredNearbyDevices.Count} device(s) shown ({TotalDiscoveredCount} total discovered)."
            : "Put your Bluetooth device into pairing mode, then click Start Scanning.";

    public PairDeviceViewModel(
        IBluetoothPairingService pairingService,
        IDeviceMonitoringService monitoringService,
        IBluetoothRadioService radioService,
        IAppSettingsService settingsService)
    {
        _pairingService = pairingService;
        _monitoringService = monitoringService;
        _radioService = radioService;
        _settingsService = settingsService;

        _suppressAutoPinSettingSave = true;
        AutoTryDefaultPin0000 = _settingsService.Current.AutoTryDefaultPairingPin;
        _suppressAutoPinSettingSave = false;

        _pairingService.NearbyDeviceDiscovered += OnNearbyDeviceDiscovered;
        _pairingService.NearbyDeviceUpdated += OnNearbyDeviceUpdated;
        _pairingService.NearbyDeviceRemoved += OnNearbyDeviceRemoved;
        _pairingService.ScanningStateChanged += OnScanningStateChanged;
        _settingsService.SettingsChanged += OnAppSettingsChanged;
    }

    partial void OnAutoTryDefaultPin0000Changed(bool value)
    {
        if (_suppressAutoPinSettingSave)
        {
            return;
        }

        _ = PersistAutoPinSettingAsync(value);
    }

    private async Task PersistAutoPinSettingAsync(bool enabled)
    {
        var updated = _settingsService.Current.Clone();
        if (updated.AutoTryDefaultPairingPin == enabled)
        {
            return;
        }

        updated.AutoTryDefaultPairingPin = enabled;
        await _settingsService.SaveAsync(updated);
    }

    private void OnAppSettingsChanged(object? sender, AppSettings settings)
    {
        DispatchUi(() =>
        {
            _suppressAutoPinSettingSave = true;
            AutoTryDefaultPin0000 = settings.AutoTryDefaultPairingPin;
            _suppressAutoPinSettingSave = false;
        });
    }

    partial void OnSearchQueryChanged(string value) => ApplyFilter();
    partial void OnSelectedProtocolFilterChanged(string value) => ApplyFilter();
    partial void OnShowUnnamedDevicesChanged(bool value) => ApplyFilter();
    partial void OnIsScanningChanged(bool value) => OnPropertyChanged(nameof(ScanStatusText));
    partial void OnScanSecondsRemainingChanged(int value) => OnPropertyChanged(nameof(ScanStatusText));

    [RelayCommand]
    private async Task StartScanAsync()
    {
        if (IsScanning || IsPairingInProgress)
        {
            return;
        }

        var radio = _radioService.CurrentStatus;
        if (!radio.IsAdapterAvailable || !radio.IsEnabled)
        {
            IsStatusError = true;
            ShowEnableAutoReconnectAction = false;
            StatusBanner = !radio.IsAdapterAvailable
                ? "No Bluetooth adapter detected. Connect or enable your Bluetooth adapter first."
                : "Bluetooth radio is turned off. Turn Bluetooth on from the Dashboard before scanning.";
            return;
        }

        IsStatusError = false;
        ShowEnableAutoReconnectAction = false;
        StatusBanner = string.Empty;
        _discoveredMap.Clear();
        ApplyFilter();

        _manualScanOwned = true;
        _monitoringService.NotifyManualScanStateChanged(true);
        await _pairingService.StartNearbyScanAsync();

        if (_pairingService.IsScanning)
        {
            StartAutoStopCountdown();
        }
        else
        {
            _manualScanOwned = false;
            _monitoringService.NotifyManualScanStateChanged(false);
            IsStatusError = true;
            StatusBanner = "Unable to start Bluetooth scan. Check that Bluetooth is enabled and permissions are granted.";
        }
    }

    [RelayCommand]
    public async Task StopScanAsync()
    {
        CancelAutoStopCountdown();
        await _pairingService.StopNearbyScanAsync();
        if (_manualScanOwned)
        {
            _manualScanOwned = false;
            _monitoringService.NotifyManualScanStateChanged(false);
        }
    }

    [RelayCommand]
    private async Task EnableAutoReconnectForLastPairedAsync()
    {
        if (string.IsNullOrWhiteSpace(_lastPairedDeviceId))
        {
            return;
        }

        await _monitoringService.RefreshDevicesAsync();
        await _monitoringService.UpdateDevicePreferencesAsync(
            _lastPairedDeviceId,
            autoReconnectEnabled: true,
            priority: 10,
            localDisplayName: null);

        ShowEnableAutoReconnectAction = false;
        IsStatusError = false;
        StatusBanner = $"Auto-Reconnect enabled (High Priority) for '{_lastPairedDeviceName ?? _lastPairedDeviceId}'!";
    }

    [RelayCommand]
    private void GoToPairedDevices() => NavigateToDevicesRequested?.Invoke();

    [RelayCommand]
    private void FillQuickPin(string pin)
    {
        PromptEnteredPin = pin;
    }

    [RelayCommand]
    private void AcceptPairingPrompt()
    {
        var entered = IsPinEntryMode ? PromptEnteredPin : null;
        ClosePrompt(new PairingPromptResponse(Accepted: true, EnteredPin: entered));
    }

    [RelayCommand]
    private void CancelPairingPrompt()
    {
        ClosePrompt(new PairingPromptResponse(Accepted: false));
    }

    private async Task PairSelectedDeviceAsync(NearbyDeviceItemViewModel item)
    {
        if (IsPairingInProgress)
        {
            return;
        }

        IsPairingInProgress = true;
        IsStatusError = false;
        ShowEnableAutoReconnectAction = false;
        StatusBanner = $"Pairing with '{item.DisplayName}'... Follow any prompts on your device.";
        CancelAutoStopCountdown();

        try
        {
            var options = new PairingOptions
            {
                AutoTryDefaultPin0000 = AutoTryDefaultPin0000,
                DefaultPin = "0000",
                DeviceCategory = item.Category
            };

            var outcome = await _pairingService.PairDeviceAsync(item.DeviceId, ShowInteractivePromptAsync, options);

            // Close any DisplayPin prompt once PairAsync completes
            DispatchUi(() =>
            {
                if (IsPairingPromptVisible)
                {
                    IsPairingPromptVisible = false;
                }
            });

            if (outcome.IsSuccess)
            {
                _lastPairedDeviceId = item.DeviceId;
                _lastPairedDeviceName = item.DisplayName;
                IsStatusError = false;
                StatusBanner = outcome.Message;
                ShowEnableAutoReconnectAction = true;

                // Refresh paired devices list immediately so the newly paired device appears everywhere
                await _monitoringService.RefreshDevicesAsync();
            }
            else
            {
                IsStatusError = true;
                ShowEnableAutoReconnectAction = false;
                StatusBanner = outcome.Message;
            }
        }
        finally
        {
            IsPairingInProgress = false;
        }
    }

    private Task<PairingPromptResponse> ShowInteractivePromptAsync(PairingPromptRequest request)
    {
        var tcs = new TaskCompletionSource<PairingPromptResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        DispatchUi(() =>
        {
            _activePromptTcs?.TrySetResult(new PairingPromptResponse(false));
            _activePromptTcs = tcs;

            PromptTitle = request.CeremonyKind switch
            {
                PairingCeremonyKind.ConfirmPinMatch => "Confirm Pairing PIN",
                PairingCeremonyKind.DisplayPin => "Enter PIN on Device",
                PairingCeremonyKind.ProvidePin => "Enter Pairing PIN",
                _ => "Confirm Pairing"
            };
            PromptMessage = request.Message;
            PromptPinDisplay = request.Pin ?? string.Empty;
            PromptEnteredPin = string.Empty;
            IsPinEntryMode = request.CeremonyKind == PairingCeremonyKind.ProvidePin;
            IsDisplayPinOnlyMode = request.CeremonyKind == PairingCeremonyKind.DisplayPin;
            IsPairingPromptVisible = true;
        });

        return tcs.Task;
    }

    private void ClosePrompt(PairingPromptResponse response)
    {
        IsPairingPromptVisible = false;
        var tcs = _activePromptTcs;
        _activePromptTcs = null;
        tcs?.TrySetResult(response);
    }

    private void StartAutoStopCountdown()
    {
        CancelAutoStopCountdown();
        _scanAutoStopCts = new CancellationTokenSource();
        var token = _scanAutoStopCts.Token;

        ScanSecondsRemaining = DefaultScanDurationSeconds;

        _ = Task.Run(async () =>
        {
            try
            {
                for (int remaining = DefaultScanDurationSeconds; remaining > 0; remaining--)
                {
                    DispatchUi(() => ScanSecondsRemaining = remaining);
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                }

                await _pairingService.StopNearbyScanAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopped manually or pairing started
            }
        }, CancellationToken.None);
    }

    private void CancelAutoStopCountdown()
    {
        var cts = _scanAutoStopCts;
        _scanAutoStopCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private void OnNearbyDeviceDiscovered(object? sender, DiscoveredNearbyDevice device)
    {
        if (!_manualScanOwned) return;
        DispatchUi(() =>
        {
            if (_discoveredMap.TryGetValue(device.DeviceId, out var existing))
            {
                existing.Update(device);
            }
            else
            {
                _discoveredMap[device.DeviceId] = new NearbyDeviceItemViewModel(device, PairSelectedDeviceAsync);
            }
            ApplyFilter();
        });
    }

    private void OnNearbyDeviceUpdated(object? sender, DiscoveredNearbyDevice device)
    {
        if (!_manualScanOwned) return;
        DispatchUi(() =>
        {
            if (_discoveredMap.TryGetValue(device.DeviceId, out var existing))
            {
                existing.Update(device);
            }
            else
            {
                _discoveredMap[device.DeviceId] = new NearbyDeviceItemViewModel(device, PairSelectedDeviceAsync);
            }
            ApplyFilter();
        });
    }

    private void OnNearbyDeviceRemoved(object? sender, string deviceId)
    {
        if (!_manualScanOwned) return;
        DispatchUi(() =>
        {
            if (_discoveredMap.Remove(deviceId))
            {
                ApplyFilter();
            }
        });
    }

    private void OnScanningStateChanged(object? sender, bool scanning)
    {
        if (!_manualScanOwned && !IsScanning) return;
        DispatchUi(() =>
        {
            IsScanning = scanning;
            if (!scanning)
            {
                CancelAutoStopCountdown();
                if (_manualScanOwned)
                {
                    _manualScanOwned = false;
                    _monitoringService.NotifyManualScanStateChanged(false);
                }
            }
            OnPropertyChanged(nameof(ScanStatusText));
        });
    }

    private void ApplyFilter()
    {
        IEnumerable<NearbyDeviceItemViewModel> query = _discoveredMap.Values;

        if (!ShowUnnamedDevices)
        {
            query = query.Where(d => d.HasFriendlyName);
        }

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            var term = SearchQuery.Trim();
            query = query.Where(d =>
                d.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || d.BluetoothAddress.Contains(term, StringComparison.OrdinalIgnoreCase)
                || d.CategoryLabel.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        query = SelectedProtocolFilter switch
        {
            "Bluetooth Classic" => query.Where(d => d.DeviceType is BluetoothProtocolType.Classic or BluetoothProtocolType.DualMode),
            "Bluetooth LE" => query.Where(d => d.DeviceType is BluetoothProtocolType.LowEnergy or BluetoothProtocolType.DualMode),
            _ => query
        };

        var ordered = query
            .OrderByDescending(d => d.HasFriendlyName)
            .ThenByDescending(d => d.SignalStrengthDbm ?? short.MinValue)
            .ThenBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        FilteredNearbyDevices.Clear();
        foreach (var item in ordered)
        {
            FilteredNearbyDevices.Add(item);
        }

        OnPropertyChanged(nameof(HasNoDiscoveredDevices));
        OnPropertyChanged(nameof(TotalDiscoveredCount));
        OnPropertyChanged(nameof(ScanStatusText));
    }

    private static void DispatchUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            action();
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
        if (_disposed) return;
        _disposed = true;

        CancelAutoStopCountdown();
        _activePromptTcs?.TrySetResult(new PairingPromptResponse(false));

        _pairingService.NearbyDeviceDiscovered -= OnNearbyDeviceDiscovered;
        _pairingService.NearbyDeviceUpdated -= OnNearbyDeviceUpdated;
        _pairingService.NearbyDeviceRemoved -= OnNearbyDeviceRemoved;
        _pairingService.ScanningStateChanged -= OnScanningStateChanged;
        _settingsService.SettingsChanged -= OnAppSettingsChanged;
    }
}
