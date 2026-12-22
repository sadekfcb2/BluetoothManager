using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using Microsoft.Extensions.Logging;

namespace BluetoothManager.Infrastructure.Connection;

/// <summary>
/// Selects the appropriate documented Windows Bluetooth connection strategy for each device category
/// and ensures all connection/disconnection states are strictly verified.
/// </summary>
public sealed class CompositeBluetoothConnectionManager(
    IEnumerable<IConnectionStrategy> strategies,
    ILogger<CompositeBluetoothConnectionManager> logger)
    : IBluetoothConnectionManager
{
    private readonly IReadOnlyList<IConnectionStrategy> _orderedStrategies = strategies
        .OrderByDescending(s => s.PreferenceOrder)
        .ToList();

    public (ConnectionSupportLevel SupportLevel, ConnectionMechanismType PreferredMechanism, string Details) EvaluateSupport(
        BluetoothDeviceInfo device)
    {
        if (!device.IsPaired)
        {
            return (
                ConnectionSupportLevel.OsManagedOrPeripheralInitiated,
                ConnectionMechanismType.None,
                "Device must be paired in Windows Settings first. This application preserves pairing and never pairs unknown devices.");
        }

        if (device.HasAudioEndpoint)
        {
            return (
                ConnectionSupportLevel.FullProgrammatic,
                ConnectionMechanismType.CoreAudioBtKsProperty,
                "Supported via Windows Core Audio Bluetooth driver (KSPROPSETID_BtAudio connect & disconnect).");
        }

        if (device.HasAudioPlaybackSink)
        {
            return (
                ConnectionSupportLevel.FullProgrammatic,
                ConnectionMechanismType.WinRtAudioPlaybackConnection,
                "Supported via Windows AudioPlaybackConnection (A2DP Sink).");
        }

        if (device.DeviceType == BluetoothProtocolType.LowEnergy)
        {
            return (
                ConnectionSupportLevel.ConnectOnlyOrPartial,
                ConnectionMechanismType.WinRtBleGattSession,
                "Supported via WinRT BLE GattSession (MaintainConnection). Disconnect releases this app's handle; OS HID drivers may keep the link active.");
        }

        if (device.Category is BluetoothDeviceCategory.Gamepad or BluetoothDeviceCategory.Keyboard or BluetoothDeviceCategory.Mouse)
        {
            return (
                ConnectionSupportLevel.OsManagedOrPeripheralInitiated,
                ConnectionMechanismType.Unsupported,
                "Bluetooth Classic HID devices wake and reconnect from the peripheral side (Windows has no public host-initiated connect API for Classic HID). Programmatic disconnect is supported via IOCTL_BTH_DISCONNECT_DEVICE.");
        }

        if (device.DeviceType is BluetoothProtocolType.Classic or BluetoothProtocolType.DualMode)
        {
            return (
                ConnectionSupportLevel.ConnectOnlyOrPartial,
                ConnectionMechanismType.WinRtClassicRfcomm,
                "Supported when the device exposes a connectable RFCOMM/SPP service; other Classic profiles are monitored read-only.");
        }

        return (
            ConnectionSupportLevel.OsManagedOrPeripheralInitiated,
            ConnectionMechanismType.Unsupported,
            "Device protocol/profile does not expose a documented host-initiated Windows connection mechanism.");
    }

    public async Task<ConnectionAttemptOutcome> ConnectAsync(
        BluetoothDeviceInfo device,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var matchingStrategies = _orderedStrategies.Where(s => s.CanHandle(device)).ToList();
        if (matchingStrategies.Count == 0)
        {
            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.UnsupportedMechanism,
                ConnectionMechanismType.Unsupported,
                "No supported Windows connection mechanism is available for this device.",
                "Ensure the device is paired in Windows Bluetooth Settings.");
        }

        ConnectionAttemptOutcome? lastOutcome = null;
        foreach (var strategy in matchingStrategies)
        {
            cancellationToken.ThrowIfCancellationRequested();

            logger.LogDebug(
                "Attempting connection for '{Device}' using strategy {Mechanism}.",
                device.EffectiveDisplayName,
                strategy.Mechanism);

            var outcome = await strategy.ConnectAsync(device, timeout, cancellationToken).ConfigureAwait(false);
            lastOutcome = outcome;

            if (outcome.IsSuccess)
            {
                return outcome;
            }

            // If strategy returned a definitive non-unsupported result (e.g., timeout, unreachable, cancelled, permission denied),
            // do not fall through to an inappropriate fallback strategy (for example, do not try GATT on a Classic audio headset).
            if (outcome.Result != ConnectionAttemptResult.UnsupportedMechanism)
            {
                return outcome;
            }
        }

        return lastOutcome ?? ConnectionAttemptOutcome.Failure(
            ConnectionAttemptResult.UnsupportedMechanism,
            ConnectionMechanismType.Unsupported,
            "No supported connection strategy succeeded for this device.");
    }

    public async Task<ConnectionAttemptOutcome> DisconnectAsync(
        BluetoothDeviceInfo device,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var matchingStrategies = _orderedStrategies.Where(s => s.CanHandle(device)).ToList();
        if (matchingStrategies.Count == 0)
        {
            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.UnsupportedMechanism,
                ConnectionMechanismType.Unsupported,
                "Programmatic disconnect is not supported for this device category.");
        }

        ConnectionAttemptOutcome? lastOutcome = null;
        foreach (var strategy in matchingStrategies)
        {
            var outcome = await strategy.DisconnectAsync(device, timeout, cancellationToken).ConfigureAwait(false);
            lastOutcome = outcome;
            if (outcome.IsDisconnectSuccess)
            {
                return outcome;
            }
        }

        return lastOutcome ?? ConnectionAttemptOutcome.Failure(
            ConnectionAttemptResult.UnsupportedMechanism,
            ConnectionMechanismType.Unsupported,
            "Programmatic disconnect is not supported for this device.");
    }

    public async Task<ConnectionState> VerifyConnectionStateAsync(
        BluetoothDeviceInfo device,
        CancellationToken cancellationToken = default)
    {
        var strategy = _orderedStrategies.FirstOrDefault(s => s.CanHandle(device));
        if (strategy is null)
        {
            return device.ConnectionState;
        }

        return await strategy.QueryConnectionStateAsync(device, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var strategy in _orderedStrategies)
        {
            try
            {
                await strategy.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Error disposing connection strategy {Mechanism}.", strategy.Mechanism);
            }
        }
    }
}
