namespace BluetoothManager.Core.Enums;

/// <summary>
/// Documented Windows source that provided a live Bluetooth device battery reading.
/// </summary>
public enum BatteryReadingSource
{
    None = 0,
    WindowsPnpProperty = 1,
    BleGattBatteryService = 2,
    HidGamepadReport = 3
}
