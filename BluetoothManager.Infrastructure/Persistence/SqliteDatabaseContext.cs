using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace BluetoothManager.Infrastructure.Persistence;

/// <summary>
/// Manages SQLite database location, WAL configuration, and idempotent versioned schema migrations.
/// Stores only local preferences, non-sensitive metadata, and connection history — never Bluetooth pairing keys.
/// </summary>
public sealed class SqliteDatabaseContext
{
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly ILogger<SqliteDatabaseContext> _logger;
    private bool _initialized;

    public string DatabasePath { get; }
    public string ConnectionString { get; }

    public SqliteDatabaseContext(string databasePath, ILogger<SqliteDatabaseContext> logger)
    {
        DatabasePath = databasePath;
        _logger = logger;

        var dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            DefaultTimeout = 10
        };
        ConnectionString = builder.ToString();
    }

    public SqliteConnection CreateConnection() => new(ConnectionString);

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            await using var conn = CreateConnection();
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

            await ExecuteNonQueryAsync(conn, "PRAGMA journal_mode = WAL;", cancellationToken).ConfigureAwait(false);
            await ExecuteNonQueryAsync(conn, "PRAGMA foreign_keys = ON;", cancellationToken).ConfigureAwait(false);
            await ExecuteNonQueryAsync(conn, "PRAGMA busy_timeout = 5000;", cancellationToken).ConfigureAwait(false);

            await ExecuteNonQueryAsync(conn, """
                CREATE TABLE IF NOT EXISTS SchemaMigrations (
                    Version INTEGER PRIMARY KEY,
                    AppliedAt TEXT NOT NULL,
                    Description TEXT NOT NULL
                );
                """, cancellationToken).ConfigureAwait(false);

            await ApplyMigrationIfNeededAsync(
                conn,
                version: 1,
                description: "Initial Devices, ConnectionHistory, and ApplicationSettings schema",
                sql: """
                    CREATE TABLE IF NOT EXISTS Devices (
                        DeviceId TEXT PRIMARY KEY,
                        DeviceName TEXT NOT NULL,
                        DeviceType TEXT NOT NULL,
                        AutoReconnectEnabled INTEGER NOT NULL DEFAULT 0,
                        Priority INTEGER NOT NULL DEFAULT 50,
                        FirstSeen TEXT NOT NULL,
                        LastSeen TEXT NOT NULL,
                        LastConnected TEXT NULL,
                        LocalDisplayName TEXT NULL
                    );

                    CREATE TABLE IF NOT EXISTS ConnectionHistory (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        DeviceId TEXT NOT NULL,
                        Timestamp TEXT NOT NULL,
                        EventType TEXT NOT NULL,
                        Result TEXT NOT NULL,
                        ErrorMessage TEXT NULL
                    );

                    CREATE INDEX IF NOT EXISTS IX_ConnectionHistory_Timestamp
                        ON ConnectionHistory (Timestamp DESC);

                    CREATE INDEX IF NOT EXISTS IX_ConnectionHistory_DeviceId_Timestamp
                        ON ConnectionHistory (DeviceId, Timestamp DESC);

                    CREATE TABLE IF NOT EXISTS ApplicationSettings (
                        Key TEXT PRIMARY KEY,
                        Value TEXT NOT NULL
                    );
                    """,
                cancellationToken).ConfigureAwait(false);

            await ApplyMigrationIfNeededAsync(
                conn,
                version: 2,
                description: "Add non-sensitive device classification metadata columns (Category, BluetoothAddress, ContainerId)",
                sql: """
                    ALTER TABLE Devices ADD COLUMN Category TEXT NOT NULL DEFAULT 'Unknown';
                    ALTER TABLE Devices ADD COLUMN BluetoothAddress TEXT NULL;
                    ALTER TABLE Devices ADD COLUMN ContainerId TEXT NULL;
                    """,
                cancellationToken).ConfigureAwait(false);

            await ApplyMigrationIfNeededAsync(
                conn,
                version: 3,
                description: "Add AutoRePairOnDisconnect preference column for explicit MAC-whitelisted re-pairing",
                sql: """
                    ALTER TABLE Devices ADD COLUMN AutoRePairOnDisconnect INTEGER NOT NULL DEFAULT 0;
                    """,
                cancellationToken).ConfigureAwait(false);

            _initialized = true;
            _logger.LogInformation("SQLite database initialized at {Path}.", DatabasePath);
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task ApplyMigrationIfNeededAsync(
        SqliteConnection conn,
        int version,
        string description,
        string sql,
        CancellationToken cancellationToken)
    {
        await using (var checkCmd = conn.CreateCommand())
        {
            checkCmd.CommandText = "SELECT COUNT(1) FROM SchemaMigrations WHERE Version = $v;";
            checkCmd.Parameters.AddWithValue("$v", version);
            var exists = Convert.ToInt64(await checkCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            if (exists > 0)
            {
                return;
            }
        }

        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using (var migrateCmd = conn.CreateCommand())
            {
                migrateCmd.Transaction = tx;
                migrateCmd.CommandText = sql;
                await migrateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var recordCmd = conn.CreateCommand())
            {
                recordCmd.Transaction = tx;
                recordCmd.CommandText = """
                    INSERT INTO SchemaMigrations (Version, AppliedAt, Description)
                    VALUES ($v, $at, $desc);
                    """;
                recordCmd.Parameters.AddWithValue("$v", version);
                recordCmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
                recordCmd.Parameters.AddWithValue("$desc", description);
                await recordCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Applied SQLite migration v{Version}: {Description}", version, description);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task ExecuteNonQueryAsync(SqliteConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
