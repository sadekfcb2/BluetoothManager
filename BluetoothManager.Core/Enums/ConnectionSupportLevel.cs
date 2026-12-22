namespace BluetoothManager.Core.Enums;

/// <summary>
/// Indicates the degree to which Windows public APIs allow programmatic reconnection for a device.
/// </summary>
public enum ConnectionSupportLevel
{
    /// <summary>
    /// Support has not yet been evaluated.
    /// </summary>
    Unknown = 0,

    /// <summary>
    /// Full host-initiated connect and disconnect via supported Windows APIs
    /// (e.g., Core Audio KSPROPERTY_ONESHOT_RECONNECT/DISCONNECT, BLE GattSession, AudioPlaybackConnection).
    /// </summary>
    FullProgrammatic = 1,

    /// <summary>
    /// Host-initiated connection or maintenance is supported, while disconnect may be limited
    /// by other OS subsystems holding device references (e.g., BLE GATT shared sessions, RFCOMM).
    /// </summary>
    ConnectOnlyOrPartial = 2,

    /// <summary>
    /// Windows manages reconnection automatically or requires peripheral-initiated wake
    /// (e.g., Bluetooth Classic HID keyboards, mice, or game controllers without audio/RFCOMM endpoints).
    /// Connection state is accurately monitored, and no fake connection is simulated.
    /// </summary>
    OsManagedOrPeripheralInitiated = 3
}
