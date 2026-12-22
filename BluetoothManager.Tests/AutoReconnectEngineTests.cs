using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Models;
using BluetoothManager.Services;
using BluetoothManager.Tests.Mocks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BluetoothManager.Tests;

public sealed class AutoReconnectEngineTests
{
    private static (
        AutoReconnectEngine Engine,
        MockBluetoothConnectionManager ConnMgr,
        InMemoryDeviceRepository DeviceRepo,
        InMemoryHistoryRepository HistoryRepo,
        RecordingNotificationPresenter Notifications,
        TestClock Clock)
        CreateSut(AppSettings? settings = null)
    {
        var connMgr = new MockBluetoothConnectionManager { SimulatedConnectLatency = TimeSpan.FromMilliseconds(10) };
        var deviceRepo = new InMemoryDeviceRepository();
        var historyRepo = new InMemoryHistoryRepository();
        var settingsSvc = new InMemoryAppSettingsService();
        var presenter = new RecordingNotificationPresenter();
        var notifSvc = new NotificationService(settingsSvc, presenter, NullLogger<NotificationService>.Instance);
        var clock = new TestClock { ActualDelayPerCall = TimeSpan.FromMilliseconds(5) };

        var engine = new AutoReconnectEngine(
            connMgr,
            deviceRepo,
            historyRepo,
            notifSvc,
            clock,
            NullLogger<AutoReconnectEngine>.Instance);

        if (settings is not null)
        {
            settingsSvc.SaveAsync(settings).GetAwaiter().GetResult();
            engine.ApplySettings(settings);
        }

        return (engine, connMgr, deviceRepo, historyRepo, presenter, clock);
    }

    private static BluetoothDeviceInfo MakeHeadphones(string id, int priority = 10, bool autoReconnect = true) => new()
    {
        DeviceId = id,
        DeviceName = $"Headphones-{id}",
        DeviceType = BluetoothProtocolType.Classic,
        Category = BluetoothDeviceCategory.Headphones,
        IsPaired = true,
        IsAvailable = true,
        HasAudioEndpoint = true,
        ConnectionState = ConnectionState.Disconnected,
        AutoReconnectEnabled = autoReconnect,
        Priority = priority
    };

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(15);
        }
    }

    [Fact]
    public async Task AutoReconnect_ConnectsVerifiedDevice_WhenAvailableAndEnabled()
    {
        var (engine, connMgr, deviceRepo, historyRepo, notifications, _) = CreateSut();
        await using var _ = engine;

        var device = MakeHeadphones("bt-sony-xm5");
        await deviceRepo.UpsertAsync(device);
        await engine.StartAsync();

        engine.NotifyDeviceObserved(device, availabilityJustTurnedOn: true);

        await WaitUntilAsync(() => engine.GetDeviceTrackingState(device.DeviceId).State == ReconnectTrackingState.Connected);

        Assert.Equal(ReconnectTrackingState.Connected, engine.GetDeviceTrackingState(device.DeviceId).State);
        Assert.Equal(1, connMgr.AttemptCounts[device.DeviceId]);
        Assert.Contains(historyRepo.Entries, e => e.DeviceId == device.DeviceId && e.EventType == ConnectionEventType.Connected);
        Assert.NotEmpty(notifications.Notifications);
    }

    [Fact]
    public async Task AutoReconnect_DoesNotConnect_WhenDisabledPerDeviceOrGlobally()
    {
        var (engine, connMgr, _, _, _, _) = CreateSut(new AppSettings { AutoReconnectGloballyEnabled = true });
        await using var _ = engine;
        await engine.StartAsync();

        var disabledDevice = MakeHeadphones("bt-disabled", autoReconnect: false);
        engine.NotifyDeviceObserved(disabledDevice, availabilityJustTurnedOn: true);
        await Task.Delay(100);

        Assert.Empty(connMgr.AttemptCounts);
        Assert.Equal(ReconnectTrackingState.Disabled, engine.GetDeviceTrackingState(disabledDevice.DeviceId).State);

        // Now disable globally and notify an enabled device
        engine.ApplySettings(new AppSettings { AutoReconnectGloballyEnabled = false });
        var enabledDevice = MakeHeadphones("bt-enabled", autoReconnect: true);
        engine.NotifyDeviceObserved(enabledDevice, availabilityJustTurnedOn: true);
        await Task.Delay(100);

        Assert.Empty(connMgr.AttemptCounts);
    }

    [Fact]
    public async Task AutoReconnect_RetriesWithExponentialBackoff_AndStopsAtMaxRetries()
    {
        var settings = new AppSettings
        {
            AutoReconnectGloballyEnabled = true,
            RetryInitialDelaySeconds = 4,
            RetryBackoffMultiplier = 2.0,
            RetryMaxDelaySeconds = 12,
            MaxRetryCount = 3,
            ConnectionTimeoutSeconds = 5
        };

        var (engine, connMgr, _, historyRepo, _, clock) = CreateSut(settings);
        await using var _ = engine;

        var device = MakeHeadphones("bt-flaky");
        // Fail initial attempt + 3 retries (4 total attempts)
        for (int i = 0; i < 5; i++)
        {
            connMgr.EnqueueOutcome(device.DeviceId, ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.TimedOut,
                ConnectionMechanismType.CoreAudioBtKsProperty,
                "Device did not answer page"));
        }

        await engine.StartAsync();
        engine.NotifyDeviceObserved(device, availabilityJustTurnedOn: true);

        await WaitUntilAsync(() => engine.GetDeviceTrackingState(device.DeviceId).State == ReconnectTrackingState.MaxRetriesReached);

        Assert.Equal(ReconnectTrackingState.MaxRetriesReached, engine.GetDeviceTrackingState(device.DeviceId).State);
        Assert.Equal(4, connMgr.AttemptCounts[device.DeviceId]); // 1 initial + 3 retries
        Assert.Equal(
            [TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(12)],
            clock.RecordedDelays.ToArray());
        Assert.Contains(historyRepo.Entries, e => e.EventType == ConnectionEventType.RetryExhausted);
    }

    [Fact]
    public async Task AutoReconnect_StopsRetryingImmediately_WhenDeviceBecomesUnavailableOrDisabled()
    {
        var settings = new AppSettings
        {
            AutoReconnectGloballyEnabled = true,
            RetryInitialDelaySeconds = 60,
            MaxRetryCount = 5
        };

        var (engine, connMgr, _, _, _, clock) = CreateSut(settings);
        clock.ActualDelayPerCall = TimeSpan.FromSeconds(5); // Hold inside backoff delay
        await using var _ = engine;

        var device = MakeHeadphones("bt-leaving");
        connMgr.EnqueueOutcome(device.DeviceId, ConnectionAttemptOutcome.Failure(
            ConnectionAttemptResult.DeviceUnreachable,
            ConnectionMechanismType.CoreAudioBtKsProperty,
            "Out of range"));

        await engine.StartAsync();
        engine.NotifyDeviceObserved(device, availabilityJustTurnedOn: true);

        await WaitUntilAsync(() => engine.GetDeviceTrackingState(device.DeviceId).State == ReconnectTrackingState.BackoffWaiting);

        // Device disappears while waiting for backoff
        device.IsAvailable = false;
        engine.NotifyDeviceObserved(device);

        await WaitUntilAsync(() => engine.GetDeviceTrackingState(device.DeviceId).State == ReconnectTrackingState.Idle);

        Assert.Equal(1, connMgr.AttemptCounts[device.DeviceId]);
        Assert.Equal(ReconnectTrackingState.Idle, engine.GetDeviceTrackingState(device.DeviceId).State);
    }

    [Fact]
    public async Task AutoReconnect_PreventsDuplicateSimultaneousConnectionAttempts()
    {
        var (engine, connMgr, _, _, _, _) = CreateSut();
        connMgr.SimulatedConnectLatency = TimeSpan.FromMilliseconds(120);
        await using var _ = engine;

        var device = MakeHeadphones("bt-burst");
        await engine.StartAsync();

        // Fire 15 concurrent availability notifications rapidly
        Parallel.For(0, 15, _ => engine.NotifyDeviceObserved(device, availabilityJustTurnedOn: true));

        await WaitUntilAsync(() => engine.GetDeviceTrackingState(device.DeviceId).State == ReconnectTrackingState.Connected);

        Assert.Equal(1, connMgr.MaxObservedPerDeviceConcurrency);
        Assert.Equal(1, connMgr.AttemptCounts[device.DeviceId]);
    }

    [Fact]
    public async Task AutoReconnect_RespectsDevicePriorities_PrimaryDeviceFirst()
    {
        var settings = new AppSettings
        {
            AutoReconnectGloballyEnabled = true,
            MaxConcurrentConnections = 1 // Serialize to verify strict dispatch order
        };

        var (engine, connMgr, _, _, _, _) = CreateSut(settings);
        connMgr.SimulatedConnectLatency = TimeSpan.FromMilliseconds(30);
        await using var _ = engine;

        var low = MakeHeadphones("bt-low", priority: 90);
        var normal = MakeHeadphones("bt-normal", priority: 50);
        var primary = MakeHeadphones("bt-primary", priority: 1);

        // Register devices BEFORE starting engine so TriggerEvaluationPass orders them
        engine.NotifyDeviceObserved(low);
        engine.NotifyDeviceObserved(normal);
        engine.NotifyDeviceObserved(primary);

        await engine.StartAsync();

        await WaitUntilAsync(() => connMgr.AttemptOrder.Count == 3);

        Assert.Equal(["bt-primary", "bt-normal", "bt-low"], connMgr.AttemptOrder.ToArray());
    }

    [Fact]
    public async Task AutoReconnect_DoesNotRetry_WhenMechanismIsUnsupported()
    {
        var (engine, connMgr, _, historyRepo, _, _) = CreateSut(new AppSettings { MaxRetryCount = 5 });
        await using var _ = engine;

        var gamepad = new BluetoothDeviceInfo
        {
            DeviceId = "bt-classic-hid-gamepad",
            DeviceName = "Wireless Controller",
            DeviceType = BluetoothProtocolType.Classic,
            Category = BluetoothDeviceCategory.Gamepad,
            IsPaired = true,
            IsAvailable = true,
            AutoReconnectEnabled = true
        };

        connMgr.EnqueueOutcome(gamepad.DeviceId, ConnectionAttemptOutcome.Failure(
            ConnectionAttemptResult.UnsupportedMechanism,
            ConnectionMechanismType.Unsupported,
            "Windows does not expose host-initiated connect for Classic HID."));

        await engine.StartAsync();
        engine.NotifyDeviceObserved(gamepad, availabilityJustTurnedOn: true);

        await WaitUntilAsync(() => engine.GetDeviceTrackingState(gamepad.DeviceId).State == ReconnectTrackingState.Unsupported);

        Assert.Equal(1, connMgr.AttemptCounts[gamepad.DeviceId]);
        Assert.Equal(ReconnectTrackingState.Unsupported, engine.GetDeviceTrackingState(gamepad.DeviceId).State);
        Assert.Contains(historyRepo.Entries, e => e.EventType == ConnectionEventType.UnsupportedMechanism);
    }

    [Fact]
    public async Task ManualDisconnect_SuppressesImmediateAutoReconnect_UntilDeviceReturns()
    {
        var (engine, connMgr, _, _, _, _) = CreateSut();
        await using var _ = engine;
        await engine.StartAsync();

        var device = MakeHeadphones("bt-manual-disc");
        device.ConnectionState = ConnectionState.Connected;
        connMgr.SetVerifiedState(device.DeviceId, ConnectionState.Connected);
        engine.NotifyDeviceObserved(device);

        var discOutcome = await engine.ManualDisconnectAsync(device);
        Assert.True(discOutcome.IsDisconnectSuccess);
        Assert.Equal(ReconnectTrackingState.SuppressedByManualDisconnect, engine.GetDeviceTrackingState(device.DeviceId).State);

        // Observing the device still disconnected should NOT immediately fight user's manual disconnect
        device.ConnectionState = ConnectionState.Disconnected;
        engine.NotifyDeviceObserved(device);
        await Task.Delay(80);
        Assert.False(connMgr.AttemptCounts.ContainsKey(device.DeviceId));

        // Once the device leaves and later returns, auto-reconnect resumes cleanly
        device.IsAvailable = false;
        engine.NotifyDeviceObserved(device);
        device.IsAvailable = true;
        engine.NotifyDeviceObserved(device, availabilityJustTurnedOn: true);

        await WaitUntilAsync(() => engine.GetDeviceTrackingState(device.DeviceId).State == ReconnectTrackingState.Connected);
        Assert.Equal(1, connMgr.AttemptCounts[device.DeviceId]);
    }

    [Fact]
    public async Task RadioOffAndSystemSuspend_CancelRetries_AndResumeTriggersRecovery()
    {
        var (engine, connMgr, _, _, _, clock) = CreateSut(new AppSettings
        {
            RetryInitialDelaySeconds = 60,
            MaxRetryCount = 4
        });
        clock.ActualDelayPerCall = TimeSpan.FromSeconds(5);
        await using var _ = engine;

        var device = MakeHeadphones("bt-sleep-test");
        connMgr.EnqueueOutcome(device.DeviceId, ConnectionAttemptOutcome.Failure(
            ConnectionAttemptResult.TimedOut,
            ConnectionMechanismType.CoreAudioBtKsProperty,
            "Initial timeout"));
        connMgr.EnqueueOutcome(device.DeviceId, ConnectionAttemptOutcome.Connected(
            ConnectionMechanismType.CoreAudioBtKsProperty,
            "Connected after resume",
            TimeSpan.FromMilliseconds(10)));

        await engine.StartAsync();
        engine.NotifyDeviceObserved(device, availabilityJustTurnedOn: true);
        await WaitUntilAsync(() => engine.GetDeviceTrackingState(device.DeviceId).State == ReconnectTrackingState.BackoffWaiting);

        // Windows sleeps -> cancels pending retries
        engine.NotifySystemPowerChanged(SystemPowerMode.Suspend);
        await Task.Delay(60);

        // Windows resumes -> re-evaluates and connects
        clock.ActualDelayPerCall = TimeSpan.FromMilliseconds(5);
        engine.NotifySystemPowerChanged(SystemPowerMode.Resume);

        await WaitUntilAsync(() => engine.GetDeviceTrackingState(device.DeviceId).State == ReconnectTrackingState.Connected);
        Assert.Equal(ReconnectTrackingState.Connected, engine.GetDeviceTrackingState(device.DeviceId).State);
    }

    [Fact]
    public async Task UnverifiedOutcome_IsNeverTreatedAsSuccess()
    {
        var (engine, connMgr, _, _, _, _) = CreateSut(new AppSettings { MaxRetryCount = 0 });
        await using var _ = engine;

        var device = MakeHeadphones("bt-unverified");
        // Explicitly simulate an unverified Success flag (IsVerifiedConnected = false)
        connMgr.EnqueueOutcome(device.DeviceId, new ConnectionAttemptOutcome
        {
            Result = ConnectionAttemptResult.VerificationFailed,
            MechanismUsed = ConnectionMechanismType.CoreAudioBtKsProperty,
            IsVerifiedConnected = false,
            Message = "Driver accepted command but device did not confirm Connected."
        });

        await engine.StartAsync();
        var outcome = await engine.ManualConnectAsync(device);

        Assert.False(outcome.IsSuccess);
        Assert.NotEqual(ReconnectTrackingState.Connected, engine.GetDeviceTrackingState(device.DeviceId).State);
    }
}
