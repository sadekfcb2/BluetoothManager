using System.Collections.Concurrent;
using System.Diagnostics;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using Microsoft.Extensions.Logging;
using Windows.Devices.Enumeration;
using Windows.Media.Audio;

namespace BluetoothManager.Infrastructure.Connection;

/// <summary>
/// Connects Bluetooth A2DP Audio Sources (such as phones or tablets streaming audio to Windows)
/// via the documented WinRT Windows.Media.Audio.AudioPlaybackConnection API.
/// </summary>
public sealed class AudioPlaybackConnectionStrategy(ILogger<AudioPlaybackConnectionStrategy> logger)
    : IConnectionStrategy
{
    private readonly ConcurrentDictionary<string, AudioPlaybackConnection> _activeConnections = new(StringComparer.OrdinalIgnoreCase);

    public ConnectionMechanismType Mechanism => ConnectionMechanismType.WinRtAudioPlaybackConnection;
    public int PreferenceOrder => 90;

    public bool CanHandle(BluetoothDeviceInfo device) =>
        device.IsPaired && device.HasAudioPlaybackSink;

    public async Task<ConnectionAttemptOutcome> ConnectAsync(
        BluetoothDeviceInfo device,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            if (_activeConnections.TryGetValue(device.DeviceId, out var existing)
                && existing.State == AudioPlaybackConnectionState.Opened)
            {
                return ConnectionAttemptOutcome.Connected(
                    Mechanism,
                    "AudioPlaybackConnection is already open.",
                    sw.Elapsed,
                    alreadyConnected: true);
            }

            var endpointId = await FindMatchingAudioPlaybackIdAsync(device, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(endpointId))
            {
                return ConnectionAttemptOutcome.Failure(
                    ConnectionAttemptResult.DeviceUnreachable,
                    Mechanism,
                    "No matching Windows AudioPlaybackConnection endpoint was found.",
                    null,
                    sw.Elapsed);
            }

            var connection = AudioPlaybackConnection.TryCreateFromId(endpointId);
            if (connection is null)
            {
                return ConnectionAttemptOutcome.Failure(
                    ConnectionAttemptResult.Failed,
                    Mechanism,
                    "Windows could not create an AudioPlaybackConnection handle for this device.",
                    null,
                    sw.Elapsed);
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            await connection.StartAsync().AsTask(timeoutCts.Token).ConfigureAwait(false);
            var openResult = await connection.OpenAsync().AsTask(timeoutCts.Token).ConfigureAwait(false);

            if (openResult.Status == AudioPlaybackConnectionOpenResultStatus.Success
                && connection.State == AudioPlaybackConnectionState.Opened)
            {
                if (_activeConnections.TryRemove(device.DeviceId, out var old))
                {
                    old.Dispose();
                }

                _activeConnections[device.DeviceId] = connection;
                logger.LogInformation("Opened AudioPlaybackConnection for '{Device}'.", device.EffectiveDisplayName);

                return ConnectionAttemptOutcome.Connected(
                    Mechanism,
                    "Connected via Windows AudioPlaybackConnection (A2DP Sink).",
                    sw.Elapsed);
            }

            connection.Dispose();

            var mapped = openResult.Status switch
            {
                AudioPlaybackConnectionOpenResultStatus.RequestTimedOut => ConnectionAttemptResult.TimedOut,
                AudioPlaybackConnectionOpenResultStatus.DeniedBySystem => ConnectionAttemptResult.PermissionDenied,
                _ => ConnectionAttemptResult.Failed
            };

            return ConnectionAttemptOutcome.Failure(
                mapped,
                Mechanism,
                $"AudioPlaybackConnection open failed ({openResult.Status}).",
                openResult.ExtendedError?.Message,
                sw.Elapsed);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.TimedOut,
                Mechanism,
                "AudioPlaybackConnection timed out.",
                null,
                sw.Elapsed);
        }
        catch (OperationCanceledException)
        {
            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.Cancelled,
                Mechanism,
                "Connection cancelled.",
                null,
                sw.Elapsed);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "AudioPlaybackConnection failed for '{Device}'.", device.EffectiveDisplayName);
            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.Failed,
                Mechanism,
                $"AudioPlaybackConnection failed: {ex.Message}",
                ex.ToString(),
                sw.Elapsed);
        }
    }

    public Task<ConnectionAttemptOutcome> DisconnectAsync(
        BluetoothDeviceInfo device,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        if (_activeConnections.TryRemove(device.DeviceId, out var connection))
        {
            connection.Dispose();
            return Task.FromResult(ConnectionAttemptOutcome.Disconnected(
                Mechanism,
                "Closed Windows AudioPlaybackConnection.",
                sw.Elapsed));
        }

        return Task.FromResult(ConnectionAttemptOutcome.Disconnected(
            Mechanism,
            "No active AudioPlaybackConnection held by this app.",
            sw.Elapsed,
            alreadyDisconnected: true));
    }

    public Task<ConnectionState> QueryConnectionStateAsync(
        BluetoothDeviceInfo device,
        CancellationToken cancellationToken)
    {
        if (_activeConnections.TryGetValue(device.DeviceId, out var conn)
            && conn.State == AudioPlaybackConnectionState.Opened)
        {
            return Task.FromResult(ConnectionState.Connected);
        }

        return Task.FromResult(ConnectionState.Disconnected);
    }

    private static async Task<string?> FindMatchingAudioPlaybackIdAsync(
        BluetoothDeviceInfo device,
        CancellationToken cancellationToken)
    {
        var selector = AudioPlaybackConnection.GetDeviceSelector();
        var endpoints = await DeviceInformation.FindAllAsync(
            selector,
            ["System.Devices.ContainerId"],
            DeviceInformationKind.DeviceInterface).AsTask(cancellationToken).ConfigureAwait(false);

        foreach (var ep in endpoints)
        {
            if (device.ContainerId.HasValue
                && ep.Properties.TryGetValue("System.Devices.ContainerId", out var raw)
                && ((raw is Guid g && g == device.ContainerId.Value)
                    || (raw is string s && Guid.TryParse(s, out var parsed) && parsed == device.ContainerId.Value)))
            {
                return ep.Id;
            }
        }

        return null;
    }

    public ValueTask DisposeAsync()
    {
        foreach (var kv in _activeConnections)
        {
            try
            {
                kv.Value.Dispose();
            }
            catch
            {
                // Ignore cleanup failure
            }
        }
        _activeConnections.Clear();
        return ValueTask.CompletedTask;
    }
}
