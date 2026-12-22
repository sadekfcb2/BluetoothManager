using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BluetoothManager.App.ViewModels;

public sealed partial class DeviceCardViewModel : ObservableObject
{
    private readonly Func<DeviceCardViewModel, Task> _connectCallback;
    private readonly Func<DeviceCardViewModel, Task> _disconnectCallback;
    private readonly Func<DeviceCardViewModel, bool, Task> _toggleAutoReconnectCallback;
    private readonly Action<DeviceCardViewModel> _inspectCallback;
    private readonly Action<DeviceCardViewModel> _renameCallback;
    private readonly Action<DeviceCardViewModel> _deleteCallback;

    private bool _suppressAutoToggleCallback;

    public string DeviceId { get; }

    [ObservableProperty] private string _displayName = string.Empty;
    [ObservableProperty] private string _originalDeviceName = string.Empty;
    [ObservableProperty] private string? _localDisplayName;
    [ObservableProperty] private string _bluetoothAddress = "Unavailable";
    [ObservableProperty] private BluetoothProtocolType _deviceType;
    [ObservableProperty] private BluetoothDeviceCategory _category;
    [ObservableProperty] private ConnectionState _connectionState;
    [ObservableProperty] private bool _isPaired;
    [ObservableProperty] private bool _isAvailable;
    [ObservableProperty] private bool _autoReconnectEnabled;
    [ObservableProperty] private bool _autoRePairOnDisconnect;
    [ObservableProperty] private int _priority = 50;
    [ObservableProperty] private DateTimeOffset _firstSeen;
    [ObservableProperty] private DateTimeOffset _lastSeen;
    [ObservableProperty] private DateTimeOffset? _lastConnected;
    [ObservableProperty] private ConnectionSupportLevel _supportLevel;
    [ObservableProperty] private string _supportDetails = string.Empty;
    [ObservableProperty] private ConnectionMechanismType _preferredMechanism;
    [ObservableProperty] private ReconnectTrackingState _reconnectState;
    [ObservableProperty] private int _currentRetryAttempt;
    [ObservableProperty] private int _maxRetryAttempts;
    [ObservableProperty] private DateTimeOffset? _nextRetryAt;
    [ObservableProperty] private string? _lastError;
    [ObservableProperty] private short? _signalStrengthDbm;
    [ObservableProperty] private int? _batteryLevelPercent;
    [ObservableProperty] private bool? _isBatteryCharging;
    [ObservableProperty] private BatteryReadingSource _batterySource;
    [ObservableProperty] private string? _batterySourceDetails;
    [ObservableProperty] private DateTimeOffset? _batteryUpdatedAt;
    [ObservableProperty] private bool _isBusy;

    public bool HasBatteryLevel => BatteryLevelPercent.HasValue;

    public string BatteryLabel => BatteryLevelPercent.HasValue
        ? (IsBatteryCharging == true ? $"{BatteryLevelPercent.Value}% ⚡" : $"{BatteryLevelPercent.Value}%")
        : string.Empty;

    public string BatteryGlyph
    {
        get
        {
            if (!BatteryLevelPercent.HasValue) return "\uE83F";
            var pct = BatteryLevelPercent.Value;
            if (IsBatteryCharging == true)
            {
                return pct switch
                {
                    <= 14 => "\uE85A",
                    <= 24 => "\uE85B",
                    <= 34 => "\uE85C",
                    <= 44 => "\uE85D",
                    <= 54 => "\uE85E",
                    <= 64 => "\uE85F",
                    <= 74 => "\uE860",
                    <= 84 => "\uE861",
                    <= 94 => "\uE862",
                    _ => "\uEA93"
                };
            }

            return pct switch
            {
                <= 9 => "\uE850",
                <= 19 => "\uE851",
                <= 29 => "\uE852",
                <= 39 => "\uE853",
                <= 49 => "\uE854",
                <= 59 => "\uE855",
                <= 69 => "\uE856",
                <= 79 => "\uE857",
                <= 89 => "\uE858",
                <= 99 => "\uE859",
                _ => "\uE83F"
            };
        }
    }

    public string BatteryTooltip => BatteryLevelPercent.HasValue
        ? $"Battery: {BatteryLevelPercent.Value}%{(IsBatteryCharging == true ? " (Charging)" : string.Empty)} — {BatterySourceDetails ?? BatterySource.ToString()}"
        : string.Empty;

    public string BatteryDetailText => BatteryLevelPercent.HasValue
        ? $"{BatteryLevelPercent.Value}%{(IsBatteryCharging == true ? " (Charging)" : string.Empty)} • {BatterySourceDetails ?? BatterySource.ToString()}"
        : IsConnected
            ? "Not reported by device"
            : "Connect device to read";

    public bool IsConnected => ConnectionState == ConnectionState.Connected;
    public bool IsConnecting => ConnectionState == ConnectionState.Connecting || ReconnectState == ReconnectTrackingState.Connecting;
    public bool CanProgrammaticallyConnect => SupportLevel != ConnectionSupportLevel.OsManagedOrPeripheralInitiated;
    public bool CanProgrammaticallyDisconnect => SupportLevel == ConnectionSupportLevel.FullProgrammatic
                                                 || DeviceType is BluetoothProtocolType.Classic or BluetoothProtocolType.DualMode
                                                 || PreferredMechanism is ConnectionMechanismType.WinRtBleGattSession or ConnectionMechanismType.WinRtClassicRfcomm;

    public bool HasCustomAlias => !string.IsNullOrWhiteSpace(LocalDisplayName);

    public string CardSubtitle => HasCustomAlias
        ? $"{OriginalDeviceName} • {BluetoothAddress}"
        : $"{CategoryLabel} • {ProtocolBadge} • {BluetoothAddress}";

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

    public string ConnectionStatusLabel => ConnectionState switch
    {
        ConnectionState.Connected => "Connected",
        ConnectionState.Connecting => "Connecting...",
        ConnectionState.Disconnecting => "Disconnecting...",
        ConnectionState.Unavailable => "Offline",
        _ => IsAvailable ? "Available" : "Disconnected"
    };

    public string PriorityLabel => Priority switch
    {
        <= 10 => $"P{Priority} • High",
        <= 50 => $"P{Priority} • Normal",
        _ => $"P{Priority} • Low"
    };

    public string SupportBadge => AutoRePairOnDisconnect
        ? "Auto Unpair & Re-Pair"
        : SupportLevel switch
        {
            ConnectionSupportLevel.FullProgrammatic => "Full Auto-Connect",
            ConnectionSupportLevel.ConnectOnlyOrPartial => "Auto-Connect",
            ConnectionSupportLevel.OsManagedOrPeripheralInitiated => "Monitor Only (OS HID)",
            _ => "Evaluating"
        };

    public string MechanismLabel => PreferredMechanism switch
    {
        ConnectionMechanismType.CoreAudioBtKsProperty => "Windows Core Audio (KSPROPSETID_BtAudio)",
        ConnectionMechanismType.WinRtAudioPlaybackConnection => "WinRT AudioPlaybackConnection (A2DP Sink)",
        ConnectionMechanismType.WinRtBleGattSession => "WinRT BLE GattSession (MaintainConnection)",
        ConnectionMechanismType.WinRtClassicRfcomm => "WinRT Classic RFCOMM / SPP",
        ConnectionMechanismType.Unsupported => "Peripheral-initiated / Windows OS managed",
        _ => "None"
    };

    public string ReconnectStatusSummary =>
        AutoRePairOnDisconnect && !IsConnected
            ? "Auto Re-Pair active: press Pairing Mode (e.g. SHARE + PS) — stops scanning once paired."
            : ReconnectState switch
            {
                ReconnectTrackingState.Queued => "Queued for automatic reconnection...",
                ReconnectTrackingState.Connecting => CurrentRetryAttempt > 1
                    ? $"Connecting (Retry {CurrentRetryAttempt - 1}/{MaxRetryAttempts})..."
                    : "Connecting...",
                ReconnectTrackingState.Verifying => "Verifying connection state...",
                ReconnectTrackingState.BackoffWaiting => NextRetryAt.HasValue
                    ? $"Retry {CurrentRetryAttempt}/{MaxRetryAttempts} scheduled at {NextRetryAt.Value.ToLocalTime():HH:mm:ss}"
                    : $"Waiting before retry {CurrentRetryAttempt}/{MaxRetryAttempts}...",
                ReconnectTrackingState.MaxRetriesReached => $"Retry limit reached ({MaxRetryAttempts}). Will retry when device returns.",
                ReconnectTrackingState.Unsupported => "Host-initiated reconnect unsupported for this profile; monitoring live state.",
                ReconnectTrackingState.SuppressedByManualDisconnect => "Paused after manual disconnect.",
                _ => string.Empty
            };

    public DeviceCardViewModel(
        BluetoothDeviceInfo model,
        Func<DeviceCardViewModel, Task> connectCallback,
        Func<DeviceCardViewModel, Task> disconnectCallback,
        Func<DeviceCardViewModel, bool, Task> toggleAutoReconnectCallback,
        Action<DeviceCardViewModel> inspectCallback,
        Action<DeviceCardViewModel> renameCallback,
        Action<DeviceCardViewModel> deleteCallback)
    {
        DeviceId = model.DeviceId;
        _connectCallback = connectCallback;
        _disconnectCallback = disconnectCallback;
        _toggleAutoReconnectCallback = toggleAutoReconnectCallback;
        _inspectCallback = inspectCallback;
        _renameCallback = renameCallback;
        _deleteCallback = deleteCallback;
        UpdateFromModel(model);
    }

    public void UpdateFromModel(BluetoothDeviceInfo model)
    {
        _suppressAutoToggleCallback = true;
        try
        {
            DisplayName = model.EffectiveDisplayName;
            OriginalDeviceName = model.DeviceName;
            LocalDisplayName = model.LocalDisplayName;
            BluetoothAddress = string.IsNullOrWhiteSpace(model.BluetoothAddress) ? "Not exposed" : model.BluetoothAddress;
            DeviceType = model.DeviceType;
            Category = model.Category;
            ConnectionState = model.ConnectionState;
            IsPaired = model.IsPaired;
            IsAvailable = model.IsAvailable;
            AutoReconnectEnabled = model.AutoReconnectEnabled;
            AutoRePairOnDisconnect = model.AutoRePairOnDisconnect;
            Priority = model.Priority;
            FirstSeen = model.FirstSeen;
            LastSeen = model.LastSeen;
            LastConnected = model.LastConnected;
            SupportLevel = model.SupportLevel;
            SupportDetails = model.SupportDetails ?? string.Empty;
            PreferredMechanism = model.PreferredMechanism;
            ReconnectState = model.ReconnectState;
            CurrentRetryAttempt = model.CurrentRetryAttempt;
            MaxRetryAttempts = model.MaxRetryAttempts;
            NextRetryAt = model.NextRetryAt;
            LastError = model.LastError;
            SignalStrengthDbm = model.SignalStrengthDbm;
            BatteryLevelPercent = model.BatteryLevelPercent;
            IsBatteryCharging = model.IsBatteryCharging;
            BatterySource = model.BatterySource;
            BatterySourceDetails = model.BatterySourceDetails;
            BatteryUpdatedAt = model.BatteryUpdatedAt;
        }
        finally
        {
            _suppressAutoToggleCallback = false;
        }

        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(IsConnecting));
        OnPropertyChanged(nameof(CanProgrammaticallyConnect));
        OnPropertyChanged(nameof(CanProgrammaticallyDisconnect));
        OnPropertyChanged(nameof(HasCustomAlias));
        OnPropertyChanged(nameof(HasBatteryLevel));
        OnPropertyChanged(nameof(BatteryLabel));
        OnPropertyChanged(nameof(BatteryGlyph));
        OnPropertyChanged(nameof(BatteryTooltip));
        OnPropertyChanged(nameof(BatteryDetailText));
        OnPropertyChanged(nameof(CardSubtitle));
        OnPropertyChanged(nameof(ProtocolBadge));
        OnPropertyChanged(nameof(CategoryLabel));
        OnPropertyChanged(nameof(ConnectionStatusLabel));
        OnPropertyChanged(nameof(PriorityLabel));
        OnPropertyChanged(nameof(SupportBadge));
        OnPropertyChanged(nameof(MechanismLabel));
        OnPropertyChanged(nameof(ReconnectStatusSummary));
    }

    partial void OnAutoReconnectEnabledChanged(bool value)
    {
        if (_suppressAutoToggleCallback)
        {
            return;
        }

        _ = _toggleAutoReconnectCallback(this, value);
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            await _connectCallback(this);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            await _disconnectCallback(this);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Inspect() => _inspectCallback(this);

    [RelayCommand]
    private void RequestRename() => _renameCallback(this);

    [RelayCommand]
    private void RequestDelete() => _deleteCallback(this);
}
