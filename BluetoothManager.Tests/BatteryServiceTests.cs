using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Models;
using BluetoothManager.Infrastructure.Bluetooth;
using BluetoothManager.Services;
using BluetoothManager.Tests.Mocks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BluetoothManager.Tests;

public sealed class BatteryServiceTests
{
    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(15);
        }
    }

    [Theory]
    [InlineData(@"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&09CC\8&28631753&0&4C476BFE947C_C00000000", 0x054C, 0x09CC)]
    [InlineData(@"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002057E_PID&2009\9&123456&0&0000", 0x057E, 0x2009)]
    [InlineData(@"\\?\HID#VID_054C&PID_0CE6#8&1234&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}", 0x054C, 0x0CE6)]
    public void TryExtractVidPid_ParsesBluetoothAndStandardHidStrings(string id, ushort expectedVid, ushort expectedPid)
    {
        Assert.True(HidBatteryReportParser.TryExtractVidPid(id, out var vid, out var pid));
        Assert.Equal(expectedVid, vid);
        Assert.Equal(expectedPid, pid);
        Assert.True(HidBatteryReportParser.IsSupportedGamepad(vid, pid));
    }

    [Fact]
    public void HidBatteryReportParser_ParsesDualShock4BluetoothReport11_AndIgnoresShortReport01()
    {
        var now = DateTimeOffset.UtcNow;

        // Short BT report 0x01 (10 bytes) has NO battery field -> MUST return null
        var shortBt = new byte[10];
        shortBt[0] = 0x01;
        Assert.Null(HidBatteryReportParser.TryParseGamepadBattery(0x054C, 0x09CC, shortBt, now));

        // Full BT report 0x11 (78 bytes), discharging at raw level 8 -> 85%
        var ds4Discharging = new byte[78];
        ds4Discharging[0] = 0x11;
        ds4Discharging[32] = 0x08; // cable=0, level=8
        var reading1 = HidBatteryReportParser.TryParseGamepadBattery(0x054C, 0x09CC, ds4Discharging, now);
        Assert.NotNull(reading1);
        Assert.Equal(85, reading1!.Percentage);
        Assert.False(reading1.IsCharging);
        Assert.Equal(BatteryReadingSource.HidGamepadReport, reading1.Source);

        // Full BT report 0x11, charging at raw level 6 -> 60%, IsCharging = true
        var ds4Charging = new byte[78];
        ds4Charging[0] = 0x11;
        ds4Charging[32] = 0x16; // cable=1 (0x10), level=6
        var reading2 = HidBatteryReportParser.TryParseGamepadBattery(0x054C, 0x09CC, ds4Charging, now);
        Assert.NotNull(reading2);
        Assert.Equal(60, reading2!.Percentage);
        Assert.True(reading2.IsCharging);

        // Full BT report 0x11, plugged in and full (raw level 11) -> 100%, IsCharging = false
        var ds4Full = new byte[78];
        ds4Full[0] = 0x11;
        ds4Full[32] = 0x1B; // cable=1, level=11
        var reading3 = HidBatteryReportParser.TryParseGamepadBattery(0x054C, 0x09CC, ds4Full, now);
        Assert.NotNull(reading3);
        Assert.Equal(100, reading3!.Percentage);
        Assert.False(reading3.IsCharging);
    }

    [Fact]
    public void HidBatteryReportParser_ParsesDualSenseBluetoothReport31()
    {
        var now = DateTimeOffset.UtcNow;
        var buf = new byte[78];
        buf[0] = 0x31;
        buf[54] = 0x17; // chargeState=1 (charging), rawLevel=7 -> 75%

        var reading = HidBatteryReportParser.TryParseGamepadBattery(0x054C, 0x0CE6, buf, now);
        Assert.NotNull(reading);
        Assert.Equal(75, reading!.Percentage);
        Assert.True(reading.IsCharging);

        buf[54] = 0x20; // chargeState=2 (full) -> 100%, not charging
        var full = HidBatteryReportParser.TryParseGamepadBattery(0x054C, 0x0CE6, buf, now);
        Assert.NotNull(full);
        Assert.Equal(100, full!.Percentage);
        Assert.False(full.IsCharging);
    }

    [Fact]
    public void HidBatteryReportParser_ParsesSwitchProReport30_AndIgnoresSimpleReport3F()
    {
        var now = DateTimeOffset.UtcNow;

        // Simple HID report 0x3F has NO battery field -> MUST return null
        var simple = new byte[12];
        simple[0] = 0x3F;
        Assert.Null(HidBatteryReportParser.TryParseGamepadBattery(0x057E, 0x2009, simple, now));

        // Full report 0x30: byte 2 = 0x80 (Full=100%, not charging)
        var fullBuf = new byte[49];
        fullBuf[0] = 0x30;
        fullBuf[2] = 0x80;
        var full = HidBatteryReportParser.TryParseGamepadBattery(0x057E, 0x2009, fullBuf, now);
        Assert.NotNull(full);
        Assert.Equal(100, full!.Percentage);
        Assert.False(full.IsCharging);

        // Full report 0x30: byte 2 = 0x50 (Medium 50% = 0x40 + Charging bit 0x10)
        fullBuf[2] = 0x50;
        var chargingMed = HidBatteryReportParser.TryParseGamepadBattery(0x057E, 0x2009, fullBuf, now);
        Assert.NotNull(chargingMed);
        Assert.Equal(50, chargingMed!.Percentage);
        Assert.True(chargingMed.IsCharging);

        // Full report 0x30: byte 2 = 0x20 (Low = 25%)
        fullBuf[2] = 0x20;
        var low = HidBatteryReportParser.TryParseGamepadBattery(0x057E, 0x2009, fullBuf, now);
        Assert.NotNull(low);
        Assert.Equal(25, low!.Percentage);
        Assert.False(low.IsCharging);
    }

    [Fact]
    public async Task DeviceMonitoringService_ReadsBatteryForConnectedDevices_AndClearsOnDisconnect()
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
        var clock = new TestClock { ActualDelayPerCall = TimeSpan.FromMilliseconds(10) };
        var notif = new NotificationService(settingsSvc, new RecordingNotificationPresenter(), NullLogger<NotificationService>.Instance);
        var radioSvc = new BluetoothRadioService(radioCtrl, historyRepo, clock, NullLogger<BluetoothRadioService>.Instance);
        var engine = new AutoReconnectEngine(connMgr, deviceRepo, historyRepo, notif, clock, NullLogger<AutoReconnectEngine>.Instance);
        var batterySvc = new MockBluetoothBatteryService();

        var headset = new BluetoothDeviceInfo
        {
            DeviceId = "bt-tws",
            DeviceName = "TWS",
            DeviceType = BluetoothProtocolType.Classic,
            Category = BluetoothDeviceCategory.Headset,
            BluetoothAddress = "09:28:B4:25:94:0C",
            IsPaired = true,
            IsAvailable = true,
            ConnectionState = ConnectionState.Connected
        };
        discovery.SeedPairedDevice(headset);

        batterySvc.ScriptedReadings[headset.DeviceId] = new BatteryReading
        {
            Percentage = 80,
            IsCharging = false,
            Source = BatteryReadingSource.WindowsPnpProperty,
            MeasuredAt = clock.UtcNow,
            Details = "Windows Bluetooth PnP"
        };

        await using var service = new DeviceMonitoringService(
            discovery, pairing, connMgr, audio, radioSvc, engine, deviceRepo, historyRepo, settingsSvc, power, notif, clock,
            NullLogger<DeviceMonitoringService>.Instance, batterySvc);

        await service.StartAsync();

        await WaitUntilAsync(() => service.GetDevice(headset.DeviceId)?.BatteryLevelPercent == 80);
        var loaded = service.GetDevice(headset.DeviceId);
        Assert.NotNull(loaded);
        Assert.Equal(80, loaded!.BatteryLevelPercent);
        Assert.Equal(BatteryReadingSource.WindowsPnpProperty, loaded.BatterySource);

        // Disconnect device -> battery telemetry MUST clear immediately (never show stale values)
        var disconnected = headset.Clone();
        disconnected.ConnectionState = ConnectionState.Disconnected;
        discovery.EmitUpdated(disconnected);

        await WaitUntilAsync(() => service.GetDevice(headset.DeviceId)?.BatteryLevelPercent is null);
        Assert.Null(service.GetDevice(headset.DeviceId)!.BatteryLevelPercent);
        Assert.Equal(BatteryReadingSource.None, service.GetDevice(headset.DeviceId)!.BatterySource);
    }
}
