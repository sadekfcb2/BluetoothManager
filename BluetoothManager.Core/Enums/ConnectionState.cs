namespace BluetoothManager.Core.Enums;

/// <summary>
/// Live connection state of a Bluetooth device as verified from Windows APIs.
/// </summary>
public enum ConnectionState
{
    Disconnected = 0,
    Connecting = 1,
    Connected = 2,
    Disconnecting = 3,
    Unavailable = 4
}
