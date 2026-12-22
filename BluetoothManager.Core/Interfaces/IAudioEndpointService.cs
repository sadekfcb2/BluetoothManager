using BluetoothManager.Core.Events;
using BluetoothManager.Core.Models;

namespace BluetoothManager.Core.Interfaces;

/// <summary>
/// Windows Core Audio integration for correlating Bluetooth audio endpoints
/// and invoking documented KSPROPSETID_BtAudio reconnect/disconnect requests.
/// </summary>
public interface IAudioEndpointService : IDisposable
{
    event EventHandler<AudioEndpointStateChangedEventArgs>? EndpointStateChanged;

    void StartMonitoring();
    void StopMonitoring();

    IReadOnlyList<AudioEndpointInfo> GetBluetoothAudioEndpoints();
    IReadOnlyList<AudioEndpointInfo> FindEndpointsForDevice(BluetoothDeviceInfo device);

    bool HasActiveAudioEndpoint(BluetoothDeviceInfo device);

    /// <summary>
    /// Sends documented KSPROPERTY_ONESHOT_RECONNECT to matching Bluetooth audio endpoint(s).
    /// Returning true means the audio driver accepted the request; callers MUST verify actual connection.
    /// </summary>
    (bool CommandAccepted, int EndpointsSignaled, string DiagnosticMessage) TrySendReconnectCommand(
        BluetoothDeviceInfo device);

    /// <summary>
    /// Sends documented KSPROPERTY_ONESHOT_DISCONNECT to matching Bluetooth audio endpoint(s).
    /// </summary>
    (bool CommandAccepted, int EndpointsSignaled, string DiagnosticMessage) TrySendDisconnectCommand(
        BluetoothDeviceInfo device);
}
