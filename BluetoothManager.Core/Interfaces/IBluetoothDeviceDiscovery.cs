using BluetoothManager.Core.Events;
using BluetoothManager.Core.Models;

namespace BluetoothManager.Core.Interfaces;

/// <summary>
/// Real-time Bluetooth Classic and BLE device discovery abstraction over Windows.Devices.Enumeration.
/// </summary>
public interface IBluetoothDeviceDiscovery : IAsyncDisposable
{
    event EventHandler<DeviceDiscoveredEventArgs>? DeviceDiscovered;
    event EventHandler<DeviceDiscoveredEventArgs>? DeviceUpdated;
    event EventHandler<DeviceRemovedEventArgs>? DeviceRemoved;
    event EventHandler<DeviceAvailabilityChangedEventArgs>? DeviceAvailabilityChanged;

    bool IsWatching { get; }

    Task StartWatchingAsync(CancellationToken cancellationToken = default);
    Task StopWatchingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Refreshes the snapshot of paired Classic and BLE devices without initiating pairing.
    /// </summary>
    Task<IReadOnlyList<BluetoothDeviceInfo>> EnumeratePairedDevicesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Enables or disables passive BLE advertisement listening for known paired BLE devices
    /// only when disconnected devices need wakeup detection (saves battery when idle).
    /// </summary>
    void SetBleAdvertisementAssistTargets(IReadOnlyCollection<ulong> bluetoothAddresses, bool enabled);
}
