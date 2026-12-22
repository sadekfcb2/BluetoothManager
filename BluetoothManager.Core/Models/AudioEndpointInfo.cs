namespace BluetoothManager.Core.Models;

/// <summary>
/// Metadata describing a Windows Core Audio endpoint associated with a Bluetooth device.
/// </summary>
public sealed record AudioEndpointInfo
{
    public required string EndpointId { get; init; }
    public string FriendlyName { get; init; } = string.Empty;
    public Guid? ContainerId { get; init; }
    public string? InstanceId { get; init; }
    public bool IsRender { get; init; }
    public bool IsActive { get; init; }
    public bool IsUnplugged { get; init; }
    public bool IsDisabled { get; init; }
    public bool IsBluetoothAudioEndpoint { get; init; }
}
