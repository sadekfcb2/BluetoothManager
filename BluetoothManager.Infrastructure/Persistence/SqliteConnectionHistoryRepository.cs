using System.Globalization;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using Microsoft.Data.Sqlite;

namespace BluetoothManager.Infrastructure.Persistence;

public sealed class SqliteConnectionHistoryRepository(SqliteDatabaseContext db) : IConnectionHistoryRepository
{
    public async Task AddAsync(ConnectionHistoryEntry entry, CancellationToken cancellationToken = default)
    {
        await db.InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ConnectionHistory (DeviceId, Timestamp, EventType, Result, ErrorMessage)
            VALUES ($deviceId, $ts, $eventType, $result, $error);
            SELECT last_insert_rowid();
            """;

        cmd.Parameters.AddWithValue("$deviceId", entry.DeviceId);
        cmd.Parameters.AddWithValue("$ts", entry.Timestamp.ToString("O"));
        cmd.Parameters.AddWithValue("$eventType", entry.EventType.ToString());
        cmd.Parameters.AddWithValue("$result", entry.Result);
        cmd.Parameters.AddWithValue("$error", (object?)entry.ErrorMessage ?? DBNull.Value);

        var id = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (id is long insertedId)
        {
            entry.Id = insertedId;
        }
    }

    public async Task<IReadOnlyList<ConnectionHistoryEntry>> GetRecentAsync(
        int limit = 200,
        string? deviceId = null,
        CancellationToken cancellationToken = default)
    {
        await db.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var entries = new List<ConnectionHistoryEntry>();

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            cmd.CommandText = """
                SELECT h.Id, h.DeviceId, h.Timestamp, h.EventType, h.Result, h.ErrorMessage,
                       COALESCE(NULLIF(d.LocalDisplayName, ''), d.DeviceName, h.DeviceId) AS DisplayName
                FROM ConnectionHistory h
                LEFT JOIN Devices d ON d.DeviceId = h.DeviceId
                ORDER BY h.Timestamp DESC, h.Id DESC
                LIMIT $limit;
                """;
        }
        else
        {
            cmd.CommandText = """
                SELECT h.Id, h.DeviceId, h.Timestamp, h.EventType, h.Result, h.ErrorMessage,
                       COALESCE(NULLIF(d.LocalDisplayName, ''), d.DeviceName, h.DeviceId) AS DisplayName
                FROM ConnectionHistory h
                LEFT JOIN Devices d ON d.DeviceId = h.DeviceId
                WHERE h.DeviceId = $deviceId
                ORDER BY h.Timestamp DESC, h.Id DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$deviceId", deviceId);
        }

        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 5000));

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var eventType = Enum.TryParse<ConnectionEventType>(reader.GetString(3), true, out var parsedType)
                ? parsedType
                : ConnectionEventType.ConnectionAttempt;

            var ts = DateTimeOffset.TryParse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
                ? dto
                : DateTimeOffset.UtcNow;

            entries.Add(new ConnectionHistoryEntry
            {
                Id = reader.GetInt64(0),
                DeviceId = reader.GetString(1),
                Timestamp = ts,
                EventType = eventType,
                Result = reader.GetString(4),
                ErrorMessage = reader.IsDBNull(5) ? null : reader.GetString(5),
                DeviceDisplayName = reader.IsDBNull(6) ? reader.GetString(1) : reader.GetString(6)
            });
        }

        return entries;
    }

    public async Task<int> GetFailureCountAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        await db.InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(1)
            FROM ConnectionHistory
            WHERE DeviceId = $deviceId
              AND (Result IN ('TimedOut', 'DeviceUnreachable', 'RadioUnavailable', 'PermissionDenied', 'VerificationFailed', 'Failed')
                   OR EventType = 'RetryExhausted');
            """;
        cmd.Parameters.AddWithValue("$deviceId", deviceId);

        var count = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(count);
    }

    public async Task ClearAllAsync(CancellationToken cancellationToken = default)
    {
        await db.InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM ConnectionHistory;";
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
