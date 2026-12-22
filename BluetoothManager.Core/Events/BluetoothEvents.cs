using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Models;

namespace BluetoothManager.Core.Events;

public sealed class DeviceDiscoveredEventArgs(BluetoothDeviceInfo device, bool isUpdate = false) : EventArgs
{
    public BluetoothDeviceInfo Device { get; } = device;
    public bool IsUpdate { get; } = isUpdate;
}

public sealed class DeviceRemovedEventArgs(string deviceId) : EventArgs
{
    public string DeviceId { get; } = deviceId;
}

public sealed class DeviceAvailabilityChangedEventArgs(string deviceId, bool isAvailable, short? rssi = null) : EventArgs
{
    public string DeviceId { get; } = deviceId;
    public bool IsAvailable { get; } = isAvailable;
    public short? SignalStrengthDbm { get; } = rssi;
}

public sealed class DeviceStateChangedEventArgs(
    BluetoothDeviceInfo device,
    ConnectionState previousState,
    ConnectionState newState) : EventArgs
{
    public BluetoothDeviceInfo Device { get; } = device;
    public ConnectionState PreviousState { get; } = previousState;
    public ConnectionState NewState { get; } = newState;
}

public sealed class RadioStateChangedEventArgs(RadioStatusInfo previousStatus, RadioStatusInfo currentStatus) : EventArgs
{
    public RadioStatusInfo PreviousStatus { get; } = previousStatus;
    public RadioStatusInfo CurrentStatus { get; } = currentStatus;
}

public sealed class ReconnectionStatusEventArgs(
    string deviceId,
    string deviceDisplayName,
    ReconnectTrackingState state,
    int attempt,
    int maxAttempts,
    DateTimeOffset? nextRetryAt,
    string? message) : EventArgs
{
    public string DeviceId { get; } = deviceId;
    public string DeviceDisplayName { get; } = deviceDisplayName;
    public ReconnectTrackingState State { get; } = state;
    public int Attempt { get; } = attempt;
    public int MaxAttempts { get; } = maxAttempts;
    public DateTimeOffset? NextRetryAt { get; } = nextRetryAt;
    public string? Message { get; } = message;
}

public sealed class AudioEndpointStateChangedEventArgs(AudioEndpointInfo endpoint) : EventArgs
{
    public AudioEndpointInfo Endpoint { get; } = endpoint;
}

public sealed class SystemPowerEventArgs(SystemPowerMode mode) : EventArgs
{
    public SystemPowerMode Mode { get; } = mode;
}
