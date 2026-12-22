using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Events;
using BluetoothManager.Core.Models;

namespace BluetoothManager.Core.Interfaces;

/// <summary>
/// Core automatic Bluetooth reconnection engine.
/// Handles priority ordering, deduplication, exponential backoff, verification, and lifecycle cancellation.
/// </summary>
public interface IAutoReconnectEngine : IAsyncDisposable
{
    event EventHandler<ReconnectionStatusEventArgs>? ReconnectionStatusChanged;
    event EventHandler<ConnectionHistoryEntry>? ActivityRecorded;

    bool IsRunning { get; }
    bool IsGloballyEnabled { get; }
    int ActiveWaitingCount { get; }

    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Synchronizes engine state with the latest known device snapshot.
    /// Evaluates whether reconnection should be scheduled, cancelled, or marked connected.
    /// </summary>
    void NotifyDeviceObserved(BluetoothDeviceInfo device, bool availabilityJustTurnedOn = false);

    /// <summary>
    /// Removes or cancels active reconnection work for a device.
    /// </summary>
    void NotifyDeviceRemoved(string deviceId);

    /// <summary>
    /// Responds to Bluetooth radio power changes (cancels retries when radio turns off; triggers scan/re-evaluation when on).
    /// </summary>
    void NotifyRadioStateChanged(RadioStatusInfo radioStatus);

    /// <summary>
    /// Handles Windows sleep/resume/shutdown transitions.
    /// </summary>
    void NotifySystemPowerChanged(SystemPowerMode powerMode);

    /// <summary>
    /// Updates retry policy and global auto-reconnect preference at runtime.
    /// </summary>
    void ApplySettings(AppSettings settings);

    /// <summary>
    /// Triggers an immediate manual connection request (bypasses manual-disconnect suppression and resets retries).
    /// </summary>
    Task<ConnectionAttemptOutcome> ManualConnectAsync(
        BluetoothDeviceInfo device,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Triggers a manual disconnect request and suppresses immediate auto-reconnect until the device returns.
    /// </summary>
    Task<ConnectionAttemptOutcome> ManualDisconnectAsync(
        BluetoothDeviceInfo device,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Forces re-evaluation of all eligible disconnected devices in priority order.
    /// </summary>
    void TriggerEvaluationPass();

    /// <summary>
    /// Returns the live reconnect tracking state for a device.
    /// </summary>
    (ReconnectTrackingState State, int Attempt, int MaxAttempts, DateTimeOffset? NextRetryAt, string? LastError) GetDeviceTrackingState(string deviceId);
}
