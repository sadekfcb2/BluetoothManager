using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Models;
using BluetoothManager.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BluetoothManager.Tests;

public sealed class SqlitePersistenceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly string _settingsPath;

    public SqlitePersistenceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "BtMgrTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test_btmanager.db");
        _settingsPath = Path.Combine(_tempDir, "appsettings.json");
    }

    [Fact]
    public async Task SqliteRepositories_PersistDevicesPreferencesAndConnectionHistory()
    {
        var ctx = new SqliteDatabaseContext(_dbPath, NullLogger<SqliteDatabaseContext>.Instance);
        var deviceRepo = new SqliteDeviceRepository(ctx);
        var historyRepo = new SqliteConnectionHistoryRepository(ctx);

        await deviceRepo.InitializeAsync();
        // Calling InitializeAsync again must be idempotent
        await deviceRepo.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var device = new BluetoothDeviceInfo
        {
            DeviceId = "Bluetooth#Bluetooth00:11:22:33:44:55-aa:bb:cc:dd:ee:ff",
            DeviceName = "Bose QC Ultra",
            DeviceType = BluetoothProtocolType.Classic,
            Category = BluetoothDeviceCategory.Headphones,
            BluetoothAddress = "AA:BB:CC:DD:EE:FF",
            ContainerId = Guid.NewGuid(),
            AutoReconnectEnabled = true,
            Priority = 5,
            FirstSeen = now,
            LastSeen = now
        };

        await deviceRepo.UpsertAsync(device);
        await deviceRepo.UpdatePreferencesAsync(device.DeviceId, autoReconnectEnabled: true, priority: 1, localDisplayName: "Work Headphones");
        await deviceRepo.UpdateLastConnectedAsync(device.DeviceId, now.AddMinutes(2));

        var loaded = await deviceRepo.GetByIdAsync(device.DeviceId);
        Assert.NotNull(loaded);
        Assert.Equal("Work Headphones", loaded!.LocalDisplayName);
        Assert.Equal("Work Headphones", loaded.EffectiveDisplayName);
        Assert.Equal(1, loaded.Priority);
        Assert.True(loaded.AutoReconnectEnabled);
        Assert.NotNull(loaded.LastConnected);

        await historyRepo.AddAsync(new ConnectionHistoryEntry
        {
            DeviceId = device.DeviceId,
            Timestamp = now,
            EventType = ConnectionEventType.ConnectionAttempt,
            Result = "TimedOut",
            ErrorMessage = "Device unreachable"
        });
        await historyRepo.AddAsync(new ConnectionHistoryEntry
        {
            DeviceId = device.DeviceId,
            Timestamp = now.AddSeconds(10),
            EventType = ConnectionEventType.Connected,
            Result = "Success",
            ErrorMessage = "Verified connected"
        });

        var recent = await historyRepo.GetRecentAsync(10, device.DeviceId);
        Assert.Equal(2, recent.Count);
        Assert.Equal(ConnectionEventType.Connected, recent[0].EventType);
        Assert.Equal("Work Headphones", recent[0].DeviceDisplayName);
        Assert.Equal(1, await historyRepo.GetFailureCountAsync(device.DeviceId));

        await deviceRepo.DeleteLocalProfileAsync(device.DeviceId);
        Assert.Null(await deviceRepo.GetByIdAsync(device.DeviceId));
    }

    [Fact]
    public async Task JsonAppSettingsService_PersistsSyncsWithSqlite_AndRecoversFromCorruptJson()
    {
        var ctx = new SqliteDatabaseContext(_dbPath, NullLogger<SqliteDatabaseContext>.Instance);
        var settingsRepo = new SqliteSettingsRepository(ctx);
        var svc = new JsonAppSettingsService(_settingsPath, settingsRepo, NullLogger<JsonAppSettingsService>.Instance);

        var custom = new AppSettings
        {
            StartWithWindows = true,
            MinimizeToTray = false,
            AutoReconnectGloballyEnabled = true,
            AutoTryDefaultPairingPin = false,
            Theme = AppTheme.Light,
            RetryInitialDelaySeconds = 8,
            RetryBackoffMultiplier = 1.5,
            MaxRetryCount = 7,
            ConnectionTimeoutSeconds = 20
        };

        await svc.SaveAsync(custom);
        Assert.True(File.Exists(_settingsPath));

        // Corrupt JSON file -> service must gracefully recover from SQLite ApplicationSettings mirror
        await File.WriteAllTextAsync(_settingsPath, "{ invalid json !!!");

        var svcReloaded = new JsonAppSettingsService(_settingsPath, settingsRepo, NullLogger<JsonAppSettingsService>.Instance);
        var recovered = await svcReloaded.LoadAsync();

        Assert.True(recovered.StartWithWindows);
        Assert.False(recovered.MinimizeToTray);
        Assert.False(recovered.AutoTryDefaultPairingPin);
        Assert.Equal(AppTheme.Light, recovered.Theme);
        Assert.Equal(8, recovered.RetryInitialDelaySeconds);
        Assert.Equal(7, recovered.MaxRetryCount);
        Assert.Equal(20, recovered.ConnectionTimeoutSeconds);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup race
        }
    }
}
