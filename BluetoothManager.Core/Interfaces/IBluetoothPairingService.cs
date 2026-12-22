using BluetoothManager.Core.Models;

namespace BluetoothManager.Core.Interfaces;

/// <summary>
/// On-demand nearby unpaired Bluetooth Classic & BLE discovery and explicit user-initiated pairing service.
/// Never runs scans automatically in the background and never pairs without explicit user invocation.
/// </summary>
public interface IBluetoothPairingService : IAsyncDisposable
{
    event EventHandler<DiscoveredNearbyDevice>? NearbyDeviceDiscovered;
    event EventHandler<DiscoveredNearbyDevice>? NearbyDeviceUpdated;
    event EventHandler<string>? NearbyDeviceRemoved;
    event EventHandler<bool>? ScanningStateChanged;

    bool IsScanning { get; }

    Task StartNearbyScanAsync(CancellationToken cancellationToken = default);
    Task StopNearbyScanAsync(CancellationToken cancellationToken = default);

    Task<PairingOutcome> PairDeviceAsync(
        string deviceId,
        Func<PairingPromptRequest, Task<PairingPromptResponse>> promptCallback,
        PairingOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Explicitly unpairs a Bluetooth device from Windows upon direct user confirmation.
    /// </summary>
    Task<UnpairOutcome> UnpairDeviceAsync(
        string deviceId,
        ulong rawBluetoothAddress = 0,
        CancellationToken cancellationToken = default);
}
