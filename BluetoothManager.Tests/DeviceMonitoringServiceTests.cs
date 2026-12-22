using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Models;
using BluetoothManager.Services;
using BluetoothManager.Tests.Mocks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BluetoothManager.Tests;

public sealed class DeviceMonitoringServiceTests
{
    [Fact]
    public async Task StartAsync_MergesSavedPreferencesWithLiveDiscoveredDevices_AndPreservesLocalName()
    {
        var discovery = new MockBluetoothDiscovery();
        var connMgr = new MockBluetoothConnectionManager();
        var audio = new MockAudioEndpointService();
        var radioCtrl = new MockBluetoothRadioController();
        var deviceRepo = new InMemoryDeviceRepository();
        var historyRepo = new InMemoryHistoryRepository();
        var settingsSvc = new InMemoryAppSettingsService();
        var power = new MockSystemPowerMonitor();
        var clock = new TestClock();
        var presenter = new RecordingNotificationPresenter();
        var notif = new NotificationService(settingsSvc, presenter, NullLogger<NotificationService>.Instance);
        var radioSvc = new BluetoothRadioService(radioCtrl, historyRepo, clock, NullLogger<BluetoothRadioService>.Instance);
        var engine = new AutoReconnectEngine(connMgr, deviceRepo, historyRepo, notif, clock, NullLogger<AutoReconnectEngine>.Instance);

        // Pre-saved user profile in DB
        await deviceRepo.UpsertAsync(new BluetoothDeviceInfo
        {
            DeviceId = "dev-1",
            DeviceName = "WH-1000XM5",
            LocalDisplayName = "My Studio Headphones",
            AutoReconnectEnabled = true,
            Priority = 1,
            DeviceType = BluetoothProtocolType.Classic,
            FirstSeen = clock.UtcNow.AddDays(-10),
            LastSeen = clock.UtcNow.AddHours(-2)
        });

        // Live Windows paired discovery returns OS name
        discovery.SeedPairedDevice(new BluetoothDeviceInfo
        {
            DeviceId = "dev-1",
            DeviceName = "WH-1000XM5",
            DeviceType = BluetoothProtocolType.Classic,
            Category = BluetoothDeviceCategory.Headphones,
            BluetoothAddress = "AA:BB:CC:DD:EE:01",
            IsPaired = true,
            IsAvailable = true,
            HasAudioEndpoint = true,
            ConnectionState = ConnectionState.Connected
        });

        await using var service = new DeviceMonitoringService(
            discovery, new StubBluetoothPairingService(), connMgr, audio, radioSvc, engine, deviceRepo, historyRepo, settingsSvc, power, notif, clock,
            NullLogger<DeviceMonitoringService>.Instance);

        await service.StartAsync();

        var merged = service.GetDevice("dev-1");
        Assert.NotNull(merged);
        Assert.Equal("My Studio Headphones", merged!.EffectiveDisplayName);
        Assert.Equal(1, merged.Priority);
        Assert.True(merged.AutoReconnectEnabled);
        Assert.Equal(ConnectionState.Connected, merged.ConnectionState);
    }

    [Fact]
    public async Task BleAdvertisementAssist_OnlyWatchesDisconnectedAutoReconnectBleDevices()
    {
        var discovery = new MockBluetoothDiscovery();
        var connMgr = new MockBluetoothConnectionManager();
        var audio = new MockAudioEndpointService();
        var radioCtrl = new MockBluetoothRadioController();
        var deviceRepo = new InMemoryDeviceRepository();
        var historyRepo = new InMemoryHistoryRepository();
        var settingsSvc = new InMemoryAppSettingsService();
        var power = new MockSystemPowerMonitor();
        var clock = new TestClock();
        var notif = new NotificationService(settingsSvc, new RecordingNotificationPresenter(), NullLogger<NotificationService>.Instance);
        var radioSvc = new BluetoothRadioService(radioCtrl, historyRepo, clock, NullLogger<BluetoothRadioService>.Instance);
        var engine = new AutoReconnectEngine(connMgr, deviceRepo, historyRepo, notif, clock, NullLogger<AutoReconnectEngine>.Instance);

        discovery.SeedPairedDevice(new BluetoothDeviceInfo
        {
            DeviceId = "ble-mouse",
            DeviceName = "MX Master 3S",
            DeviceType = BluetoothProtocolType.LowEnergy,
            RawBluetoothAddress = 0x112233445566,
            BluetoothAddress = "11:22:33:44:55:66",
            IsPaired = true,
            IsAvailable = false,
            ConnectionState = ConnectionState.Disconnected
        });

        await using var service = new DeviceMonitoringService(
            discovery, new StubBluetoothPairingService(), connMgr, audio, radioSvc, engine, deviceRepo, historyRepo, settingsSvc, power, notif, clock,
            NullLogger<DeviceMonitoringService>.Instance);

        await service.StartAsync();

        // Initially AutoReconnect is false -> BLE passive watcher MUST stay off to save battery
        Assert.False(discovery.BleAssistEnabled);
        Assert.Empty(discovery.BleAssistTargets);

        // Enable AutoReconnect -> BLE passive watcher activates for exact device address
        await service.UpdateDevicePreferencesAsync("ble-mouse", autoReconnectEnabled: true, priority: 10, localDisplayName: null);
        Assert.True(discovery.BleAssistEnabled);
        Assert.Contains(0x112233445566UL, discovery.BleAssistTargets);

        // Turn Bluetooth radio OFF -> BLE passive watcher stops immediately
        radioCtrl.SimulateExternalChange(BluetoothRadioState.Off);
        Assert.False(discovery.BleAssistEnabled);
    }

    [Fact]
    public async Task RemoveLocalDeviceProfile_RemovesFromAppStore_WithoutTouchingPairing()
    {
        var discovery = new MockBluetoothDiscovery();
        var connMgr = new MockBluetoothConnectionManager();
        var audio = new MockAudioEndpointService();
        var radioCtrl = new MockBluetoothRadioController();
        var deviceRepo = new InMemoryDeviceRepository();
        var historyRepo = new InMemoryHistoryRepository();
        var settingsSvc = new InMemoryAppSettingsService();
        var power = new MockSystemPowerMonitor();
        var clock = new TestClock();
        var notif = new NotificationService(settingsSvc, new RecordingNotificationPresenter(), NullLogger<NotificationService>.Instance);
        var radioSvc = new BluetoothRadioService(radioCtrl, historyRepo, clock, NullLogger<BluetoothRadioService>.Instance);
        var engine = new AutoReconnectEngine(connMgr, deviceRepo, historyRepo, notif, clock, NullLogger<AutoReconnectEngine>.Instance);

        discovery.SeedPairedDevice(new BluetoothDeviceInfo
        {
            DeviceId = "dev-remove",
            DeviceName = "JBL Flip",
            IsPaired = true,
            IsAvailable = false,
            ConnectionState = ConnectionState.Disconnected
        });

        await using var service = new DeviceMonitoringService(
            discovery, new StubBluetoothPairingService(), connMgr, audio, radioSvc, engine, deviceRepo, historyRepo, settingsSvc, power, notif, clock,
            NullLogger<DeviceMonitoringService>.Instance);

        await service.StartAsync();
        Assert.NotNull(service.GetDevice("dev-remove"));

        await service.RemoveLocalDeviceProfileAsync("dev-remove");

        Assert.Null(service.GetDevice("dev-remove"));
        Assert.Null(await deviceRepo.GetByIdAsync("dev-remove"));
    }

    [Fact]
    public async Task BluetoothRadioService_HandlesExternalChangesAndPermissionDenial()
    {
        var radioCtrl = new MockBluetoothRadioController { DenyTogglePermission = true };
        var historyRepo = new InMemoryHistoryRepository();
        var clock = new TestClock();
        await using var radioSvc = new BluetoothRadioService(radioCtrl, historyRepo, clock, NullLogger<BluetoothRadioService>.Instance);

        var initial = await radioSvc.StartAsync();
        Assert.Equal(BluetoothRadioState.On, initial.State);

        var (success, message) = await radioSvc.SetEnabledAsync(false);
        Assert.False(success);
        Assert.Contains("Permission denied", message, StringComparison.OrdinalIgnoreCase);

        BluetoothRadioState? observed = null;
        radioSvc.RadioStateChanged += (_, e) => observed = e.CurrentStatus.State;

        radioCtrl.SimulateExternalChange(BluetoothRadioState.Off);
        Assert.Equal(BluetoothRadioState.Off, observed);
        Assert.Equal(BluetoothRadioState.Off, radioSvc.CurrentStatus.State);
    }

    [Fact]
    public async Task RadioToggleOffThenOn_SuppressesFalseUnexpectedDisconnectionAlert()
    {
        var discovery = new MockBluetoothDiscovery();
        var connMgr = new MockBluetoothConnectionManager();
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

        var controller = new BluetoothDeviceInfo
        {
            DeviceId = "Bluetooth#Bluetooth71:22:10:59:70:11-4c:47:6b:fe:94:7c",
            DeviceName = "Wireless Controller",
            DeviceType = BluetoothProtocolType.Classic,
            Category = BluetoothDeviceCategory.Gamepad,
            BluetoothAddress = "4C:47:6B:FE:94:7C",
            IsPaired = true,
            IsAvailable = true,
            ConnectionState = ConnectionState.Connected
        };
        discovery.SeedPairedDevice(controller);

        await using var service = new DeviceMonitoringService(
            discovery, new StubBluetoothPairingService(), connMgr, audio, radioSvc, engine, deviceRepo, historyRepo, settingsSvc, power, notif, clock,
            NullLogger<DeviceMonitoringService>.Instance);

        await service.StartAsync();

        // Simulate user toggling Bluetooth Off then quickly On
        radioCtrl.SimulateExternalChange(BluetoothRadioState.Off);
        radioCtrl.SimulateExternalChange(BluetoothRadioState.On);

        // Simulate delayed Windows watcher event reporting Disconnected right after radio turned back On
        var delayedDisconnect = controller.Clone();
        delayedDisconnect.ConnectionState = ConnectionState.Disconnected;
        discovery.EmitUpdated(delayedDisconnect);
        await Task.Delay(80);

        Assert.DoesNotContain(historyRepo.Entries, e => e.EventType == ConnectionEventType.UnexpectedDisconnection);
        Assert.DoesNotContain(presenter.Notifications, n => n.Message.Contains("unexpectedly", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RefreshDevices_DeduplicatesGhostEntryFromOldHistoricalAdapter()
    {
        var discovery = new MockBluetoothDiscovery();
        var connMgr = new MockBluetoothConnectionManager();
        var audio = new MockAudioEndpointService();
        var radioCtrl = new MockBluetoothRadioController();
        var deviceRepo = new InMemoryDeviceRepository();
        var historyRepo = new InMemoryHistoryRepository();
        var settingsSvc = new InMemoryAppSettingsService();
        var power = new MockSystemPowerMonitor();
        var clock = new TestClock();
        var notif = new NotificationService(settingsSvc, new RecordingNotificationPresenter(), NullLogger<NotificationService>.Instance);
        var radioSvc = new BluetoothRadioService(radioCtrl, historyRepo, clock, NullLogger<BluetoothRadioService>.Instance);
        var engine = new AutoReconnectEngine(connMgr, deviceRepo, historyRepo, notif, clock, NullLogger<AutoReconnectEngine>.Instance);

        // Saved stale record from a different old USB Bluetooth dongle for the same remote controller MAC
        await deviceRepo.UpsertAsync(new BluetoothDeviceInfo
        {
            DeviceId = "Bluetooth#Bluetooth71:22:00:58:70:51-4c:47:6b:fe:94:7c",
            DeviceName = "Wireless Controller",
            BluetoothAddress = "4C:47:6B:FE:94:7C",
            DeviceType = BluetoothProtocolType.Classic,
            Category = BluetoothDeviceCategory.Gamepad,
            FirstSeen = clock.UtcNow.AddDays(-2),
            LastSeen = clock.UtcNow.AddDays(-1)
        });

        // Live discovery on the active adapter returns the real current AEP for the same controller MAC
        discovery.SeedPairedDevice(new BluetoothDeviceInfo
        {
            DeviceId = "Bluetooth#Bluetooth71:22:10:59:70:11-4c:47:6b:fe:94:7c",
            DeviceName = "Wireless Controller",
            BluetoothAddress = "4C:47:6B:FE:94:7C",
            DeviceType = BluetoothProtocolType.Classic,
            Category = BluetoothDeviceCategory.Gamepad,
            IsPaired = true,
            IsAvailable = true,
            ConnectionState = ConnectionState.Disconnected
        });

        await using var service = new DeviceMonitoringService(
            discovery, new StubBluetoothPairingService(), connMgr, audio, radioSvc, engine, deviceRepo, historyRepo, settingsSvc, power, notif, clock,
            NullLogger<DeviceMonitoringService>.Instance);

        await service.StartAsync();

        var devices = service.GetDevicesSnapshot();
        Assert.Single(devices);
        Assert.Equal("Bluetooth#Bluetooth71:22:10:59:70:11-4c:47:6b:fe:94:7c", devices[0].DeviceId);
    }

    [Fact]
    public async Task UnpairAndDeleteDevice_UnpairsFromWindowsAndDeletesLocalRecord()
    {
        var discovery = new MockBluetoothDiscovery();
        var pairing = new StubBluetoothPairingService();
        var connMgr = new MockBluetoothConnectionManager();
        var audio = new MockAudioEndpointService();
        var radioCtrl = new MockBluetoothRadioController();
        var deviceRepo = new InMemoryDeviceRepository();
        var historyRepo = new InMemoryHistoryRepository();
        var settingsSvc = new InMemoryAppSettingsService();
        var power = new MockSystemPowerMonitor();
        var clock = new TestClock();
        var notif = new NotificationService(settingsSvc, new RecordingNotificationPresenter(), NullLogger<NotificationService>.Instance);
        var radioSvc = new BluetoothRadioService(radioCtrl, historyRepo, clock, NullLogger<BluetoothRadioService>.Instance);
        var engine = new AutoReconnectEngine(connMgr, deviceRepo, historyRepo, notif, clock, NullLogger<AutoReconnectEngine>.Instance);

        discovery.SeedPairedDevice(new BluetoothDeviceInfo
        {
            DeviceId = "bt-to-delete",
            DeviceName = "Old Headset",
            BluetoothAddress = "AA:BB:CC:DD:EE:99",
            RawBluetoothAddress = 0xAABBCCDDEE99,
            IsPaired = true,
            IsAvailable = true,
            ConnectionState = ConnectionState.Connected
        });

        await using var service = new DeviceMonitoringService(
            discovery, pairing, connMgr, audio, radioSvc, engine, deviceRepo, historyRepo, settingsSvc, power, notif, clock,
            NullLogger<DeviceMonitoringService>.Instance);

        await service.StartAsync();

        var outcome = await service.UnpairAndDeleteDeviceAsync("bt-to-delete");

        Assert.True(outcome.IsSuccess);
        Assert.True(outcome.WindowsUnpaired);
        Assert.True(outcome.LocalProfileRemoved);
        Assert.Contains("bt-to-delete", pairing.UnpairedDeviceIds);
        Assert.Null(service.GetDevice("bt-to-delete"));
        Assert.Null(await deviceRepo.GetByIdAsync("bt-to-delete"));
        Assert.Contains(historyRepo.Entries, e => e.EventType == ConnectionEventType.DeviceUnpaired && e.Result == "Unpaired");
    }

    [Fact]
    public async Task UnpairAndDeleteDevice_DoesNotDeleteLocalRecord_WhenWindowsDeniesUnpair()
    {
        var discovery = new MockBluetoothDiscovery();
        var pairing = new StubBluetoothPairingService { FailUnpair = true };
        var connMgr = new MockBluetoothConnectionManager();
        var audio = new MockAudioEndpointService();
        var radioCtrl = new MockBluetoothRadioController();
        var deviceRepo = new InMemoryDeviceRepository();
        var historyRepo = new InMemoryHistoryRepository();
        var settingsSvc = new InMemoryAppSettingsService();
        var power = new MockSystemPowerMonitor();
        var clock = new TestClock();
        var notif = new NotificationService(settingsSvc, new RecordingNotificationPresenter(), NullLogger<NotificationService>.Instance);
        var radioSvc = new BluetoothRadioService(radioCtrl, historyRepo, clock, NullLogger<BluetoothRadioService>.Instance);
        var engine = new AutoReconnectEngine(connMgr, deviceRepo, historyRepo, notif, clock, NullLogger<AutoReconnectEngine>.Instance);

        discovery.SeedPairedDevice(new BluetoothDeviceInfo
        {
            DeviceId = "bt-protected",
            DeviceName = "Protected Device",
            IsPaired = true,
            IsAvailable = true,
            ConnectionState = ConnectionState.Disconnected
        });

        await using var service = new DeviceMonitoringService(
            discovery, pairing, connMgr, audio, radioSvc, engine, deviceRepo, historyRepo, settingsSvc, power, notif, clock,
            NullLogger<DeviceMonitoringService>.Instance);

        await service.StartAsync();

        var outcome = await service.UnpairAndDeleteDeviceAsync("bt-protected");

        Assert.False(outcome.IsSuccess);
        Assert.NotNull(service.GetDevice("bt-protected"));
        Assert.NotNull(await deviceRepo.GetByIdAsync("bt-protected"));
    }
}
