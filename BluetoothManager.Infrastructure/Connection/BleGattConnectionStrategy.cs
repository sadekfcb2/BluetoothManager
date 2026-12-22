using System.Collections.Concurrent;
using System.Diagnostics;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using Microsoft.Extensions.Logging;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace BluetoothManager.Infrastructure.Connection;

/// <summary>
/// Connects and maintains paired Bluetooth Low Energy (BLE) devices using documented WinRT
/// BluetoothLEDevice and GattSession (MaintainConnection = true) APIs.
/// Strictly verifies BluetoothConnectionStatus.Connected / GattSessionStatus.Active before reporting success.
/// </summary>
public sealed class BleGattConnectionStrategy(ILogger<BleGattConnectionStrategy> logger)
    : IConnectionStrategy
{
    private readonly ConcurrentDictionary<string, BleSessionHandle> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public ConnectionMechanismType Mechanism => ConnectionMechanismType.WinRtBleGattSession;
    public int PreferenceOrder => 80;

    public bool CanHandle(BluetoothDeviceInfo device) =>
        device.IsPaired && device.DeviceType is BluetoothProtocolType.LowEnergy or BluetoothProtocolType.DualMode;

    public async Task<ConnectionAttemptOutcome> ConnectAsync(
        BluetoothDeviceInfo device,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        BluetoothLEDevice? leDevice = null;
        GattSession? gattSession = null;

        try
        {
            if (_sessions.TryGetValue(device.DeviceId, out var existing)
                && existing.Device.ConnectionStatus == BluetoothConnectionStatus.Connected)
            {
                return ConnectionAttemptOutcome.Connected(
                    Mechanism,
                    "BLE device is already connected with an active GATT session.",
                    sw.Elapsed,
                    alreadyConnected: true);
            }

            leDevice = await BluetoothLEDevice.FromIdAsync(device.DeviceId)
                .AsTask(timeoutCts.Token)
                .ConfigureAwait(false);

            if (leDevice is null)
            {
                return ConnectionAttemptOutcome.Failure(
                    ConnectionAttemptResult.DeviceUnreachable,
                    Mechanism,
                    "Windows could not open the Bluetooth LE device handle.",
                    "Device may have been unpaired or the Bluetooth adapter is unavailable.",
                    sw.Elapsed);
            }

            var access = await leDevice.RequestAccessAsync()
                .AsTask(timeoutCts.Token)
                .ConfigureAwait(false);

            if (access is DeviceAccessStatus.DeniedByUser or DeviceAccessStatus.DeniedBySystem)
            {
                leDevice.Dispose();
                return ConnectionAttemptOutcome.Failure(
                    ConnectionAttemptResult.PermissionDenied,
                    Mechanism,
                    $"Windows denied Bluetooth LE device access ({access}).",
                    "Check Windows Privacy & Security -> Bluetooth device access settings.",
                    sw.Elapsed);
            }

            gattSession = await GattSession.FromDeviceIdAsync(leDevice.BluetoothDeviceId)
                .AsTask(timeoutCts.Token)
                .ConfigureAwait(false);

            if (gattSession is not null && gattSession.CanMaintainConnection)
            {
                gattSession.MaintainConnection = true;
            }

            // Trigger an uncached GATT service query to actively establish the BLE link
            var servicesResult = await leDevice.GetGattServicesAsync(BluetoothCacheMode.Uncached)
                .AsTask(timeoutCts.Token)
                .ConfigureAwait(false);

            // Independently verify real connection state
            var isConnected = leDevice.ConnectionStatus == BluetoothConnectionStatus.Connected
                              || (gattSession is not null && gattSession.SessionStatus == GattSessionStatus.Active);

            if (isConnected && servicesResult.Status == GattCommunicationStatus.Success)
            {
                // Dispose transient service references immediately while keeping Device + GattSession alive
                foreach (var svc in servicesResult.Services)
                {
                    svc.Dispose();
                }

                StoreSession(device.DeviceId, leDevice, gattSession);
                logger.LogInformation(
                    "BLE device '{Device}' connected and verified via WinRT GattSession (MaintainConnection={Maintain}).",
                    device.EffectiveDisplayName,
                    gattSession?.MaintainConnection ?? false);

                return ConnectionAttemptOutcome.Connected(
                    Mechanism,
                    gattSession?.MaintainConnection == true
                        ? "Connected via BLE GATT and MaintainConnection enabled."
                        : "Connected via BLE GATT and verified active.",
                    sw.Elapsed);
            }

            if (servicesResult.Services is not null)
            {
                foreach (var svc in servicesResult.Services)
                {
                    svc.Dispose();
                }
            }

            // Do not leak session handles when connection was not verified
            CleanupHandles(leDevice, gattSession);

            var failureResult = servicesResult.Status switch
            {
                GattCommunicationStatus.Unreachable => ConnectionAttemptResult.DeviceUnreachable,
                GattCommunicationStatus.AccessDenied => ConnectionAttemptResult.PermissionDenied,
                _ => ConnectionAttemptResult.VerificationFailed
            };

            return ConnectionAttemptOutcome.Failure(
                failureResult,
                Mechanism,
                $"BLE GATT connection was not established (Status={servicesResult.Status}).",
                $"Device may be asleep or out of range (GattStatus={servicesResult.Status}, ProtocolError={servicesResult.ProtocolError}).",
                sw.Elapsed);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            CleanupHandles(leDevice, gattSession);
            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.TimedOut,
                Mechanism,
                "BLE connection attempt timed out.",
                "Ensure the BLE device is awake and advertising within range.",
                sw.Elapsed);
        }
        catch (OperationCanceledException)
        {
            CleanupHandles(leDevice, gattSession);
            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.Cancelled,
                Mechanism,
                "BLE connection attempt was cancelled.",
                null,
                sw.Elapsed);
        }
        catch (Exception ex)
        {
            CleanupHandles(leDevice, gattSession);
            logger.LogWarning(ex, "BLE connection failed for '{Device}'.", device.EffectiveDisplayName);
            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.Failed,
                Mechanism,
                $"BLE connection error: {ex.Message}",
                ex.ToString(),
                sw.Elapsed);
        }
    }

    public async Task<ConnectionAttemptOutcome> DisconnectAsync(
        BluetoothDeviceInfo device,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        if (_sessions.TryRemove(device.DeviceId, out var existing))
        {
            existing.Dispose();
        }

        // Wait briefly for Windows BLE link teardown if no other app/HID driver holds it open
        var waitUntil = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(Math.Min(4, timeout.TotalSeconds));
        while (DateTimeOffset.UtcNow < waitUntil && !cancellationToken.IsCancellationRequested)
        {
            var state = await QueryConnectionStateAsync(device, cancellationToken).ConfigureAwait(false);
            if (state == ConnectionState.Disconnected)
            {
                return ConnectionAttemptOutcome.Disconnected(
                    Mechanism,
                    "Released BLE GATT session and verified device disconnected.",
                    sw.Elapsed);
            }

            await Task.Delay(350, cancellationToken).ConfigureAwait(false);
        }

        var finalState = await QueryConnectionStateAsync(device, cancellationToken).ConfigureAwait(false);
        if (finalState == ConnectionState.Disconnected)
        {
            return ConnectionAttemptOutcome.Disconnected(
                Mechanism,
                "BLE device disconnected.",
                sw.Elapsed);
        }

        return ConnectionAttemptOutcome.Failure(
            ConnectionAttemptResult.UnsupportedMechanism,
            Mechanism,
            "Released this application's BLE GATT session, but Windows (e.g., HID driver or another app) is still keeping the link open.",
            "Windows does not permit user-mode apps to forcefully sever a BLE link held by another OS subsystem.",
            sw.Elapsed);
    }

    public async Task<ConnectionState> QueryConnectionStateAsync(
        BluetoothDeviceInfo device,
        CancellationToken cancellationToken)
    {
        if (_sessions.TryGetValue(device.DeviceId, out var active))
        {
            if (active.Device.ConnectionStatus == BluetoothConnectionStatus.Connected)
            {
                return ConnectionState.Connected;
            }
        }

        try
        {
            using var leDevice = await BluetoothLEDevice.FromIdAsync(device.DeviceId)
                .AsTask(cancellationToken)
                .ConfigureAwait(false);

            if (leDevice is not null && leDevice.ConnectionStatus == BluetoothConnectionStatus.Connected)
            {
                return ConnectionState.Connected;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Error querying BLE connection state for {DeviceId}.", device.DeviceId);
        }

        return ConnectionState.Disconnected;
    }

    private void StoreSession(string deviceId, BluetoothLEDevice device, GattSession? session)
    {
        if (_sessions.TryRemove(deviceId, out var old))
        {
            old.Dispose();
        }

        _sessions[deviceId] = new BleSessionHandle(device, session);
    }

    private static void CleanupHandles(BluetoothLEDevice? device, GattSession? session)
    {
        try
        {
            if (session is not null)
            {
                session.MaintainConnection = false;
                session.Dispose();
            }
        }
        catch
        {
            // Ignore cleanup failure
        }

        try
        {
            device?.Dispose();
        }
        catch
        {
            // Ignore cleanup failure
        }
    }

    public ValueTask DisposeAsync()
    {
        foreach (var kv in _sessions)
        {
            kv.Value.Dispose();
        }
        _sessions.Clear();
        return ValueTask.CompletedTask;
    }

    private sealed class BleSessionHandle(BluetoothLEDevice device, GattSession? session) : IDisposable
    {
        public BluetoothLEDevice Device { get; } = device;
        public GattSession? Session { get; } = session;

        public void Dispose()
        {
            CleanupHandles(Device, Session);
        }
    }
}
