using System.Diagnostics;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using Microsoft.Extensions.Logging;
using Windows.Devices.Bluetooth;

namespace BluetoothManager.Infrastructure.Connection;

/// <summary>
/// Connects and disconnects paired Bluetooth Classic/LE audio devices (headphones, speakers, headsets)
/// using the documented Windows Core Audio Kernel Streaming property set KSPROPSETID_BtAudio
/// (KSPROPERTY_ONESHOT_RECONNECT / KSPROPERTY_ONESHOT_DISCONNECT), followed by independent verification.
/// </summary>
public sealed class BluetoothAudioConnectionStrategy(
    IAudioEndpointService audioEndpointService,
    ILogger<BluetoothAudioConnectionStrategy> logger)
    : IConnectionStrategy
{
    public ConnectionMechanismType Mechanism => ConnectionMechanismType.CoreAudioBtKsProperty;
    public int PreferenceOrder => 100;

    public bool CanHandle(BluetoothDeviceInfo device)
    {
        if (!device.IsPaired)
        {
            return false;
        }

        return device.HasAudioEndpoint || audioEndpointService.FindEndpointsForDevice(device).Count > 0;
    }

    public async Task<ConnectionAttemptOutcome> ConnectAsync(
        BluetoothDeviceInfo device,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        var initialState = await QueryConnectionStateAsync(device, cancellationToken).ConfigureAwait(false);
        if (initialState == ConnectionState.Connected)
        {
            return ConnectionAttemptOutcome.Connected(
                Mechanism,
                "Audio device is already connected.",
                sw.Elapsed,
                alreadyConnected: true);
        }

        var (accepted, endpointsSignaled, diagnostic) = audioEndpointService.TrySendReconnectCommand(device);
        if (!accepted)
        {
            logger.LogWarning(
                "Core Audio reconnect request not accepted for '{Device}': {Diagnostic}",
                device.EffectiveDisplayName,
                diagnostic);

            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.Failed,
                Mechanism,
                "Bluetooth audio driver did not accept the reconnect request.",
                diagnostic,
                sw.Elapsed);
        }

        logger.LogInformation(
            "Signaled {Count} Bluetooth audio endpoint(s) for '{Device}'. Waiting up to {Timeout}s for verified connection...",
            endpointsSignaled,
            device.EffectiveDisplayName,
            timeout.TotalSeconds);

        var verified = await WaitForStateAsync(device, expectedConnected: true, timeout, cancellationToken)
            .ConfigureAwait(false);

        if (verified)
        {
            return ConnectionAttemptOutcome.Connected(
                Mechanism,
                $"Connected via Windows Bluetooth Audio driver ({endpointsSignaled} endpoint(s) signaled) and verified active.",
                sw.Elapsed);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.Cancelled,
                Mechanism,
                "Connection attempt was cancelled.",
                null,
                sw.Elapsed);
        }

        return ConnectionAttemptOutcome.Failure(
            ConnectionAttemptResult.TimedOut,
            Mechanism,
            "Reconnect signal was sent to the audio driver, but the device did not connect within the timeout.",
            "Ensure the audio device is powered on, within range, and not locked to another host.",
            sw.Elapsed);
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
                "Audio device is already disconnected.",
                sw.Elapsed,
                alreadyDisconnected: true);
        }

        var (accepted, endpointsSignaled, diagnostic) = audioEndpointService.TrySendDisconnectCommand(device);
        if (!accepted)
        {
            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.Failed,
                Mechanism,
                "Bluetooth audio driver did not accept the disconnect request.",
                diagnostic,
                sw.Elapsed);
        }

        var verified = await WaitForStateAsync(device, expectedConnected: false, timeout, cancellationToken)
            .ConfigureAwait(false);

        if (verified)
        {
            return ConnectionAttemptOutcome.Disconnected(
                Mechanism,
                $"Disconnected via Windows Bluetooth Audio driver ({endpointsSignaled} endpoint(s) signaled).",
                sw.Elapsed);
        }

        return ConnectionAttemptOutcome.Failure(
            ConnectionAttemptResult.VerificationFailed,
            Mechanism,
            "Disconnect signal was sent, but the device still reports connected.",
            diagnostic,
            sw.Elapsed);
    }

    public async Task<ConnectionState> QueryConnectionStateAsync(
        BluetoothDeviceInfo device,
        CancellationToken cancellationToken)
    {
        if (audioEndpointService.HasActiveAudioEndpoint(device))
        {
            return ConnectionState.Connected;
        }

        try
        {
            if (device.DeviceType == BluetoothProtocolType.LowEnergy)
            {
                using var le = await BluetoothLEDevice.FromIdAsync(device.DeviceId).AsTask(cancellationToken).ConfigureAwait(false);
                if (le is not null && le.ConnectionStatus == BluetoothConnectionStatus.Connected)
                {
                    return ConnectionState.Connected;
                }
            }
            else
            {
                using var classic = await BluetoothDevice.FromIdAsync(device.DeviceId).AsTask(cancellationToken).ConfigureAwait(false);
                if (classic is not null && classic.ConnectionStatus == BluetoothConnectionStatus.Connected)
                {
                    return ConnectionState.Connected;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Unable to query WinRT connection status for audio device {DeviceId}.", device.DeviceId);
        }

        return ConnectionState.Disconnected;
    }

    private async Task<bool> WaitForStateAsync(
        BluetoothDeviceInfo device,
        bool expectedConnected,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnEndpointChanged(object? sender, Core.Events.AudioEndpointStateChangedEventArgs args)
        {
            if (device.ContainerId.HasValue && args.Endpoint.ContainerId == device.ContainerId)
            {
                if ((expectedConnected && args.Endpoint.IsActive) || (!expectedConnected && !args.Endpoint.IsActive))
                {
                    signal.TrySetResult(true);
                }
            }
        }

        audioEndpointService.EndpointStateChanged += OnEndpointChanged;
        try
        {
            var pollInterval = TimeSpan.FromMilliseconds(450);
            while (!timeoutCts.Token.IsCancellationRequested)
            {
                var current = await QueryConnectionStateAsync(device, timeoutCts.Token).ConfigureAwait(false);
                if (expectedConnected && current == ConnectionState.Connected)
                {
                    return true;
                }

                if (!expectedConnected && current == ConnectionState.Disconnected)
                {
                    return true;
                }

                var delayTask = Task.Delay(pollInterval, timeoutCts.Token);
                var completed = await Task.WhenAny(signal.Task, delayTask).ConfigureAwait(false);
                if (completed == signal.Task && signal.Task.Result)
                {
                    // Double-check actual state before confirming
                    var confirmed = await QueryConnectionStateAsync(device, timeoutCts.Token).ConfigureAwait(false);
                    if ((expectedConnected && confirmed == ConnectionState.Connected)
                        || (!expectedConnected && confirmed == ConnectionState.Disconnected))
                    {
                        return true;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Timeout or caller cancellation
        }
        finally
        {
            audioEndpointService.EndpointStateChanged -= OnEndpointChanged;
        }

        // Final verification probe
        if (!cancellationToken.IsCancellationRequested)
        {
            var finalState = await QueryConnectionStateAsync(device, cancellationToken).ConfigureAwait(false);
            return expectedConnected
                ? finalState == ConnectionState.Connected
                : finalState == ConnectionState.Disconnected;
        }

        return false;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
