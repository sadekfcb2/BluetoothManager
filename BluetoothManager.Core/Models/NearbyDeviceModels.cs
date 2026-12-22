using BluetoothManager.Core.Enums;

namespace BluetoothManager.Core.Models;

/// <summary>
/// Transient representation of a nearby unpaired Bluetooth Classic or BLE device discovered during an active user scan.
/// </summary>
public sealed class DiscoveredNearbyDevice
{
    public required string DeviceId { get; init; }
    public string Name { get; set; } = string.Empty;
    public string? BluetoothAddress { get; set; }
    public ulong RawBluetoothAddress { get; set; }
    public BluetoothProtocolType DeviceType { get; set; } = BluetoothProtocolType.Unknown;
    public BluetoothDeviceCategory Category { get; set; } = BluetoothDeviceCategory.Unknown;
    public bool CanPair { get; set; } = true;
    public bool IsPaired { get; set; }
    public bool IsPresent { get; set; } = true;
    public short? SignalStrengthDbm { get; set; }
    public DateTimeOffset LastSeen { get; set; } = DateTimeOffset.UtcNow;

    public bool HasFriendlyName =>
        !string.IsNullOrWhiteSpace(Name)
        && !Name.Equals(BluetoothAddress, StringComparison.OrdinalIgnoreCase);

    public string DisplayName =>
        !string.IsNullOrWhiteSpace(Name)
            ? Name.Trim()
            : !string.IsNullOrWhiteSpace(BluetoothAddress)
                ? $"Unnamed Device ({BluetoothAddress})"
                : DeviceId;

    public DiscoveredNearbyDevice Clone() => new()
    {
        DeviceId = DeviceId,
        Name = Name,
        BluetoothAddress = BluetoothAddress,
        RawBluetoothAddress = RawBluetoothAddress,
        DeviceType = DeviceType,
        Category = Category,
        CanPair = CanPair,
        IsPaired = IsPaired,
        IsPresent = IsPresent,
        SignalStrengthDbm = SignalStrengthDbm,
        LastSeen = LastSeen
    };
}

/// <summary>
/// Interactive prompt dispatched to the UI during a Windows Bluetooth pairing ceremony.
/// </summary>
public sealed record PairingPromptRequest
{
    public required string DeviceId { get; init; }
    public required string DeviceName { get; init; }
    public required PairingCeremonyKind CeremonyKind { get; init; }
    public string? Pin { get; init; }
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// User decision returned to Windows DeviceInformationCustomPairing.
/// </summary>
public sealed record PairingPromptResponse(bool Accepted, string? EnteredPin = null);

/// <summary>
/// Options controlling an explicit user-initiated pairing operation.
/// </summary>
public sealed record PairingOptions
{
    /// <summary>
    /// When true, automatically attempts legacy PIN "0000" first when a device requests ProvidePin,
    /// and prompts the user to enter a PIN if "0000" is not accepted.
    /// When false, prompts the user for the PIN immediately without trying "0000".
    /// </summary>
    public bool AutoTryDefaultPin0000 { get; init; } = true;

    /// <summary>
    /// Default PIN tried automatically when AutoTryDefaultPin0000 is true.
    /// </summary>
    public string DefaultPin { get; init; } = "0000";

    /// <summary>
    /// Optional known device category used to avoid requesting keyboard-only DisplayPin ceremonies on gamepads/audio.
    /// </summary>
    public BluetoothDeviceCategory DeviceCategory { get; init; } = BluetoothDeviceCategory.Unknown;
}

/// <summary>
/// Final result of an explicit user-initiated Bluetooth pairing operation.
/// </summary>
public sealed record PairingOutcome
{
    public required string DeviceId { get; init; }
    public required PairingResultStatus Status { get; init; }
    public bool IsSuccess => Status is PairingResultStatus.Paired or PairingResultStatus.AlreadyPaired;
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// Result of an explicit user-initiated Windows Bluetooth unpair and delete operation.
/// </summary>
public sealed record UnpairOutcome
{
    public required string DeviceId { get; init; }
    public bool IsSuccess { get; init; }
    public bool WindowsUnpaired { get; init; }
    public bool LocalProfileRemoved { get; init; }
    public string Message { get; init; } = string.Empty;
}
