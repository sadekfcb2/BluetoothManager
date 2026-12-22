namespace BluetoothManager.Core.Enums;

/// <summary>
/// Type of lifecycle or connection event stored in ConnectionHistory.
/// </summary>
public enum ConnectionEventType
{
    DeviceDiscovered = 0,
    DeviceAvailable = 1,
    DeviceUnavailable = 2,
    AutoReconnectScheduled = 3,
    ConnectionAttempt = 4,
    Connected = 5,
    Disconnected = 6,
    UnexpectedDisconnection = 7,
    RetryAttempt = 8,
    RetryExhausted = 9,
    ManualConnectRequested = 10,
    ManualDisconnectRequested = 11,
    UnsupportedMechanism = 12,
    RadioStateChanged = 13,
    SystemPowerEvent = 14,
    DeviceUnpaired = 15,
    AutoUnpairedForRePair = 16,
    AutoRePaired = 17
}
