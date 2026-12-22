using BluetoothManager.Core.Interfaces;
using Microsoft.Data.Sqlite;

namespace BluetoothManager.Infrastructure.Persistence;

public sealed class SqliteSettingsRepository(SqliteDatabaseContext db) : ISettingsRepository
{
    public async Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await db.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Key, Value FROM ApplicationSettings;";

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result[reader.GetString(0)] = reader.GetString(1);
        }

        return result;
    }

    public async Task SetAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        await db.InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ApplicationSettings (Key, Value)
            VALUES ($k, $v)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            """;
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetBatchAsync(IReadOnlyDictionary<string, string> entries, CancellationToken cancellationToken = default)
    {
        await db.InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var kv in entries)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO ApplicationSettings (Key, Value)
                    VALUES ($k, $v)
                    ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
                    """;
                cmd.Parameters.AddWithValue("$k", kv.Key);
                cmd.Parameters.AddWithValue("$v", kv.Value);
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }
}
