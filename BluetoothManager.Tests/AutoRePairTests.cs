using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Models;
using BluetoothManager.Infrastructure.Persistence;
using BluetoothManager.Services;
using BluetoothManager.Tests.Mocks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BluetoothManager.Tests;

public sealed class AutoRePairTests
{
    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(15);
        }
    }

    [Fact]
    public async Task AutoRePair_UnpairsOnDisconnect_PairsWhitelistedMac_IgnoresUnknown_AndStopsScanImmediately()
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
        var clock = new TestClock { ActualDelayPerCall = TimeSpan.FromMilliseconds(20) };
        var notif = new NotificationService(settingsSvc, new RecordingNotificationPresenter(), NullLogger<NotificationService>.Instance);
        var radioSvc = new BluetoothRadioService(radioCtrl, historyRepo, clock, NullLogger<BluetoothRadioService>.Instance);
        var engine = new AutoReconnectEngine(connMgr, deviceRepo, historyRepo, notif, clock, NullLogger<AutoReconnectEngine>.Instance);

        var ds4 = new BluetoothDeviceInfo
        {
            DeviceId = "Bluetooth#Bluetooth71:22:10:59:70:11-4c:47:6b:fe:94:7c",
            DeviceName = "Wireless Controller",
            DeviceType = BluetoothProtocolType.Classic,
            Category = BluetoothDeviceCategory.Gamepad,
            BluetoothAddress = "4C:47:6B:FE:94:7C",
            RawBluetoothAddress = 0x4C476BFE947C,
            IsPaired = true,
            IsAvailable = true,
            ConnectionState = ConnectionState.Connected
        };
        discovery.SeedPairedDevice(ds4);

        await using var service = new DeviceMonitoringService(
            discovery, pairing, connMgr, audio, radioSvc, engine, deviceRepo, historyRepo, settingsSvc, power, notif, clock,
            NullLogger<DeviceMonitoringService>.Instance);

        await service.StartAsync();

        // Enable Auto Unpair & Re-Pair AND assign a custom nickname/alias for DualShock 4
        await service.UpdateDevicePreferencesAsync(ds4.DeviceId, autoReconnectEnabled: false, priority: 10, localDisplayName: "PS4 Main Pad", autoRePairOnDisconnect: true);

        // Controller is connected -> listener MUST NOT scan
        Assert.False(service.IsAutoRePairListenerActive);
        Assert.False(pairing.IsScanning);
        Assert.Equal("PS4 Main Pad", service.GetDevice(ds4.DeviceId)?.EffectiveDisplayName);

        // Controller turns off (Connected -> Disconnected) -> automatically unpairs and starts listening
        var disconnected = ds4.Clone();
        disconnected.ConnectionState = ConnectionState.Disconnected;
        discovery.EmitUpdated(disconnected);

        await WaitUntilAsync(() => pairing.UnpairedDeviceIds.Contains(ds4.DeviceId) && service.IsAutoRePairListenerActive);
        Assert.Contains(ds4.DeviceId, pairing.UnpairedDeviceIds);
        Assert.True(service.IsAutoRePairListenerActive);

        // An unknown neighbor device appears in scan -> MUST be ignored completely
        pairing.EmitNearbyDiscovered(new DiscoveredNearbyDevice
        {
            DeviceId = "Bluetooth#Bluetooth71:22:10:59:70:11-aa:bb:cc:dd:ee:00",
            Name = "Stranger Speaker",
            BluetoothAddress = "AA:BB:CC:DD:EE:00",
            DeviceType = BluetoothProtocolType.Classic
        });
        await Task.Delay(50);
        Assert.Empty(pairing.PairedDeviceIds);

        // Now DualShock 4 enters Pairing Mode (SHARE+PS) with exact whitelisted MAC -> auto-pairs and STOPS scanning!
        pairing.EmitNearbyDiscovered(new DiscoveredNearbyDevice
        {
            DeviceId = ds4.DeviceId,
            Name = "Wireless Controller",
            BluetoothAddress = "4C:47:6B:FE:94:7C",
            RawBluetoothAddress = 0x4C476BFE947C,
            DeviceType = BluetoothProtocolType.Classic,
            Category = BluetoothDeviceCategory.Gamepad
        });

        await WaitUntilAsync(() => pairing.PairedDeviceIds.Contains(ds4.DeviceId) && !service.IsAutoRePairListenerActive);

        Assert.Single(pairing.PairedDeviceIds);
        Assert.Equal(ds4.DeviceId, pairing.PairedDeviceIds[0]);
        Assert.False(service.IsAutoRePairListenerActive);
        Assert.False(pairing.IsScanning);
        Assert.Equal("PS4 Main Pad", service.GetDevice(ds4.DeviceId)?.EffectiveDisplayName);
        Assert.Contains(historyRepo.Entries, e => e.EventType == ConnectionEventType.AutoUnpairedForRePair);
        Assert.Contains(historyRepo.Entries, e => e.EventType == ConnectionEventType.AutoRePaired);
    }

    [Fact]
    public async Task SqliteMigrationV3_PersistsAutoRePairOnDisconnectPreference()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "BtAutoRePairTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.db");

        try
        {
            var ctx = new SqliteDatabaseContext(dbPath, NullLogger<SqliteDatabaseContext>.Instance);
            var repo = new SqliteDeviceRepository(ctx);

            var dev = new BluetoothDeviceInfo
            {
                DeviceId = "bt-ds4",
                DeviceName = "Wireless Controller",
                DeviceType = BluetoothProtocolType.Classic,
                Category = BluetoothDeviceCategory.Gamepad,
                BluetoothAddress = "4C:47:6B:FE:94:7C",
                AutoRePairOnDisconnect = false,
                FirstSeen = DateTimeOffset.UtcNow,
                LastSeen = DateTimeOffset.UtcNow
            };

            await repo.UpsertAsync(dev);
            await repo.UpdatePreferencesAsync("bt-ds4", autoReconnectEnabled: false, priority: 10, localDisplayName: "PS4 Pad", autoRePairOnDisconnect: true);

            var loaded = await repo.GetByIdAsync("bt-ds4");
            Assert.NotNull(loaded);
            Assert.True(loaded!.AutoRePairOnDisconnect);
            Assert.Equal("PS4 Pad", loaded.LocalDisplayName);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task AutoRePair_TriggersAfterBluetoothRadioOffThenOn_AndNeverUnpairsWhileRadioOff()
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
        var clock = new TestClock { ActualDelayPerCall = TimeSpan.FromMilliseconds(20) };
        var notif = new NotificationService(settingsSvc, new RecordingNotificationPresenter(), NullLogger<NotificationService>.Instance);
        var radioSvc = new BluetoothRadioService(radioCtrl, historyRepo, clock, NullLogger<BluetoothRadioService>.Instance);
        var engine = new AutoReconnectEngine(connMgr, deviceRepo, historyRepo, notif, clock, NullLogger<AutoReconnectEngine>.Instance);

        var ds4 = new BluetoothDeviceInfo
        {
            DeviceId = "Bluetooth#Bluetooth71:22:10:59:70:11-4c:47:6b:fe:94:7c",
            DeviceName = "Wireless Controller",
            DeviceType = BluetoothProtocolType.Classic,
            Category = BluetoothDeviceCategory.Gamepad,
            BluetoothAddress = "4C:47:6B:FE:94:7C",
            RawBluetoothAddress = 0x4C476BFE947C,
            IsPaired = true,
            IsAvailable = true,
            ConnectionState = ConnectionState.Connected
        };
        discovery.SeedPairedDevice(ds4);

        await using var service = new DeviceMonitoringService(
            discovery, pairing, connMgr, audio, radioSvc, engine, deviceRepo, historyRepo, settingsSvc, power, notif, clock,
            NullLogger<DeviceMonitoringService>.Instance);

        await service.StartAsync();
        await service.UpdateDevicePreferencesAsync(ds4.DeviceId, false, 10, "Ps4", autoRePairOnDisconnect: true);

        // User turns Bluetooth radio OFF -> controller disconnects, must NOT fail trying to unpair while radio is OFF
        var staleAfterRadioOff = ds4.Clone();
        staleAfterRadioOff.ConnectionState = ConnectionState.Disconnected;
        discovery.SeedPairedDevice(staleAfterRadioOff);
        radioCtrl.SimulateExternalChange(BluetoothRadioState.Off);
        await Task.Delay(80);
        Assert.Empty(pairing.UnpairedDeviceIds);
        Assert.False(service.IsAutoRePairListenerActive);

        // Turn radio back ON -> refresh discovers stale Paired + Disconnected PS4 -> MUST automatically unpair and start listener!
        radioCtrl.SimulateExternalChange(BluetoothRadioState.On);

        await WaitUntilAsync(() => pairing.UnpairedDeviceIds.Contains(ds4.DeviceId) && service.IsAutoRePairListenerActive);

        Assert.Contains(ds4.DeviceId, pairing.UnpairedDeviceIds);
        Assert.True(service.IsAutoRePairListenerActive);
    }

    [Fact]
    public async Task AutoRePair_TriggersOnManualDisconnect_DongleReplug_SleepResume_AppRestart_AndRetriesTransientUnpair()
    {
        // 1. Manual Disconnect triggers Auto-Unpair + listener even if first Unpair attempt fails transiently
        var discovery = new MockBluetoothDiscovery();
        var pairing = new StubBluetoothPairingService { FailFirstNUnpairs = 1 };
        var connMgr = new MockBluetoothConnectionManager();
        var audio = new MockAudioEndpointService();
        var radioCtrl = new MockBluetoothRadioController();
        var deviceRepo = new InMemoryDeviceRepository();
        var historyRepo = new InMemoryHistoryRepository();
        var settingsSvc = new InMemoryAppSettingsService();
        var power = new MockSystemPowerMonitor();
        var clock = new TestClock { ActualDelayPerCall = TimeSpan.FromMilliseconds(15) };
        var notif = new NotificationService(settingsSvc, new RecordingNotificationPresenter(), NullLogger<NotificationService>.Instance);
        var radioSvc = new BluetoothRadioService(radioCtrl, historyRepo, clock, NullLogger<BluetoothRadioService>.Instance);
        var engine = new AutoReconnectEngine(connMgr, deviceRepo, historyRepo, notif, clock, NullLogger<AutoReconnectEngine>.Instance);

        var ds4 = new BluetoothDeviceInfo
        {
            DeviceId = "Bluetooth#Bluetooth71:22:10:59:70:11-4c:47:6b:fe:94:7c",
            DeviceName = "Wireless Controller",
            DeviceType = BluetoothProtocolType.Classic,
            Category = BluetoothDeviceCategory.Gamepad,
            BluetoothAddress = "4C:47:6B:FE:94:7C",
            RawBluetoothAddress = 0x4C476BFE947C,
            IsPaired = true,
            IsAvailable = true,
            ConnectionState = ConnectionState.Connected
        };
        discovery.SeedPairedDevice(ds4);

        await using var service = new DeviceMonitoringService(
            discovery, pairing, connMgr, audio, radioSvc, engine, deviceRepo, historyRepo, settingsSvc, power, notif, clock,
            NullLogger<DeviceMonitoringService>.Instance);

        await service.StartAsync();
        await service.UpdateDevicePreferencesAsync(ds4.DeviceId, false, 10, "Ps4", autoRePairOnDisconnect: true);

        // Manual disconnect button in app
        var disconnected = ds4.Clone();
        disconnected.ConnectionState = ConnectionState.Disconnected;
        discovery.SeedPairedDevice(disconnected);
        var discOutcome = await service.DisconnectDeviceAsync(ds4.DeviceId);
        Assert.True(discOutcome.IsDisconnectSuccess);

        await WaitUntilAsync(() => pairing.UnpairedDeviceIds.Contains(ds4.DeviceId) && service.IsAutoRePairListenerActive);
        Assert.True(pairing.UnpairAttemptCount >= 2); // Retried after transient failure
        Assert.Contains(ds4.DeviceId, pairing.UnpairedDeviceIds);
        Assert.True(service.IsAutoRePairListenerActive);

        // 2. USB Dongle unplugged -> replugged while PS4 is still Paired + Disconnected in Windows
        pairing.UnpairedDeviceIds.Clear();
        radioCtrl.SimulateExternalChange(BluetoothRadioState.NotPresent, adapterAvailable: false);
        await Task.Delay(50);
        Assert.False(service.IsAutoRePairListenerActive);

        radioCtrl.SimulateExternalChange(BluetoothRadioState.On, adapterAvailable: true);
        await WaitUntilAsync(() => pairing.UnpairedDeviceIds.Contains(ds4.DeviceId) && service.IsAutoRePairListenerActive);
        Assert.Contains(ds4.DeviceId, pairing.UnpairedDeviceIds);
        Assert.True(service.IsAutoRePairListenerActive);

        // 3. Windows Sleep -> Resume while PS4 is Paired + Disconnected in Windows
        pairing.UnpairedDeviceIds.Clear();
        power.Emit(SystemPowerMode.Suspend);
        await Task.Delay(50);
        Assert.False(service.IsAutoRePairListenerActive);

        power.Emit(SystemPowerMode.Resume);
        await WaitUntilAsync(() => pairing.UnpairedDeviceIds.Contains(ds4.DeviceId) && service.IsAutoRePairListenerActive);
        Assert.Contains(ds4.DeviceId, pairing.UnpairedDeviceIds);
        Assert.True(service.IsAutoRePairListenerActive);

        // 4. Fresh app restart while PS4 is already Paired + Disconnected in Windows
        var pairingRestart = new StubBluetoothPairingService();
        await using var restartedService = new DeviceMonitoringService(
            discovery, pairingRestart, connMgr, audio, radioSvc, engine, deviceRepo, historyRepo, settingsSvc, power, notif, clock,
            NullLogger<DeviceMonitoringService>.Instance);

        await restartedService.StartAsync();
        await WaitUntilAsync(() => pairingRestart.UnpairedDeviceIds.Contains(ds4.DeviceId) && restartedService.IsAutoRePairListenerActive);
        Assert.Contains(ds4.DeviceId, pairingRestart.UnpairedDeviceIds);
        Assert.True(restartedService.IsAutoRePairListenerActive);
    }
}
