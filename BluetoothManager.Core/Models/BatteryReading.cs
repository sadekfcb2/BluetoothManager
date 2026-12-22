using BluetoothManager.Core.Enums;

namespace BluetoothManager.Core.Models;

/// <summary>
/// Verified live battery reading obtained from a connected Bluetooth device.
/// </summary>
public sealed record BatteryReading
{
    public required int Percentage { get; init; }
    public bool? IsCharging { get; init; }
    public required BatteryReadingSource Source { get; init; }
    public DateTimeOffset MeasuredAt { get; init; } = DateTimeOffset.UtcNow;
    public string? Details { get; init; }
}
