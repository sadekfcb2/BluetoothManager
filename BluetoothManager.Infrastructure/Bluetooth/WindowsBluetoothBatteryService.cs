using System.Runtime.InteropServices;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;

namespace BluetoothManager.Infrastructure.Bluetooth;

/// <summary>
/// Documented multi-source Windows Bluetooth battery reader:
/// 1) Windows PnP property DEVPKEY_Bluetooth_Battery ({104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2) — HFP headsets, speakers, native BT devices
/// 2) WinRT BLE GATT Battery Service (0x180F / 0x2A19) — BLE peripherals & sensors
/// 3) Shared read-only HID input reports — Sony DualShock 4 / DualSense and Nintendo Switch Pro / Joy-Con gamepads
/// Never fabricates percentages for devices that do not report battery telemetry.
/// </summary>
public sealed class WindowsBluetoothBatteryService(
    IClock clock,
    ILogger<WindowsBluetoothBatteryService> logger)
    : IBluetoothBatteryService
{
    private const string DevPkeyBluetoothBattery = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";
    private const string HidInterfaceClassGuid = "{4D1E55B2-F16F-11CF-88CB-001111000030}";

    private static readonly string[] PnpBatteryRequestedProperties =
    [
        DevPkeyBluetoothBattery,
        "System.Devices.ContainerId",
        "System.Devices.DeviceInstanceId"
    ];

    private static readonly string[] HidInterfaceRequestedProperties =
    [
        "System.Devices.ContainerId",
        "System.Devices.DeviceInstanceId"
    ];

    public async Task<IReadOnlyDictionary<string, BatteryReading>> ReadBatteryLevelsAsync(
        IReadOnlyList<BluetoothDeviceInfo> connectedDevices,
        CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<string, BatteryReading>(StringComparer.OrdinalIgnoreCase);
        if (connectedDevices.Count == 0)
        {
            return results;
        }

        var now = clock.UtcNow;

        // Source 1: Windows PnP DEVPKEY_Bluetooth_Battery (covers HFP headsets/earbuds, speakers, Windows-native BT/BLE HID)
        await TryPopulateFromWindowsPnpAsync(connectedDevices, results, now, cancellationToken).ConfigureAwait(false);

        // Source 2: BLE GATT Battery Service (0x180F / 0x2A19) for remaining connected BLE/DualMode devices
        foreach (var device in connectedDevices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (results.ContainsKey(device.DeviceId))
            {
                continue;
            }

            if (device.DeviceType is BluetoothProtocolType.LowEnergy or BluetoothProtocolType.DualMode)
            {
                var reading = await TryReadBleGattBatteryAsync(device, now, cancellationToken).ConfigureAwait(false);
                if (reading is not null)
                {
                    results[device.DeviceId] = reading;
                }
            }
        }

        // Source 3: Shared read-only HID input reports for remaining connected gamepads (DS4 / DualSense / Switch Pro / Joy-Con)
        var remainingGamepads = connectedDevices
            .Where(d => !results.ContainsKey(d.DeviceId) && IsCandidateHidGamepad(d))
            .ToList();

        if (remainingGamepads.Count > 0)
        {
            await TryPopulateFromHidGamepadsAsync(remainingGamepads, results, now, cancellationToken).ConfigureAwait(false);
        }

        return results;
    }

    private async Task TryPopulateFromWindowsPnpAsync(
        IReadOnlyList<BluetoothDeviceInfo> connectedDevices,
        Dictionary<string, BatteryReading> results,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            const string presentFilter = "System.Devices.Present:=System.StructuredQueryType.Boolean#True";
            var pnpDevices = await DeviceInformation.FindAllAsync(
                presentFilter,
                PnpBatteryRequestedProperties,
                DeviceInformationKind.Device).AsTask(cancellationToken).ConfigureAwait(false);

            foreach (var node in pnpDevices)
            {
                if (!TryExtractPercentage(node.Properties, DevPkeyBluetoothBattery, out var pct))
                {
                    continue;
                }

                TryGetGuid(node.Properties, "System.Devices.ContainerId", out var containerId);
                var instanceId = node.Properties.TryGetValue("System.Devices.DeviceInstanceId", out var idObj)
                    ? idObj as string
                    : null;

                var matched = MatchConnectedDevice(connectedDevices, containerId, instanceId);
                if (matched is not null && !results.ContainsKey(matched.DeviceId))
                {
                    results[matched.DeviceId] = new BatteryReading
                    {
                        Percentage = pct,
                        IsCharging = null,
                        Source = BatteryReadingSource.WindowsPnpProperty,
                        MeasuredAt = now,
                        Details = "Windows Bluetooth PnP"
                    };
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Windows PnP Bluetooth battery query failed.");
        }
    }

    private async Task<BatteryReading?> TryReadBleGattBatteryAsync(
        BluetoothDeviceInfo device,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            using var leDevice = await BluetoothLEDevice.FromIdAsync(device.DeviceId).AsTask(cancellationToken).ConfigureAwait(false);
            if (leDevice is null || leDevice.ConnectionStatus != BluetoothConnectionStatus.Connected)
            {
                return null;
            }

            var servicesResult = await leDevice
                .GetGattServicesForUuidAsync(GattServiceUuids.Battery, BluetoothCacheMode.Uncached)
                .AsTask(cancellationToken)
                .ConfigureAwait(false);

            if (servicesResult.Status != GattCommunicationStatus.Success || servicesResult.Services.Count == 0)
            {
                return null;
            }

            try
            {
                foreach (var service in servicesResult.Services)
                {
                    var charsResult = await service
                        .GetCharacteristicsForUuidAsync(GattCharacteristicUuids.BatteryLevel, BluetoothCacheMode.Uncached)
                        .AsTask(cancellationToken)
                        .ConfigureAwait(false);

                    if (charsResult.Status != GattCommunicationStatus.Success || charsResult.Characteristics.Count == 0)
                    {
                        continue;
                    }

                    var readResult = await charsResult.Characteristics[0]
                        .ReadValueAsync(BluetoothCacheMode.Uncached)
                        .AsTask(cancellationToken)
                        .ConfigureAwait(false);

                    if (readResult.Status == GattCommunicationStatus.Success
                        && readResult.Value is not null
                        && readResult.Value.Length >= 1)
                    {
                        using var reader = DataReader.FromBuffer(readResult.Value);
                        var pct = reader.ReadByte();
                        if (pct <= 100)
                        {
                            return new BatteryReading
                            {
                                Percentage = pct,
                                IsCharging = null,
                                Source = BatteryReadingSource.BleGattBatteryService,
                                MeasuredAt = now,
                                Details = "BLE GATT Battery Service (0x180F)"
                            };
                        }
                    }
                }
            }
            finally
            {
                foreach (var svc in servicesResult.Services)
                {
                    try { svc.Dispose(); } catch { }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "BLE GATT Battery Service unavailable for {DeviceId}.", device.DeviceId);
        }

        return null;
    }

    private async Task TryPopulateFromHidGamepadsAsync(
        IReadOnlyList<BluetoothDeviceInfo> gamepads,
        Dictionary<string, BatteryReading> results,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            var aqs = $"System.Devices.InterfaceClassGuid:=\"{HidInterfaceClassGuid}\" AND System.Devices.InterfaceEnabled:=System.StructuredQueryType.Boolean#True";
            var hidInterfaces = await DeviceInformation.FindAllAsync(
                aqs,
                HidInterfaceRequestedProperties,
                DeviceInformationKind.DeviceInterface).AsTask(cancellationToken).ConfigureAwait(false);

            foreach (var iface in hidInterfaces)
            {
                cancellationToken.ThrowIfCancellationRequested();

                TryGetGuid(iface.Properties, "System.Devices.ContainerId", out var containerId);
                var instanceId = iface.Properties.TryGetValue("System.Devices.DeviceInstanceId", out var idObj)
                    ? idObj as string
                    : null;

                var matched = MatchConnectedDevice(gamepads, containerId, instanceId);
                if (matched is null || results.ContainsKey(matched.DeviceId))
                {
                    continue;
                }

                if (!HidBatteryReportParser.TryExtractVidPid(instanceId ?? iface.Id, out var vid, out var pid)
                    || !HidBatteryReportParser.IsSupportedGamepad(vid, pid))
                {
                    continue;
                }

                var reading = await Task.Run(
                    () => TryReadSingleHidGamepadBattery(iface.Id, vid, pid, now, cancellationToken),
                    cancellationToken).ConfigureAwait(false);

                if (reading is not null)
                {
                    results[matched.DeviceId] = reading;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "HID gamepad battery enumeration failed.");
        }
    }

    private BatteryReading? TryReadSingleHidGamepadBattery(
        string hidInterfacePath,
        ushort vid,
        ushort pid,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // Strictly read-only & shared access so running games / Steam / DS4Windows are never disturbed.
        using var handle = CreateFileW(
            hidInterfacePath,
            GenericRead,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOverlapped,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return null;
        }

        try
        {
            // For Sony Bluetooth controllers, a harmless read-only calibration Feature Report query
            // instructs the controller to emit full Bluetooth input reports (0x11 / 0x31) containing battery status.
            if (HidBatteryReportParser.IsDualShock4(vid, pid))
            {
                var feat = new byte[37];
                feat[0] = 0x02;
                _ = HidD_GetFeature(handle, feat, feat.Length);
            }
            else if (HidBatteryReportParser.IsDualSense(vid, pid))
            {
                var feat = new byte[41];
                feat[0] = 0x05;
                _ = HidD_GetFeature(handle, feat, feat.Length);
            }

            var buffer = new byte[128];
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return null;
                }

                var bytesRead = ReadOverlappedWithTimeout(handle, buffer, timeoutMs: 220);
                if (bytesRead <= 0)
                {
                    continue;
                }

                var parsed = HidBatteryReportParser.TryParseGamepadBattery(
                    vid,
                    pid,
                    buffer.AsSpan(0, bytesRead),
                    now);

                if (parsed is not null)
                {
                    return parsed;
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Non-exclusive HID battery read failed for {Path}.", hidInterfacePath);
        }

        return null;
    }

    private static int ReadOverlappedWithTimeout(SafeFileHandle handle, byte[] buffer, int timeoutMs)
    {
        using var waitEvent = new ManualResetEvent(false);
        var overlapped = new NativeOverlapped
        {
            EventHandle = waitEvent.SafeWaitHandle.DangerousGetHandle()
        };

        var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            var ok = ReadFile(handle, pin.AddrOfPinnedObject(), (uint)buffer.Length, out var immediateRead, ref overlapped);
            if (ok)
            {
                return (int)immediateRead;
            }

            var err = Marshal.GetLastWin32Error();
            if (err != ErrorIoPending)
            {
                return 0;
            }

            if (waitEvent.WaitOne(timeoutMs))
            {
                return GetOverlappedResult(handle, ref overlapped, out var transferred, bWait: false)
                    ? (int)transferred
                    : 0;
            }

            // Timeout: cancel pending async I/O cleanly before releasing pinned buffer
            CancelIoEx(handle, ref overlapped);
            GetOverlappedResult(handle, ref overlapped, out _, bWait: true);
            return 0;
        }
        finally
        {
            pin.Free();
        }
    }

    private static bool IsCandidateHidGamepad(BluetoothDeviceInfo device)
    {
        if (device.Category == BluetoothDeviceCategory.Gamepad)
        {
            return true;
        }

        var name = device.DeviceName ?? string.Empty;
        return name.Contains("Controller", StringComparison.OrdinalIgnoreCase)
               || name.Contains("DualSense", StringComparison.OrdinalIgnoreCase)
               || name.Contains("Joy-Con", StringComparison.OrdinalIgnoreCase);
    }

    private static BluetoothDeviceInfo? MatchConnectedDevice(
        IReadOnlyList<BluetoothDeviceInfo> connectedDevices,
        Guid containerId,
        string? instanceId)
    {
        if (containerId != Guid.Empty)
        {
            var byContainer = connectedDevices.FirstOrDefault(d => d.ContainerId.HasValue && d.ContainerId.Value == containerId);
            if (byContainer is not null)
            {
                return byContainer;
            }
        }

        if (!string.IsNullOrWhiteSpace(instanceId))
        {
            foreach (var device in connectedDevices)
            {
                if (string.IsNullOrWhiteSpace(device.BluetoothAddress))
                {
                    continue;
                }

                var compactMac = device.BluetoothAddress.Replace(":", string.Empty, StringComparison.Ordinal);
                if (compactMac.Length == 12 && instanceId.Contains(compactMac, StringComparison.OrdinalIgnoreCase))
                {
                    return device;
                }
            }
        }

        return null;
    }

    private static bool TryExtractPercentage(IReadOnlyDictionary<string, object> props, string key, out int percentage)
    {
        percentage = -1;
        if (!props.TryGetValue(key, out var raw) || raw is null)
        {
            return false;
        }

        int? val = raw switch
        {
            byte b => b,
            sbyte sb => sb,
            short s => s,
            ushort us => us,
            int i => i,
            uint ui when ui <= 100 => (int)ui,
            long l when l is >= 0 and <= 100 => (int)l,
            _ => null
        };

        if (val is >= 0 and <= 100)
        {
            percentage = val.Value;
            return true;
        }

        return false;
    }

    private static bool TryGetGuid(IReadOnlyDictionary<string, object> props, string key, out Guid value)
    {
        if (props.TryGetValue(key, out var raw))
        {
            if (raw is Guid g)
            {
                value = g;
                return true;
            }

            if (raw is string s && Guid.TryParse(s, out var parsed))
            {
                value = parsed;
                return true;
            }
        }

        value = Guid.Empty;
        return false;
    }

    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileFlagOverlapped = 0x40000000;
    private const int ErrorIoPending = 997;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(
        SafeFileHandle hFile,
        IntPtr lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        ref NativeOverlapped lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOverlappedResult(
        SafeFileHandle hFile,
        ref NativeOverlapped lpOverlapped,
        out uint lpNumberOfBytesTransferred,
        [MarshalAs(UnmanagedType.Bool)] bool bWait);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelIoEx(
        SafeFileHandle hFile,
        ref NativeOverlapped lpOverlapped);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_GetFeature(
        SafeFileHandle hidDeviceObject,
        byte[] lpReportBuffer,
        int reportBufferLength);
}
