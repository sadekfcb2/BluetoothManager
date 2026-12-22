namespace BluetoothManager.Core.Enums;

/// <summary>
/// Outcome of a programmatic connection or disconnection attempt.
/// </summary>
public enum ConnectionAttemptResult
{
    Success = 0,
    AlreadyConnected = 1,
    AlreadyDisconnected = 2,
    TimedOut = 3,
    DeviceUnreachable = 4,
    RadioUnavailable = 5,
    PermissionDenied = 6,
    UnsupportedMechanism = 7,
    VerificationFailed = 8,
    Cancelled = 9,
    Failed = 10
}
