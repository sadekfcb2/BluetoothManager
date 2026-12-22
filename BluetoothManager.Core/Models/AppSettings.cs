using BluetoothManager.Core.Enums;

namespace BluetoothManager.Core.Models;

/// <summary>
/// Retry policy parameters with exponential backoff and retry limit.
/// </summary>
public sealed record RetryPolicyConfig
{
    public int InitialDelaySeconds { get; init; } = 5;
    public double BackoffMultiplier { get; init; } = 2.0;
    public int MaxDelaySeconds { get; init; } = 120;
    public int MaxRetryCount { get; init; } = 5;
    public int ConnectionTimeoutSeconds { get; init; } = 15;
    public int MaxConcurrentAttempts { get; init; } = 2;

    /// <summary>
    /// Computes the backoff delay before retry attempt N (1-based).
    /// </summary>
    public TimeSpan CalculateDelay(int attemptNumber)
    {
        if (attemptNumber <= 0)
        {
            return TimeSpan.Zero;
        }

        var safeInitial = Math.Clamp(InitialDelaySeconds, 1, 300);
        var safeMultiplier = Math.Clamp(BackoffMultiplier, 1.0, 5.0);
        var safeMax = Math.Clamp(MaxDelaySeconds, safeInitial, 3600);

        var exponent = Math.Min(attemptNumber - 1, 20);
        var delaySeconds = safeInitial * Math.Pow(safeMultiplier, exponent);
        if (double.IsNaN(delaySeconds) || double.IsInfinity(delaySeconds) || delaySeconds > safeMax)
        {
            delaySeconds = safeMax;
        }

        return TimeSpan.FromSeconds(delaySeconds);
    }

    public RetryPolicyConfig Sanitize() => new()
    {
        InitialDelaySeconds = Math.Clamp(InitialDelaySeconds, 1, 300),
        BackoffMultiplier = Math.Clamp(BackoffMultiplier, 1.0, 5.0),
        MaxDelaySeconds = Math.Clamp(MaxDelaySeconds, Math.Clamp(InitialDelaySeconds, 1, 300), 3600),
        MaxRetryCount = Math.Clamp(MaxRetryCount, 0, 50),
        ConnectionTimeoutSeconds = Math.Clamp(ConnectionTimeoutSeconds, 3, 120),
        MaxConcurrentAttempts = Math.Clamp(MaxConcurrentAttempts, 1, 8)
    };
}

/// <summary>
/// Application configuration persisted in JSON and synchronized with SQLite ApplicationSettings.
/// </summary>
public sealed class AppSettings
{
    public bool StartWithWindows { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public bool RunInBackground { get; set; } = true;
    public bool AutoReconnectGloballyEnabled { get; set; } = true;
    public bool EnableNotifications { get; set; } = true;
    public bool NotifyOnConnected { get; set; } = true;
    public bool NotifyOnDisconnected { get; set; } = true;
    public bool NotifyOnFailed { get; set; } = true;
    public bool EnableBleAdvertisementAssist { get; set; } = true;
    public bool AutoTryDefaultPairingPin { get; set; } = true;
    public AppTheme Theme { get; set; } = AppTheme.Dark;
    public int RetryInitialDelaySeconds { get; set; } = 5;
    public double RetryBackoffMultiplier { get; set; } = 2.0;
    public int RetryMaxDelaySeconds { get; set; } = 120;
    public int MaxRetryCount { get; set; } = 5;
    public int ConnectionTimeoutSeconds { get; set; } = 15;
    public int MaxConcurrentConnections { get; set; } = 2;

    public RetryPolicyConfig ToRetryPolicy() => new RetryPolicyConfig
    {
        InitialDelaySeconds = RetryInitialDelaySeconds,
        BackoffMultiplier = RetryBackoffMultiplier,
        MaxDelaySeconds = RetryMaxDelaySeconds,
        MaxRetryCount = MaxRetryCount,
        ConnectionTimeoutSeconds = ConnectionTimeoutSeconds,
        MaxConcurrentAttempts = MaxConcurrentConnections
    }.Sanitize();

    public AppSettings Clone() => new()
    {
        StartWithWindows = StartWithWindows,
        MinimizeToTray = MinimizeToTray,
        RunInBackground = RunInBackground,
        AutoReconnectGloballyEnabled = AutoReconnectGloballyEnabled,
        EnableNotifications = EnableNotifications,
        NotifyOnConnected = NotifyOnConnected,
        NotifyOnDisconnected = NotifyOnDisconnected,
        NotifyOnFailed = NotifyOnFailed,
        EnableBleAdvertisementAssist = EnableBleAdvertisementAssist,
        AutoTryDefaultPairingPin = AutoTryDefaultPairingPin,
        Theme = Theme,
        RetryInitialDelaySeconds = RetryInitialDelaySeconds,
        RetryBackoffMultiplier = RetryBackoffMultiplier,
        RetryMaxDelaySeconds = RetryMaxDelaySeconds,
        MaxRetryCount = MaxRetryCount,
        ConnectionTimeoutSeconds = ConnectionTimeoutSeconds,
        MaxConcurrentConnections = MaxConcurrentConnections
    };
}
