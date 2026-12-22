using BluetoothManager.Core.Enums;

namespace BluetoothManager.Core.Models;

/// <summary>
/// Persisted and live representation of a Bluetooth device managed by the application.
/// Never stores Bluetooth pairing keys or sensitive system credentials.
/// </summary>
public sealed class BluetoothDeviceInfo
{
    public required string DeviceId { get; init; }
    public string DeviceName { get; set; } = string.Empty;
    public string? LocalDisplayName { get; set; }
    public BluetoothProtocolType DeviceType { get; set; } = BluetoothProtocolType.Unknown;
    public BluetoothDeviceCategory Category { get; set; } = BluetoothDeviceCategory.Unknown;

    /// <summary>
    /// Normalized MAC address (e.g. "AA:BB:CC:DD:EE:FF") when exposed by Windows.
    /// </summary>
    public string? BluetoothAddress { get; set; }

    /// <summary>
    /// Raw 48-bit Bluetooth address when available.
    /// </summary>
    public ulong RawBluetoothAddress { get; set; }

    /// <summary>
    /// Windows ContainerId linking Bluetooth device instances with Core Audio endpoints.
    /// </summary>
    public Guid? ContainerId { get; set; }

    public bool AutoReconnectEnabled { get; set; }

    /// <summary>
    /// Explicit per-device opt-in workaround for legacy Bluetooth 2.0 link-key mismatches (e.g., DualShock 4 on BCM2045):
    /// automatically unpairs on disconnect and automatically re-pairs by exact MAC address when placed in pairing mode,
    /// stopping discovery scanning immediately once paired.
    /// </summary>
    public bool AutoRePairOnDisconnect { get; set; }

    /// <summary>
    /// Connection priority where lower numbers represent higher priority (1 = Highest, default = 50).
    /// </summary>
    public int Priority { get; set; } = 50;

    public DateTimeOffset FirstSeen { get; set; }
    public DateTimeOffset LastSeen { get; set; }
    public DateTimeOffset? LastConnected { get; set; }

    // Live runtime state (not persisted as stale status)
    public bool IsPaired { get; set; }
    public bool IsAvailable { get; set; }
    public bool IsConnectable { get; set; }
    public ConnectionState ConnectionState { get; set; } = ConnectionState.Disconnected;
    public ConnectionSupportLevel SupportLevel { get; set; } = ConnectionSupportLevel.Unknown;
    public string? SupportDetails { get; set; }
    public ConnectionMechanismType PreferredMechanism { get; set; } = ConnectionMechanismType.None;
    public bool HasAudioEndpoint { get; set; }
    public bool HasAudioPlaybackSink { get; set; }
    public short? SignalStrengthDbm { get; set; }

    // Live battery telemetry (never persisted as stale state; null when unsupported or offline)
    public int? BatteryLevelPercent { get; set; }
    public bool? IsBatteryCharging { get; set; }
    public BatteryReadingSource BatterySource { get; set; } = BatteryReadingSource.None;
    public string? BatterySourceDetails { get; set; }
    public DateTimeOffset? BatteryUpdatedAt { get; set; }

    // Reconnection engine live status
    public ReconnectTrackingState ReconnectState { get; set; } = ReconnectTrackingState.Idle;
    public int CurrentRetryAttempt { get; set; }
    public int MaxRetryAttempts { get; set; }
    public DateTimeOffset? NextRetryAt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }

    /// <summary>
    /// Effective display name honoring local application rename without altering OS pairing name.
    /// </summary>
    public string EffectiveDisplayName =>
        !string.IsNullOrWhiteSpace(LocalDisplayName)
            ? LocalDisplayName.Trim()
            : !string.IsNullOrWhiteSpace(DeviceName)
                ? DeviceName.Trim()
                : BluetoothAddress ?? DeviceId;

    public BluetoothDeviceInfo Clone() => new()
    {
        DeviceId = DeviceId,
        DeviceName = DeviceName,
        LocalDisplayName = LocalDisplayName,
        DeviceType = DeviceType,
        Category = Category,
        BluetoothAddress = BluetoothAddress,
        RawBluetoothAddress = RawBluetoothAddress,
        ContainerId = ContainerId,
        AutoReconnectEnabled = AutoReconnectEnabled,
        AutoRePairOnDisconnect = AutoRePairOnDisconnect,
        Priority = Priority,
        FirstSeen = FirstSeen,
        LastSeen = LastSeen,
        LastConnected = LastConnected,
        IsPaired = IsPaired,
        IsAvailable = IsAvailable,
        IsConnectable = IsConnectable,
        ConnectionState = ConnectionState,
        SupportLevel = SupportLevel,
        SupportDetails = SupportDetails,
        PreferredMechanism = PreferredMechanism,
        HasAudioEndpoint = HasAudioEndpoint,
        HasAudioPlaybackSink = HasAudioPlaybackSink,
        SignalStrengthDbm = SignalStrengthDbm,
        BatteryLevelPercent = BatteryLevelPercent,
        IsBatteryCharging = IsBatteryCharging,
        BatterySource = BatterySource,
        BatterySourceDetails = BatterySourceDetails,
        BatteryUpdatedAt = BatteryUpdatedAt,
        ReconnectState = ReconnectState,
        CurrentRetryAttempt = CurrentRetryAttempt,
        MaxRetryAttempts = MaxRetryAttempts,
        NextRetryAt = NextRetryAt,
        LastError = LastError,
        LastAttemptAt = LastAttemptAt
    };
}
