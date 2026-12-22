using System.Collections.Concurrent;
using System.Diagnostics;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using Microsoft.Extensions.Logging;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;

namespace BluetoothManager.Infrastructure.Connection;

/// <summary>
/// Connects paired Bluetooth Classic RFCOMM / Serial Port Profile (SPP) devices via WinRT
/// BluetoothDevice + RfcommDeviceService + StreamSocket.
/// Honestly reports UnsupportedMechanism for Classic HID-only devices (keyboards, mice, game controllers)
/// where Windows does not expose a public host-initiated connect API.
/// </summary>
public sealed class ClassicRfcommConnectionStrategy(ILogger<ClassicRfcommConnectionStrategy> logger)
    : IConnectionStrategy
{
    private readonly ConcurrentDictionary<string, RfcommSessionHandle> _sockets = new(StringComparer.OrdinalIgnoreCase);

    public ConnectionMechanismType Mechanism => ConnectionMechanismType.WinRtClassicRfcomm;
    public int PreferenceOrder => 50;

    public bool CanHandle(BluetoothDeviceInfo device) =>
        device.IsPaired && device.DeviceType is BluetoothProtocolType.Classic or BluetoothProtocolType.DualMode;

    public async Task<ConnectionAttemptOutcome> ConnectAsync(
        BluetoothDeviceInfo device,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        // Classic HID keyboards, mice, and gamepads without audio endpoints do not support app-driven RFCOMM connection.
        if (device.Category is BluetoothDeviceCategory.Gamepad or BluetoothDeviceCategory.Keyboard or BluetoothDeviceCategory.Mouse
            && !device.HasAudioEndpoint)
        {
            var currentState = await QueryConnectionStateAsync(device, cancellationToken).ConfigureAwait(false);
            if (currentState == ConnectionState.Connected)
            {
                return ConnectionAttemptOutcome.Connected(
                    Mechanism,
                    "Device is already connected.",
                    sw.Elapsed,
                    alreadyConnected: true);
            }

            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.UnsupportedMechanism,
                ConnectionMechanismType.Unsupported,
                "Windows does not expose a public host-initiated connect API for Bluetooth Classic HID devices.",
                "Classic HID keyboards, mice, and game controllers initiate reconnection from the peripheral side when awakened. Connection status is monitored automatically.",
                sw.Elapsed);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        BluetoothDevice? btDevice = null;
        StreamSocket? socket = null;

        try
        {
            btDevice = await BluetoothDevice.FromIdAsync(device.DeviceId)
                .AsTask(timeoutCts.Token)
                .ConfigureAwait(false);

            if (btDevice is null)
            {
                return ConnectionAttemptOutcome.Failure(
                    ConnectionAttemptResult.DeviceUnreachable,
                    Mechanism,
                    "Windows could not open the Bluetooth Classic device handle.",
                    null,
                    sw.Elapsed);
            }

            if (btDevice.ConnectionStatus == BluetoothConnectionStatus.Connected)
            {
                btDevice.Dispose();
                return ConnectionAttemptOutcome.Connected(
                    Mechanism,
                    "Bluetooth Classic device is already connected.",
                    sw.Elapsed,
                    alreadyConnected: true);
            }

            var access = await btDevice.RequestAccessAsync()
                .AsTask(timeoutCts.Token)
                .ConfigureAwait(false);

            if (access is DeviceAccessStatus.DeniedByUser or DeviceAccessStatus.DeniedBySystem)
            {
                btDevice.Dispose();
                return ConnectionAttemptOutcome.Failure(
                    ConnectionAttemptResult.PermissionDenied,
                    Mechanism,
                    $"Windows denied Bluetooth Classic access ({access}).",
                    null,
                    sw.Elapsed);
            }

            var rfcommResult = await btDevice.GetRfcommServicesAsync(BluetoothCacheMode.Uncached)
                .AsTask(timeoutCts.Token)
                .ConfigureAwait(false);

            if (rfcommResult.Error == BluetoothError.RadioNotAvailable)
            {
                btDevice.Dispose();
                return ConnectionAttemptOutcome.Failure(
                    ConnectionAttemptResult.RadioUnavailable,
                    Mechanism,
                    "Bluetooth radio is not available.",
                    null,
                    sw.Elapsed);
            }

            if (rfcommResult.Error != BluetoothError.Success)
            {
                btDevice.Dispose();
                return ConnectionAttemptOutcome.Failure(
                    ConnectionAttemptResult.DeviceUnreachable,
                    Mechanism,
                    $"Unable to query RFCOMM services ({rfcommResult.Error}).",
                    "The device may be powered off or out of range.",
                    sw.Elapsed);
            }

            var connectableService = SelectConnectableService(rfcommResult.Services);
            if (connectableService is null)
            {
                // Dispose returned services
                foreach (var svc in rfcommResult.Services) svc.Dispose();

                // Check if SDP query itself brought the device online
                if (btDevice.ConnectionStatus == BluetoothConnectionStatus.Connected)
                {
                    btDevice.Dispose();
                    return ConnectionAttemptOutcome.Connected(
                        Mechanism,
                        "Device connected during Bluetooth Classic service discovery.",
                        sw.Elapsed);
                }

                btDevice.Dispose();
                return ConnectionAttemptOutcome.Failure(
                    ConnectionAttemptResult.UnsupportedMechanism,
                    ConnectionMechanismType.Unsupported,
                    "No app-connectable RFCOMM/SPP service is exposed by this Bluetooth Classic device.",
                    "Windows public APIs do not provide a generic forced-connect call for Classic profiles outside Audio (KSPROPSETID_BtAudio), A2DP Sink, or RFCOMM.",
                    sw.Elapsed);
            }

            socket = new StreamSocket();
            await socket.ConnectAsync(
                connectableService.ConnectionHostName,
                connectableService.ConnectionServiceName,
                connectableService.ProtectionLevel).AsTask(timeoutCts.Token).ConfigureAwait(false);

            foreach (var svc in rfcommResult.Services)
            {
                if (!ReferenceEquals(svc, connectableService))
                {
                    svc.Dispose();
                }
            }

            if (btDevice.ConnectionStatus == BluetoothConnectionStatus.Connected)
            {
                if (_sockets.TryRemove(device.DeviceId, out var old))
                {
                    old.Dispose();
                }

                _sockets[device.DeviceId] = new RfcommSessionHandle(btDevice, connectableService, socket);
                logger.LogInformation("Connected Bluetooth Classic RFCOMM device '{Device}'.", device.EffectiveDisplayName);

                return ConnectionAttemptOutcome.Connected(
                    Mechanism,
                    $"Connected via Classic Bluetooth RFCOMM ({connectableService.ServiceId.Uuid}).",
                    sw.Elapsed);
            }

            socket.Dispose();
            connectableService.Dispose();
            btDevice.Dispose();

            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.VerificationFailed,
                Mechanism,
                "RFCOMM socket call completed, but Windows did not confirm Connected status.",
                null,
                sw.Elapsed);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            socket?.Dispose();
            btDevice?.Dispose();
            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.TimedOut,
                Mechanism,
                "Bluetooth Classic RFCOMM connection timed out.",
                null,
                sw.Elapsed);
        }
        catch (OperationCanceledException)
        {
            socket?.Dispose();
            btDevice?.Dispose();
            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.Cancelled,
                Mechanism,
                "Connection attempt was cancelled.",
                null,
                sw.Elapsed);
        }
        catch (Exception ex)
        {
            socket?.Dispose();
            btDevice?.Dispose();
            logger.LogDebug(ex, "RFCOMM connection failed for '{Device}'.", device.EffectiveDisplayName);
            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.DeviceUnreachable,
                Mechanism,
                $"RFCOMM connection failed: {ex.Message}",
                ex.Message,
                sw.Elapsed);
        }
    }

    public async Task<ConnectionAttemptOutcome> DisconnectAsync(
        BluetoothDeviceInfo device,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        var initialState = await QueryConnectionStateAsync(device, cancellationToken).ConfigureAwait(false);
        if (initialState == ConnectionState.Disconnected)
        {
            return ConnectionAttemptOutcome.Disconnected(
                Mechanism,
                "Bluetooth Classic device is already disconnected.",
                sw.Elapsed,
                alreadyDisconnected: true);
        }

        if (_sockets.TryRemove(device.DeviceId, out var handle))
        {
            handle.Dispose();
            await Task.Delay(350, cancellationToken).ConfigureAwait(false);
            var afterSocket = await QueryConnectionStateAsync(device, cancellationToken).ConfigureAwait(false);
            if (afterSocket == ConnectionState.Disconnected)
            {
                return ConnectionAttemptOutcome.Disconnected(
                    Mechanism,
                    "Closed RFCOMM socket and verified device disconnected.",
                    sw.Elapsed);
            }
        }

        // Documented Windows Bluetooth stack IOCTL_BTH_DISCONNECT_DEVICE (bthioctl.h)
        // cleanly disconnects active Classic links (including HID gamepads/peripherals) without touching pairing.
        var address = device.RawBluetoothAddress != 0
            ? device.RawBluetoothAddress
            : Infrastructure.Bluetooth.BluetoothDeviceClassifier.ParseBluetoothAddress(device.BluetoothAddress);

        if (address == 0)
        {
            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.Failed,
                Mechanism,
                "Cannot disconnect device because its Bluetooth address is unavailable.",
                null,
                sw.Elapsed);
        }

        var (accepted, diagnostic) = Infrastructure.Bluetooth.Win32BluetoothDisconnectHelper
            .TryDisconnectClassicDevice(address, logger);

        if (!accepted)
        {
            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.Failed,
                Mechanism,
                "Windows Bluetooth radio driver did not accept disconnect request.",
                diagnostic,
                sw.Elapsed);
        }

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(Math.Min(5, timeout.TotalSeconds));
        while (DateTimeOffset.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            var verifiedState = await QueryConnectionStateAsync(device, cancellationToken).ConfigureAwait(false);
            if (verifiedState == ConnectionState.Disconnected)
            {
                return ConnectionAttemptOutcome.Disconnected(
                    Mechanism,
                    "Disconnected Bluetooth Classic device via Windows IOCTL_BTH_DISCONNECT_DEVICE and verified offline.",
                    sw.Elapsed);
            }
        }

        return ConnectionAttemptOutcome.Failure(
            ConnectionAttemptResult.VerificationFailed,
            Mechanism,
            "Disconnect command was sent to the Bluetooth radio, but the device still reports Connected.",
            diagnostic,
            sw.Elapsed);
    }

    public async Task<ConnectionState> QueryConnectionStateAsync(
        BluetoothDeviceInfo device,
        CancellationToken cancellationToken)
    {
        try
        {
            using var btDevice = await BluetoothDevice.FromIdAsync(device.DeviceId)
                .AsTask(cancellationToken)
                .ConfigureAwait(false);

            if (btDevice is not null && btDevice.ConnectionStatus == BluetoothConnectionStatus.Connected)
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
            logger.LogDebug(ex, "Failed to query Bluetooth Classic status for {DeviceId}.", device.DeviceId);
        }

        return ConnectionState.Disconnected;
    }

    private static RfcommDeviceService? SelectConnectableService(IReadOnlyList<RfcommDeviceService> services)
    {
        if (services.Count == 0)
        {
            return null;
        }

        // Prefer Serial Port Profile (SPP: 00001101)
        var spp = services.FirstOrDefault(s => s.ServiceId.Uuid == RfcommServiceId.SerialPort.Uuid);
        if (spp is not null)
        {
            return spp;
        }

        // Otherwise allow custom / vendor RFCOMM services with valid connection host/service names
        return services.FirstOrDefault(s =>
            s.ConnectionHostName is not null &&
            !string.IsNullOrWhiteSpace(s.ConnectionServiceName));
    }

    public ValueTask DisposeAsync()
    {
        foreach (var kv in _sockets)
        {
            kv.Value.Dispose();
        }
        _sockets.Clear();
        return ValueTask.CompletedTask;
    }

    private sealed class RfcommSessionHandle(
        BluetoothDevice device,
        RfcommDeviceService service,
        StreamSocket socket) : IDisposable
    {
        public void Dispose()
        {
            try { socket.Dispose(); } catch { }
            try { service.Dispose(); } catch { }
            try { device.Dispose(); } catch { }
        }
    }
}
