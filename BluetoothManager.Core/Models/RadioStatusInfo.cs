using BluetoothManager.Core.Enums;

namespace BluetoothManager.Core.Models;

/// <summary>
/// Snapshot of the local Windows Bluetooth radio adapter.
/// </summary>
public sealed record RadioStatusInfo
{
    public BluetoothRadioState State { get; init; } = BluetoothRadioState.Unknown;
    public string AdapterName { get; init; } = "Bluetooth Adapter";
    public string? RadioAddress { get; init; }
    public bool IsAdapterAvailable { get; init; }
    public bool IsLowEnergySupported { get; init; }
    public bool IsClassicSupported { get; init; }
    public bool CanToggleState { get; init; }
    public string? StatusMessage { get; init; }
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;

    public bool IsEnabled => State == BluetoothRadioState.On;
}
