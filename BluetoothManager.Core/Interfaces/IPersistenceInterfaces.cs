using BluetoothManager.Core.Models;

namespace BluetoothManager.Core.Interfaces;

public interface IDeviceRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<BluetoothDeviceInfo>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<BluetoothDeviceInfo?> GetByIdAsync(string deviceId, CancellationToken cancellationToken = default);
    Task UpsertAsync(BluetoothDeviceInfo device, CancellationToken cancellationToken = default);
    Task UpdatePreferencesAsync(
        string deviceId,
        bool autoReconnectEnabled,
        int priority,
        string? localDisplayName,
        bool? autoRePairOnDisconnect = null,
        CancellationToken cancellationToken = default);
    Task UpdateLastSeenAsync(string deviceId, DateTimeOffset lastSeen, CancellationToken cancellationToken = default);
    Task UpdateLastConnectedAsync(string deviceId, DateTimeOffset lastConnected, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes ONLY the local application profile row; never touches Windows Bluetooth pairing records.
    /// </summary>
    Task DeleteLocalProfileAsync(string deviceId, CancellationToken cancellationToken = default);
}

public interface IConnectionHistoryRepository
{
    Task AddAsync(ConnectionHistoryEntry entry, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ConnectionHistoryEntry>> GetRecentAsync(
        int limit = 200,
        string? deviceId = null,
        CancellationToken cancellationToken = default);
    Task<int> GetFailureCountAsync(string deviceId, CancellationToken cancellationToken = default);
    Task ClearAllAsync(CancellationToken cancellationToken = default);
}

public interface ISettingsRepository
{
    Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken cancellationToken = default);
    Task SetAsync(string key, string value, CancellationToken cancellationToken = default);
    Task SetBatchAsync(IReadOnlyDictionary<string, string> entries, CancellationToken cancellationToken = default);
}

public interface IAppSettingsService
{
    event EventHandler<AppSettings>? SettingsChanged;

    AppSettings Current { get; }
    string SettingsFilePath { get; }

    Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default);
}
