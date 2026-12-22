using System.Globalization;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using BluetoothManager.Infrastructure.Bluetooth;
using Microsoft.Data.Sqlite;

namespace BluetoothManager.Infrastructure.Persistence;

public sealed class SqliteDeviceRepository(SqliteDatabaseContext db) : IDeviceRepository
{
    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        db.InitializeAsync(cancellationToken);

    public async Task<IReadOnlyList<BluetoothDeviceInfo>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await db.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<BluetoothDeviceInfo>();

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DeviceId, DeviceName, DeviceType, AutoReconnectEnabled, Priority,
                   FirstSeen, LastSeen, LastConnected, LocalDisplayName,
                   Category, BluetoothAddress, ContainerId, AutoRePairOnDisconnect
            FROM Devices
            ORDER BY Priority ASC, DeviceName ASC;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(MapRow(reader));
        }

        return list;
    }

    public async Task<BluetoothDeviceInfo?> GetByIdAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        await db.InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DeviceId, DeviceName, DeviceType, AutoReconnectEnabled, Priority,
                   FirstSeen, LastSeen, LastConnected, LocalDisplayName,
                   Category, BluetoothAddress, ContainerId, AutoRePairOnDisconnect
            FROM Devices
            WHERE DeviceId = $id;
            """;
        cmd.Parameters.AddWithValue("$id", deviceId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return MapRow(reader);
        }

        return null;
    }

    public async Task UpsertAsync(BluetoothDeviceInfo device, CancellationToken cancellationToken = default)
    {
        await db.InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Devices (
                DeviceId, DeviceName, DeviceType, AutoReconnectEnabled, Priority,
                FirstSeen, LastSeen, LastConnected, LocalDisplayName,
                Category, BluetoothAddress, ContainerId, AutoRePairOnDisconnect
            )
            VALUES (
                $id, $name, $type, $autoReconnect, $priority,
                $firstSeen, $lastSeen, $lastConnected, $localName,
                $category, $btAddress, $containerId, $autoRePair
            )
            ON CONFLICT(DeviceId) DO UPDATE SET
                DeviceName = excluded.DeviceName,
                DeviceType = excluded.DeviceType,
                AutoReconnectEnabled = excluded.AutoReconnectEnabled,
                Priority = excluded.Priority,
                LastSeen = excluded.LastSeen,
                LastConnected = COALESCE(excluded.LastConnected, Devices.LastConnected),
                LocalDisplayName = excluded.LocalDisplayName,
                Category = excluded.Category,
                BluetoothAddress = COALESCE(excluded.BluetoothAddress, Devices.BluetoothAddress),
                ContainerId = COALESCE(excluded.ContainerId, Devices.ContainerId),
                AutoRePairOnDisconnect = excluded.AutoRePairOnDisconnect;
            """;

        cmd.Parameters.AddWithValue("$id", device.DeviceId);
        cmd.Parameters.AddWithValue("$name", device.DeviceName);
        cmd.Parameters.AddWithValue("$type", device.DeviceType.ToString());
        cmd.Parameters.AddWithValue("$autoReconnect", device.AutoReconnectEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$priority", device.Priority);
        cmd.Parameters.AddWithValue("$firstSeen", device.FirstSeen.ToString("O"));
        cmd.Parameters.AddWithValue("$lastSeen", device.LastSeen.ToString("O"));
        cmd.Parameters.AddWithValue("$lastConnected", (object?)device.LastConnected?.ToString("O") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$localName", (object?)device.LocalDisplayName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$category", device.Category.ToString());
        cmd.Parameters.AddWithValue("$btAddress", (object?)device.BluetoothAddress ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$containerId", (object?)device.ContainerId?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$autoRePair", device.AutoRePairOnDisconnect ? 1 : 0);

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdatePreferencesAsync(
        string deviceId,
        bool autoReconnectEnabled,
        int priority,
        string? localDisplayName,
        bool? autoRePairOnDisconnect = null,
        CancellationToken cancellationToken = default)
    {
        await db.InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        if (autoRePairOnDisconnect.HasValue)
        {
            cmd.CommandText = """
                UPDATE Devices
                SET AutoReconnectEnabled = $autoReconnect,
                    Priority = $priority,
                    LocalDisplayName = $localName,
                    AutoRePairOnDisconnect = $autoRePair
                WHERE DeviceId = $id;
                """;
            cmd.Parameters.AddWithValue("$autoRePair", autoRePairOnDisconnect.Value ? 1 : 0);
        }
        else
        {
            cmd.CommandText = """
                UPDATE Devices
                SET AutoReconnectEnabled = $autoReconnect,
                    Priority = $priority,
                    LocalDisplayName = $localName
                WHERE DeviceId = $id;
                """;
        }
        cmd.Parameters.AddWithValue("$autoReconnect", autoReconnectEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$priority", Math.Clamp(priority, 1, 100));
        cmd.Parameters.AddWithValue("$localName", string.IsNullOrWhiteSpace(localDisplayName) ? DBNull.Value : localDisplayName.Trim());
        cmd.Parameters.AddWithValue("$id", deviceId);

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateLastSeenAsync(string deviceId, DateTimeOffset lastSeen, CancellationToken cancellationToken = default)
    {
        await db.InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Devices SET LastSeen = $ts WHERE DeviceId = $id;";
        cmd.Parameters.AddWithValue("$ts", lastSeen.ToString("O"));
        cmd.Parameters.AddWithValue("$id", deviceId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateLastConnectedAsync(string deviceId, DateTimeOffset lastConnected, CancellationToken cancellationToken = default)
    {
        await db.InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Devices SET LastConnected = $ts, LastSeen = $ts WHERE DeviceId = $id;";
        cmd.Parameters.AddWithValue("$ts", lastConnected.ToString("O"));
        cmd.Parameters.AddWithValue("$id", deviceId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteLocalProfileAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        await db.InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Devices WHERE DeviceId = $id;";
        cmd.Parameters.AddWithValue("$id", deviceId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static BluetoothDeviceInfo MapRow(SqliteDataReader reader)
    {
        var protocol = Enum.TryParse<BluetoothProtocolType>(reader.GetString(2), true, out var p)
            ? p
            : BluetoothProtocolType.Unknown;

        var category = Enum.TryParse<BluetoothDeviceCategory>(reader.GetString(9), true, out var c)
            ? c
            : BluetoothDeviceCategory.Unknown;

        var firstSeen = ParseTimestamp(reader.GetString(5));
        var lastSeen = ParseTimestamp(reader.GetString(6));
        DateTimeOffset? lastConnected = reader.IsDBNull(7) ? null : ParseTimestamp(reader.GetString(7));
        var localName = reader.IsDBNull(8) ? null : reader.GetString(8);
        var btAddress = reader.IsDBNull(10) ? null : reader.GetString(10);
        Guid? containerId = !reader.IsDBNull(11) && Guid.TryParse(reader.GetString(11), out var g) ? g : null;

        return new BluetoothDeviceInfo
        {
            DeviceId = reader.GetString(0),
            DeviceName = reader.GetString(1),
            DeviceType = protocol,
            AutoReconnectEnabled = reader.GetInt32(3) != 0,
            AutoRePairOnDisconnect = !reader.IsDBNull(12) && reader.GetInt32(12) != 0,
            Priority = reader.GetInt32(4),
            FirstSeen = firstSeen,
            LastSeen = lastSeen,
            LastConnected = lastConnected,
            LocalDisplayName = localName,
            Category = category,
            BluetoothAddress = btAddress,
            RawBluetoothAddress = BluetoothDeviceClassifier.ParseBluetoothAddress(btAddress),
            ContainerId = containerId
        };
    }

    private static DateTimeOffset ParseTimestamp(string raw) =>
        DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto
            : DateTimeOffset.UtcNow;
}
