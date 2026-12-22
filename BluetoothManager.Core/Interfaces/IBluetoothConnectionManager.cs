using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Models;

namespace BluetoothManager.Core.Interfaces;

/// <summary>
/// Strategy implementing a specific documented Windows Bluetooth connection mechanism.
/// </summary>
public interface IConnectionStrategy : IAsyncDisposable
{
    ConnectionMechanismType Mechanism { get; }

    /// <summary>
    /// Higher value = higher selection precedence when multiple strategies can handle a device.
    /// </summary>
    int PreferenceOrder { get; }

    bool CanHandle(BluetoothDeviceInfo device);

    Task<ConnectionAttemptOutcome> ConnectAsync(
        BluetoothDeviceInfo device,
        TimeSpan timeout,
        CancellationToken cancellationToken);

    Task<ConnectionAttemptOutcome> DisconnectAsync(
        BluetoothDeviceInfo device,
        TimeSpan timeout,
        CancellationToken cancellationToken);

    /// <summary>
    /// Independently queries Windows APIs to verify whether the device is currently connected.
    /// </summary>
    Task<ConnectionState> QueryConnectionStateAsync(
        BluetoothDeviceInfo device,
        CancellationToken cancellationToken);
}

/// <summary>
/// Coordinates category-specific Windows connection strategies and verifies actual connection states.
/// </summary>
public interface IBluetoothConnectionManager : IAsyncDisposable
{
    (ConnectionSupportLevel SupportLevel, ConnectionMechanismType PreferredMechanism, string Details) EvaluateSupport(
        BluetoothDeviceInfo device);

    Task<ConnectionAttemptOutcome> ConnectAsync(
        BluetoothDeviceInfo device,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    Task<ConnectionAttemptOutcome> DisconnectAsync(
        BluetoothDeviceInfo device,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    Task<ConnectionState> VerifyConnectionStateAsync(
        BluetoothDeviceInfo device,
        CancellationToken cancellationToken = default);
}
