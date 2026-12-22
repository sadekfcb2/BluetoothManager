using BluetoothManager.Core.Enums;

namespace BluetoothManager.Core.Models;

/// <summary>
/// Persisted audit record in the ConnectionHistory table.
/// </summary>
public sealed class ConnectionHistoryEntry
{
    public long Id { get; set; }
    public required string DeviceId { get; init; }
    public string? DeviceDisplayName { get; set; }
    public DateTimeOffset Timestamp { get; init; }
    public ConnectionEventType EventType { get; init; }
    public string Result { get; init; } = string.Empty;
    public string? ErrorMessage { get; init; }
}
