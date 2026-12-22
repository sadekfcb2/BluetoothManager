using BluetoothManager.Core.Enums;

namespace BluetoothManager.Core.Models;

/// <summary>
/// Verified result of a Bluetooth connection or disconnection request.
/// </summary>
public sealed record ConnectionAttemptOutcome
{
    public required ConnectionAttemptResult Result { get; init; }
    public required ConnectionMechanismType MechanismUsed { get; init; }

    /// <summary>
    /// True ONLY when the actual post-attempt Windows connection state was independently verified.
    /// </summary>
    public bool IsVerifiedConnected { get; init; }

    /// <summary>
    /// True ONLY when the actual post-attempt Windows state was verified as disconnected.
    /// </summary>
    public bool IsVerifiedDisconnected { get; init; }

    public string Message { get; init; } = string.Empty;
    public string? ErrorDetails { get; init; }
    public TimeSpan Duration { get; init; }

    public bool IsSuccess =>
        Result is ConnectionAttemptResult.Success or ConnectionAttemptResult.AlreadyConnected
        && IsVerifiedConnected;

    public bool IsDisconnectSuccess =>
        Result is ConnectionAttemptResult.Success or ConnectionAttemptResult.AlreadyDisconnected
        && IsVerifiedDisconnected;

    public bool IsRetryable => Result is
        ConnectionAttemptResult.TimedOut or
        ConnectionAttemptResult.DeviceUnreachable or
        ConnectionAttemptResult.VerificationFailed or
        ConnectionAttemptResult.Failed;

    public static ConnectionAttemptOutcome Connected(
        ConnectionMechanismType mechanism,
        string message,
        TimeSpan duration,
        bool alreadyConnected = false) => new()
    {
        Result = alreadyConnected ? ConnectionAttemptResult.AlreadyConnected : ConnectionAttemptResult.Success,
        MechanismUsed = mechanism,
        IsVerifiedConnected = true,
        Message = message,
        Duration = duration
    };

    public static ConnectionAttemptOutcome Disconnected(
        ConnectionMechanismType mechanism,
        string message,
        TimeSpan duration,
        bool alreadyDisconnected = false) => new()
    {
        Result = alreadyDisconnected ? ConnectionAttemptResult.AlreadyDisconnected : ConnectionAttemptResult.Success,
        MechanismUsed = mechanism,
        IsVerifiedDisconnected = true,
        Message = message,
        Duration = duration
    };

    public static ConnectionAttemptOutcome Failure(
        ConnectionAttemptResult result,
        ConnectionMechanismType mechanism,
        string message,
        string? errorDetails = null,
        TimeSpan duration = default) => new()
    {
        Result = result,
        MechanismUsed = mechanism,
        IsVerifiedConnected = false,
        IsVerifiedDisconnected = false,
        Message = message,
        ErrorDetails = errorDetails,
        Duration = duration
    };
}
