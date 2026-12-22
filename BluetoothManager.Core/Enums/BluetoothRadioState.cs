namespace BluetoothManager.Core.Enums;

/// <summary>
/// State of the Windows Bluetooth radio adapter.
/// </summary>
public enum BluetoothRadioState
{
    Unknown = 0,
    NotPresent = 1,
    On = 2,
    Off = 3,
    Disabled = 4,
    AccessDenied = 5
}
