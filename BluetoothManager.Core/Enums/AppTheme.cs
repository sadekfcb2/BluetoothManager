namespace BluetoothManager.Core.Enums;

/// <summary>
/// UI color theme preference.
/// </summary>
public enum AppTheme
{
    Dark = 0,
    Light = 1
}

/// <summary>
/// Live reconnection engine tracking state for a single device.
/// </summary>
public enum ReconnectTrackingState
{
    Idle = 0,
    Queued = 1,
    Connecting = 2,
    Verifying = 3,
    BackoffWaiting = 4,
    Connected = 5,
    MaxRetriesReached = 6,
    Unsupported = 7,
    SuppressedByManualDisconnect = 8,
    Disabled = 9
}

/// <summary>
/// Windows power transition notifications.
/// </summary>
public enum SystemPowerMode
{
    Suspend = 0,
    Resume = 1,
    Shutdown = 2
}
