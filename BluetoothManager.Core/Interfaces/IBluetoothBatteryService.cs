using BluetoothManager.Core.Models;

namespace BluetoothManager.Core.Interfaces;

/// <summary>
/// Reads live battery levels for currently connected Bluetooth devices using documented Windows APIs:
/// 1) Windows PnP DEVPKEY_Bluetooth_Battery ({104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2)
/// 2) WinRT BLE GATT Battery Service (0x180F / 0x2A19)
/// 3) Non-exclusive HID input report parsing for supported Classic HID gamepads (DualShock 4, DualSense, Switch Pro / Joy-Con)
/// Never fabricates or estimates percentages for devices that do not report battery telemetry.
/// </summary>
public interface IBluetoothBatteryService
{
    Task<IReadOnlyDictionary<string, BatteryReading>> ReadBatteryLevelsAsync(
        IReadOnlyList<BluetoothDeviceInfo> connectedDevices,
        CancellationToken cancellationToken = default);
}
