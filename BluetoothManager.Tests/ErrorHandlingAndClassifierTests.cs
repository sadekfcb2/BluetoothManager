using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Models;
using BluetoothManager.Infrastructure.Bluetooth;
using BluetoothManager.Services;
using BluetoothManager.Tests.Mocks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BluetoothManager.Tests;

public sealed class ErrorHandlingAndClassifierTests
{
    [Theory]
    [InlineData(0xAABBCCDDEEFFUL, "AA:BB:CC:DD:EE:FF")]
    [InlineData(0x001122334455UL, "00:11:22:33:44:55")]
    [InlineData(0UL, "")]
    public void FormatAndParseBluetoothAddress_RoundTripsAccurately(ulong raw, string expected)
    {
        var formatted = BluetoothDeviceClassifier.FormatBluetoothAddress(raw);
        Assert.Equal(expected, formatted);
        Assert.Equal(raw, BluetoothDeviceClassifier.ParseBluetoothAddress(formatted));
    }

    [Theory]
    [InlineData("Sony WH-1000XM5", true, BluetoothDeviceCategory.Headphones)]
    [InlineData("JBL Charge 5 Speaker", true, BluetoothDeviceCategory.Speaker)]
    [InlineData("Jabra Evolve Headset", true, BluetoothDeviceCategory.Headset)]
    [InlineData("Wireless Controller", false, BluetoothDeviceCategory.Gamepad)]
    [InlineData("MX Master 3S Mouse", false, BluetoothDeviceCategory.Mouse)]
    [InlineData("Keychron K3 Keyboard", false, BluetoothDeviceCategory.Keyboard)]
    public void ClassifyClassic_IdentifiesCommonCategories(string name, bool hasAudio, BluetoothDeviceCategory expected)
    {
        var category = BluetoothDeviceClassifier.ClassifyClassic(null, hasAudio, null, name);
        Assert.Equal(expected, category);
    }

    [Fact]
    public async Task AutoReconnect_StopsWithoutSpinning_OnPermissionDeniedOrRadioUnavailable()
    {
        var connMgr = new MockBluetoothConnectionManager { SimulatedConnectLatency = TimeSpan.FromMilliseconds(5) };
        var deviceRepo = new InMemoryDeviceRepository();
        var historyRepo = new InMemoryHistoryRepository();
        var settingsSvc = new InMemoryAppSettingsService();
        var notif = new NotificationService(settingsSvc, new RecordingNotificationPresenter(), NullLogger<NotificationService>.Instance);
        var clock = new TestClock { ActualDelayPerCall = TimeSpan.FromMilliseconds(2) };

        await using var engine = new AutoReconnectEngine(
            connMgr, deviceRepo, historyRepo, notif, clock, NullLogger<AutoReconnectEngine>.Instance);
        engine.ApplySettings(new AppSettings { MaxRetryCount = 5, AutoReconnectGloballyEnabled = true });

        var device = new BluetoothDeviceInfo
        {
            DeviceId = "ble-denied",
            DeviceName = "Restricted Sensor",
            DeviceType = BluetoothProtocolType.LowEnergy,
            IsPaired = true,
            IsAvailable = true,
            AutoReconnectEnabled = true
        };

        connMgr.EnqueueOutcome(device.DeviceId, ConnectionAttemptOutcome.Failure(
            ConnectionAttemptResult.PermissionDenied,
            ConnectionMechanismType.WinRtBleGattSession,
            "Access denied by Windows privacy policy"));

        await engine.StartAsync();
        engine.NotifyDeviceObserved(device, availabilityJustTurnedOn: true);

        await Task.Delay(150);

        // Must attempt once and stop (no wasted retries on permission denied)
        Assert.Equal(1, connMgr.AttemptCounts[device.DeviceId]);
        Assert.Empty(clock.RecordedDelays);
    }

    [Fact]
    public async Task UnexpectedDisconnection_LogsEventAndTriggersAutoReconnect()
    {
        var discovery = new MockBluetoothDiscovery();
        var connMgr = new MockBluetoothConnectionManager { SimulatedConnectLatency = TimeSpan.FromMilliseconds(10) };
        var audio = new MockAudioEndpointService();
        var radioCtrl = new MockBluetoothRadioController();
        var deviceRepo = new InMemoryDeviceRepository();
        var historyRepo = new InMemoryHistoryRepository();
        var settingsSvc = new InMemoryAppSettingsService();
        var power = new MockSystemPowerMonitor();
        var clock = new TestClock { ActualDelayPerCall = TimeSpan.FromMilliseconds(5) };
        var presenter = new RecordingNotificationPresenter();
        var notif = new NotificationService(settingsSvc, presenter, NullLogger<NotificationService>.Instance);
        var radioSvc = new BluetoothRadioService(radioCtrl, historyRepo, clock, NullLogger<BluetoothRadioService>.Instance);
        var engine = new AutoReconnectEngine(connMgr, deviceRepo, historyRepo, notif, clock, NullLogger<AutoReconnectEngine>.Instance);

        var container = Guid.NewGuid();
        discovery.SeedPairedDevice(new BluetoothDeviceInfo
        {
            DeviceId = "audio-drop",
            DeviceName = "AirPods Pro",
            DeviceType = BluetoothProtocolType.Classic,
            Category = BluetoothDeviceCategory.Headphones,
            ContainerId = container,
            HasAudioEndpoint = true,
            IsPaired = true,
            IsAvailable = true,
            ConnectionState = ConnectionState.Connected
        });

        await using var monitor = new DeviceMonitoringService(
            discovery, new StubBluetoothPairingService(), connMgr, audio, radioSvc, engine, deviceRepo, historyRepo, settingsSvc, power, notif, clock,
            NullLogger<DeviceMonitoringService>.Instance);

        await monitor.StartAsync();
        await monitor.UpdateDevicePreferencesAsync("audio-drop", autoReconnectEnabled: true, priority: 1, localDisplayName: null);

        // Simulate unexpected audio endpoint unplug (device dropped while radio is still ON)
        connMgr.SetVerifiedState("audio-drop", ConnectionState.Disconnected);
        audio.EmitEndpointChanged(new AudioEndpointInfo
        {
            EndpointId = "ep-1",
            ContainerId = container,
            FriendlyName = "AirPods Pro Stereo",
            IsActive = false,
            IsUnplugged = true,
            IsBluetoothAudioEndpoint = true
        });

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while ((!connMgr.AttemptCounts.TryGetValue("audio-drop", out var count) || count < 1) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Contains(historyRepo.Entries, e => e.EventType == ConnectionEventType.UnexpectedDisconnection);
        Assert.True(connMgr.AttemptCounts.TryGetValue("audio-drop", out var attempts) && attempts >= 1);
    }
}
