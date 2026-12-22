using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using Microsoft.Extensions.Logging;

namespace BluetoothManager.Infrastructure.Persistence;

/// <summary>
/// Persists strongly-typed AppSettings to JSON configuration file and mirrors key-value entries
/// in the SQLite ApplicationSettings table for consistent recovery and inspectability.
/// </summary>
public sealed class JsonAppSettingsService : IAppSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ISettingsRepository _settingsRepository;
    private readonly ILogger<JsonAppSettingsService> _logger;

    public event EventHandler<AppSettings>? SettingsChanged;

    public AppSettings Current { get; private set; } = new();
    public string SettingsFilePath { get; }

    public JsonAppSettingsService(
        string settingsFilePath,
        ISettingsRepository settingsRepository,
        ILogger<JsonAppSettingsService> logger)
    {
        SettingsFilePath = settingsFilePath;
        _settingsRepository = settingsRepository;
        _logger = logger;

        var dir = Path.GetDirectoryName(settingsFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            AppSettings? loaded = null;

            if (File.Exists(SettingsFilePath))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(SettingsFilePath, cancellationToken).ConfigureAwait(false);
                    loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Corrupt or unreadable JSON settings at {Path}; falling back to SQLite/defaults.", SettingsFilePath);
                }
            }

            if (loaded is null)
            {
                var dbValues = await _settingsRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
                loaded = dbValues.Count > 0 ? FromKeyValueMap(dbValues) : new AppSettings();
            }

            Sanitize(loaded);
            Current = loaded.Clone();

            // Ensure both JSON and SQLite exist and match
            await WriteBothStoresLockedAsync(Current, cancellationToken).ConfigureAwait(false);
            return Current.Clone();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var copy = settings.Clone();
            Sanitize(copy);

            await WriteBothStoresLockedAsync(copy, cancellationToken).ConfigureAwait(false);
            Current = copy.Clone();
            SettingsChanged?.Invoke(this, Current.Clone());
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task WriteBothStoresLockedAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        var tempPath = SettingsFilePath + ".tmp";
        await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, SettingsFilePath, overwrite: true);

        await _settingsRepository.SetBatchAsync(ToKeyValueMap(settings), cancellationToken).ConfigureAwait(false);
    }

    private static void Sanitize(AppSettings s)
    {
        var retry = s.ToRetryPolicy();
        s.RetryInitialDelaySeconds = retry.InitialDelaySeconds;
        s.RetryBackoffMultiplier = retry.BackoffMultiplier;
        s.RetryMaxDelaySeconds = retry.MaxDelaySeconds;
        s.MaxRetryCount = retry.MaxRetryCount;
        s.ConnectionTimeoutSeconds = retry.ConnectionTimeoutSeconds;
        s.MaxConcurrentConnections = retry.MaxConcurrentAttempts;
    }

    private static Dictionary<string, string> ToKeyValueMap(AppSettings s) => new(StringComparer.OrdinalIgnoreCase)
    {
        [nameof(AppSettings.StartWithWindows)] = s.StartWithWindows.ToString(),
        [nameof(AppSettings.MinimizeToTray)] = s.MinimizeToTray.ToString(),
        [nameof(AppSettings.RunInBackground)] = s.RunInBackground.ToString(),
        [nameof(AppSettings.AutoReconnectGloballyEnabled)] = s.AutoReconnectGloballyEnabled.ToString(),
        [nameof(AppSettings.EnableNotifications)] = s.EnableNotifications.ToString(),
        [nameof(AppSettings.NotifyOnConnected)] = s.NotifyOnConnected.ToString(),
        [nameof(AppSettings.NotifyOnDisconnected)] = s.NotifyOnDisconnected.ToString(),
        [nameof(AppSettings.NotifyOnFailed)] = s.NotifyOnFailed.ToString(),
        [nameof(AppSettings.EnableBleAdvertisementAssist)] = s.EnableBleAdvertisementAssist.ToString(),
        [nameof(AppSettings.AutoTryDefaultPairingPin)] = s.AutoTryDefaultPairingPin.ToString(),
        [nameof(AppSettings.Theme)] = s.Theme.ToString(),
        [nameof(AppSettings.RetryInitialDelaySeconds)] = s.RetryInitialDelaySeconds.ToString(CultureInfo.InvariantCulture),
        [nameof(AppSettings.RetryBackoffMultiplier)] = s.RetryBackoffMultiplier.ToString(CultureInfo.InvariantCulture),
        [nameof(AppSettings.RetryMaxDelaySeconds)] = s.RetryMaxDelaySeconds.ToString(CultureInfo.InvariantCulture),
        [nameof(AppSettings.MaxRetryCount)] = s.MaxRetryCount.ToString(CultureInfo.InvariantCulture),
        [nameof(AppSettings.ConnectionTimeoutSeconds)] = s.ConnectionTimeoutSeconds.ToString(CultureInfo.InvariantCulture),
        [nameof(AppSettings.MaxConcurrentConnections)] = s.MaxConcurrentConnections.ToString(CultureInfo.InvariantCulture)
    };

    private static AppSettings FromKeyValueMap(IReadOnlyDictionary<string, string> map)
    {
        var s = new AppSettings();
        if (TryGetBool(map, nameof(AppSettings.StartWithWindows), out var b)) s.StartWithWindows = b;
        if (TryGetBool(map, nameof(AppSettings.MinimizeToTray), out b)) s.MinimizeToTray = b;
        if (TryGetBool(map, nameof(AppSettings.RunInBackground), out b)) s.RunInBackground = b;
        if (TryGetBool(map, nameof(AppSettings.AutoReconnectGloballyEnabled), out b)) s.AutoReconnectGloballyEnabled = b;
        if (TryGetBool(map, nameof(AppSettings.EnableNotifications), out b)) s.EnableNotifications = b;
        if (TryGetBool(map, nameof(AppSettings.NotifyOnConnected), out b)) s.NotifyOnConnected = b;
        if (TryGetBool(map, nameof(AppSettings.NotifyOnDisconnected), out b)) s.NotifyOnDisconnected = b;
        if (TryGetBool(map, nameof(AppSettings.NotifyOnFailed), out b)) s.NotifyOnFailed = b;
        if (TryGetBool(map, nameof(AppSettings.EnableBleAdvertisementAssist), out b)) s.EnableBleAdvertisementAssist = b;
        if (TryGetBool(map, nameof(AppSettings.AutoTryDefaultPairingPin), out b)) s.AutoTryDefaultPairingPin = b;
        if (map.TryGetValue(nameof(AppSettings.Theme), out var themeStr) && Enum.TryParse<AppTheme>(themeStr, true, out var theme))
            s.Theme = theme;
        if (TryGetInt(map, nameof(AppSettings.RetryInitialDelaySeconds), out var i)) s.RetryInitialDelaySeconds = i;
        if (TryGetDouble(map, nameof(AppSettings.RetryBackoffMultiplier), out var d)) s.RetryBackoffMultiplier = d;
        if (TryGetInt(map, nameof(AppSettings.RetryMaxDelaySeconds), out i)) s.RetryMaxDelaySeconds = i;
        if (TryGetInt(map, nameof(AppSettings.MaxRetryCount), out i)) s.MaxRetryCount = i;
        if (TryGetInt(map, nameof(AppSettings.ConnectionTimeoutSeconds), out i)) s.ConnectionTimeoutSeconds = i;
        if (TryGetInt(map, nameof(AppSettings.MaxConcurrentConnections), out i)) s.MaxConcurrentConnections = i;
        return s;
    }

    private static bool TryGetBool(IReadOnlyDictionary<string, string> map, string key, out bool value)
    {
        if (map.TryGetValue(key, out var raw) && bool.TryParse(raw, out value))
            return true;
        value = false;
        return false;
    }

    private static bool TryGetInt(IReadOnlyDictionary<string, string> map, string key, out int value)
    {
        if (map.TryGetValue(key, out var raw) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            return true;
        value = 0;
        return false;
    }

    private static bool TryGetDouble(IReadOnlyDictionary<string, string> map, string key, out double value)
    {
        if (map.TryGetValue(key, out var raw) && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            return true;
        value = 0;
        return false;
    }
}
