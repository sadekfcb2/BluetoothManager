using BluetoothManager.Core.Events;
using BluetoothManager.Core.Models;

namespace BluetoothManager.Core.Interfaces;

/// <summary>
/// High-level orchestrator combining Bluetooth discovery, Core Audio endpoint monitoring,
/// persistence, power events, and the AutoReconnectEngine.
/// </summary>
public interface IDeviceMonitoringService : IAsyncDisposable
{
    event EventHandler<DeviceDiscoveredEventArgs>? DeviceAddedOrUpdated;
    event EventHandler<DeviceRemovedEventArgs>? DeviceRemoved;
    event EventHandler<DeviceStateChangedEventArgs>? DeviceConnectionStateChanged;
    event EventHandler<ConnectionHistoryEntry>? HistoryEntryRecorded;

    IReadOnlyList<BluetoothDeviceInfo> GetDevicesSnapshot();
    BluetoothDeviceInfo? GetDevice(string deviceId);

    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
    Task RefreshDevicesAsync(CancellationToken cancellationToken = default);

    Task UpdateDevicePreferencesAsync(
        string deviceId,
        bool autoReconnectEnabled,
        int priority,
        string? localDisplayName,
        bool? autoRePairOnDisconnect = null,
        CancellationToken cancellationToken = default);

    bool IsAutoRePairListenerActive { get; }
    bool IsAutoRePairListenerPaused { get; }
    event EventHandler<bool>? AutoRePairListenerStateChanged;
    void SetAutoRePairListenerPaused(bool paused);
    void NotifyManualScanStateChanged(bool manualScanActive);

    Task<ConnectionAttemptOutcome> ConnectDeviceAsync(string deviceId, CancellationToken cancellationToken = default);
    Task<ConnectionAttemptOutcome> DisconnectDeviceAsync(string deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the local profile from SQLite without deleting Windows pairing information.
    /// </summary>
    Task RemoveLocalDeviceProfileAsync(string deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Explicitly unpairs the device from Windows Bluetooth settings and removes its local profile.
    /// Only invoked after explicit user confirmation.
    /// </summary>
    Task<UnpairOutcome> UnpairAndDeleteDeviceAsync(string deviceId, CancellationToken cancellationToken = default);
}

public interface INotificationService
{
    void NotifyConnected(BluetoothDeviceInfo device);
    void NotifyDisconnected(BluetoothDeviceInfo device, bool unexpected);
    void NotifyConnectionFailed(BluetoothDeviceInfo device, string reason);
    void NotifyInfo(string title, string message);
}

public interface INotificationPresenter
{
    void ShowNotification(string title, string message, bool isError = false);
}

public interface IStartupRegistrationService
{
    bool IsRegisteredForStartup();
    bool SetStartWithWindows(bool enabled, string? executablePath = null);
}

public interface ISystemPowerMonitor : IDisposable
{
    event EventHandler<SystemPowerEventArgs>? PowerModeChanged;
    void Start();
    void Stop();
}

public interface IClock
{
    DateTimeOffset UtcNow { get; }
    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}

public interface ILogManager
{
    string LogDirectory { get; }
    Task ClearLogsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> ReadRecentLogLinesAsync(int maxLines = 250, CancellationToken cancellationToken = default);
}
