using System.Collections.Concurrent;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Events;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using Microsoft.Extensions.Logging;

namespace BluetoothManager.Services;

/// <summary>
/// Central monitoring orchestrator coordinating device discovery, Core Audio endpoint monitoring,
/// SQLite persistence, power events, BLE advertisement assist, and AutoReconnectEngine.
/// </summary>
public sealed class DeviceMonitoringService : IDeviceMonitoringService
{
    private readonly IBluetoothDeviceDiscovery _discovery;
    private readonly IBluetoothPairingService _pairingService;
    private readonly IBluetoothConnectionManager _connectionManager;
    private readonly IAudioEndpointService _audioEndpointService;
    private readonly IBluetoothRadioService _radioService;
    private readonly IAutoReconnectEngine _autoReconnectEngine;
    private readonly IDeviceRepository _deviceRepository;
    private readonly IConnectionHistoryRepository _historyRepository;
    private readonly IAppSettingsService _settingsService;
    private readonly ISystemPowerMonitor _powerMonitor;
    private readonly INotificationService _notificationService;
    private readonly IClock _clock;
    private readonly ILogger<DeviceMonitoringService> _logger;
    private readonly IBluetoothBatteryService? _batteryService;

    private readonly ConcurrentDictionary<string, BluetoothDeviceInfo> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _manualDisconnectInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _autoRePairInProgressByMac = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _autoRePairCooldownUntilByMac = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _autoUnpairInProgressById = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _suppressAutoUnpairUntilByDeviceId = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly SemaphoreSlim _batteryRefreshLock = new(1, 1);
    private readonly object _autoRePairLock = new();
    private CancellationTokenSource? _autoRePairLoopCts;
    private Task? _autoRePairLoopTask;
    private CancellationTokenSource? _batteryPollCts;
    private Task? _batteryPollTask;
    private DateTimeOffset _suppressUnexpectedDisconnectUntilUtc = DateTimeOffset.MinValue;
    private volatile bool _isAutoRePairListenerActive;
    private volatile bool _isAutoRePairListenerPaused;
    private volatile bool _isManualScanActive;

    private bool _started;
    private bool _disposed;

    public event EventHandler<DeviceDiscoveredEventArgs>? DeviceAddedOrUpdated;
    public event EventHandler<DeviceRemovedEventArgs>? DeviceRemoved;
    public event EventHandler<DeviceStateChangedEventArgs>? DeviceConnectionStateChanged;
    public event EventHandler<ConnectionHistoryEntry>? HistoryEntryRecorded;
    public event EventHandler<bool>? AutoRePairListenerStateChanged;

    public bool IsAutoRePairListenerActive => _isAutoRePairListenerActive;
    public bool IsAutoRePairListenerPaused => _isAutoRePairListenerPaused;

    public DeviceMonitoringService(
        IBluetoothDeviceDiscovery discovery,
        IBluetoothPairingService pairingService,
        IBluetoothConnectionManager connectionManager,
        IAudioEndpointService audioEndpointService,
        IBluetoothRadioService radioService,
        IAutoReconnectEngine autoReconnectEngine,
        IDeviceRepository deviceRepository,
        IConnectionHistoryRepository historyRepository,
        IAppSettingsService settingsService,
        ISystemPowerMonitor powerMonitor,
        INotificationService notificationService,
        IClock clock,
        ILogger<DeviceMonitoringService> logger,
        IBluetoothBatteryService? batteryService = null)
    {
        _discovery = discovery;
        _pairingService = pairingService;
        _connectionManager = connectionManager;
        _audioEndpointService = audioEndpointService;
        _radioService = radioService;
        _autoReconnectEngine = autoReconnectEngine;
        _deviceRepository = deviceRepository;
        _historyRepository = historyRepository;
        _settingsService = settingsService;
        _powerMonitor = powerMonitor;
        _notificationService = notificationService;
        _clock = clock;
        _logger = logger;
        _batteryService = batteryService;
    }

    public IReadOnlyList<BluetoothDeviceInfo> GetDevicesSnapshot() =>
        _devices.Values
            .Select(d => d.Clone())
            .OrderBy(d => d.Priority)
            .ThenByDescending(d => d.ConnectionState == ConnectionState.Connected)
            .ThenBy(d => d.EffectiveDisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public BluetoothDeviceInfo? GetDevice(string deviceId) =>
        _devices.TryGetValue(deviceId, out var device) ? device.Clone() : null;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || _started)
            {
                return;
            }

            await _deviceRepository.InitializeAsync(cancellationToken).ConfigureAwait(false);
            var settings = await _settingsService.LoadAsync(cancellationToken).ConfigureAwait(false);
            _autoReconnectEngine.ApplySettings(settings);

            // Load persisted preferences so they immediately attach when paired devices arrive
            var persisted = await _deviceRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
            foreach (var saved in persisted)
            {
                saved.ConnectionState = ConnectionState.Disconnected;
                saved.IsAvailable = false;
                saved.IsPaired = true;
                ApplySupportMetadata(saved);
                _devices[saved.DeviceId] = saved;
            }

            // Subscribe to event-driven providers
            _discovery.DeviceDiscovered += OnDeviceDiscovered;
            _discovery.DeviceUpdated += OnDeviceUpdated;
            _discovery.DeviceRemoved += OnDeviceRemoved;
            _discovery.DeviceAvailabilityChanged += OnDeviceAvailabilityChanged;
            _audioEndpointService.EndpointStateChanged += OnAudioEndpointStateChanged;
            _radioService.RadioStateChanged += OnRadioStateChanged;
            _autoReconnectEngine.ReconnectionStatusChanged += OnReconnectionStatusChanged;
            _autoReconnectEngine.ActivityRecorded += OnEngineActivityRecorded;
            _settingsService.SettingsChanged += OnSettingsChanged;
            _powerMonitor.PowerModeChanged += OnPowerModeChanged;
            _pairingService.NearbyDeviceDiscovered += OnNearbyDeviceForAutoRePair;
            _pairingService.NearbyDeviceUpdated += OnNearbyDeviceForAutoRePair;

            _powerMonitor.Start();
            _audioEndpointService.StartMonitoring();

            var radioStatus = await _radioService.StartAsync(cancellationToken).ConfigureAwait(false);
            _autoReconnectEngine.NotifyRadioStateChanged(radioStatus);

            await _autoReconnectEngine.StartAsync(cancellationToken).ConfigureAwait(false);
            await _discovery.StartWatchingAsync(cancellationToken).ConfigureAwait(false);

            // Perform initial paired enumeration to ensure immediate state consistency
            await RefreshDevicesLockedAsync(cancellationToken).ConfigureAwait(false);

            _started = true;
            EvaluateAutoRePairListener();
            StartBatteryPollingLoop();
            _ = RefreshBatteryLevelsAsync(delayBeforeRead: TimeSpan.Zero);
            _logger.LogInformation("DeviceMonitoringService started with {Count} device(s).", _devices.Count);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_started)
            {
                return;
            }

            _started = false;
            _discovery.DeviceDiscovered -= OnDeviceDiscovered;
            _discovery.DeviceUpdated -= OnDeviceUpdated;
            _discovery.DeviceRemoved -= OnDeviceRemoved;
            _discovery.DeviceAvailabilityChanged -= OnDeviceAvailabilityChanged;
            _audioEndpointService.EndpointStateChanged -= OnAudioEndpointStateChanged;
            _radioService.RadioStateChanged -= OnRadioStateChanged;
            _autoReconnectEngine.ReconnectionStatusChanged -= OnReconnectionStatusChanged;
            _autoReconnectEngine.ActivityRecorded -= OnEngineActivityRecorded;
            _settingsService.SettingsChanged -= OnSettingsChanged;
            _powerMonitor.PowerModeChanged -= OnPowerModeChanged;
            _pairingService.NearbyDeviceDiscovered -= OnNearbyDeviceForAutoRePair;
            _pairingService.NearbyDeviceUpdated -= OnNearbyDeviceForAutoRePair;

            StopAutoRePairListener();
            StopBatteryPollingLoop();
            _powerMonitor.Stop();
            _audioEndpointService.StopMonitoring();
            await _discovery.StopWatchingAsync(cancellationToken).ConfigureAwait(false);
            await _autoReconnectEngine.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task RefreshDevicesAsync(CancellationToken cancellationToken = default)
    {
        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RefreshDevicesLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task UpdateDevicePreferencesAsync(
        string deviceId,
        bool autoReconnectEnabled,
        int priority,
        string? localDisplayName,
        bool? autoRePairOnDisconnect = null,
        CancellationToken cancellationToken = default)
    {
        var clampedPriority = Math.Clamp(priority, 1, 100);
        var normalizedName = string.IsNullOrWhiteSpace(localDisplayName) ? null : localDisplayName.Trim();

        await _deviceRepository.UpdatePreferencesAsync(
            deviceId,
            autoReconnectEnabled,
            clampedPriority,
            normalizedName,
            autoRePairOnDisconnect,
            cancellationToken).ConfigureAwait(false);

        if (_devices.TryGetValue(deviceId, out var device))
        {
            var wasAutoRePair = device.AutoRePairOnDisconnect;
            device.AutoReconnectEnabled = autoReconnectEnabled;
            device.Priority = clampedPriority;
            device.LocalDisplayName = normalizedName;
            if (autoRePairOnDisconnect.HasValue)
            {
                device.AutoRePairOnDisconnect = autoRePairOnDisconnect.Value;
            }

            if (!device.AutoRePairOnDisconnect && wasAutoRePair)
            {
                device.LastError = null;
            }

            var snapshot = device.Clone();
            DeviceAddedOrUpdated?.Invoke(this, new DeviceDiscoveredEventArgs(snapshot, isUpdate: true));
            _autoReconnectEngine.NotifyDeviceObserved(snapshot);
            UpdateBleAdvertisementTargets();

            // If user just enabled Auto Re-Pair while the device is currently disconnected and still paired,
            // purge the stale link key right away so it's immediately ready for Pairing Mode (SHARE+PS).
            if (!wasAutoRePair && device.AutoRePairOnDisconnect && device.ConnectionState != ConnectionState.Connected)
            {
                if (device.IsPaired)
                {
                    _ = TriggerAutoUnpairForRePairAsync(device.DeviceId, delayBeforeUnpair: TimeSpan.Zero);
                }
                else
                {
                    device.LastError = "Waiting for Pairing Mode (e.g. SHARE + PS) — will auto-pair & stop scan.";
                    DeviceAddedOrUpdated?.Invoke(this, new DeviceDiscoveredEventArgs(device.Clone(), isUpdate: true));
                    EvaluateAutoRePairListener();
                }
            }
            else
            {
                EvaluateAutoRePairListener();
            }
        }
    }

    public void SetAutoRePairListenerPaused(bool paused)
    {
        _isAutoRePairListenerPaused = paused;
        if (paused)
        {
            StopAutoRePairListener();
        }
        else
        {
            EvaluateAutoRePairListener();
        }
    }

    public void NotifyManualScanStateChanged(bool manualScanActive)
    {
        _isManualScanActive = manualScanActive;
        if (manualScanActive)
        {
            StopAutoRePairListener(stopUnderlyingScanner: true);
        }
        else
        {
            EvaluateAutoRePairListener();
        }
    }

    public async Task<ConnectionAttemptOutcome> ConnectDeviceAsync(
        string deviceId,
        CancellationToken cancellationToken = default)
    {
        if (!_devices.TryGetValue(deviceId, out var device))
        {
            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.DeviceUnreachable,
                ConnectionMechanismType.None,
                "Device was not found in the paired device registry.");
        }

        // For Auto Unpair & Re-Pair devices (e.g. DualShock 4 on BT 2.0), clicking Connect ensures
        // any stale pairing key is cleared and activates the Auto Re-Pair listener immediately.
        if (device.AutoRePairOnDisconnect && device.ConnectionState != ConnectionState.Connected)
        {
            _isAutoRePairListenerPaused = false;
            if (device.IsPaired)
            {
                await TriggerAutoUnpairForRePairAsync(device.DeviceId, TimeSpan.Zero).ConfigureAwait(false);
            }
            else
            {
                EvaluateAutoRePairListener();
            }

            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.DeviceUnreachable,
                ConnectionMechanismType.None,
                $"Auto Re-Pair ready for '{device.EffectiveDisplayName}': put controller in Pairing Mode (SHARE + PS) to pair & connect automatically.");
        }

        var outcome = await _autoReconnectEngine.ManualConnectAsync(device.Clone(), cancellationToken).ConfigureAwait(false);
        if (outcome.IsSuccess)
        {
            ApplyVerifiedConnectionState(device.DeviceId, ConnectionState.Connected, isManualDisconnect: false);
        }
        return outcome;
    }

    public async Task<ConnectionAttemptOutcome> DisconnectDeviceAsync(
        string deviceId,
        CancellationToken cancellationToken = default)
    {
        if (!_devices.TryGetValue(deviceId, out var device))
        {
            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.DeviceUnreachable,
                ConnectionMechanismType.None,
                "Device was not found in the paired device registry.");
        }

        _manualDisconnectInFlight[deviceId] = 1;
        try
        {
            var outcome = await _autoReconnectEngine.ManualDisconnectAsync(device.Clone(), cancellationToken).ConfigureAwait(false);
            if (outcome.IsDisconnectSuccess)
            {
                if (device.AutoRePairOnDisconnect)
                {
                    _suppressAutoUnpairUntilByDeviceId.TryRemove(device.DeviceId, out _);
                    _isAutoRePairListenerPaused = false;
                }

                ApplyVerifiedConnectionState(device.DeviceId, ConnectionState.Disconnected, isManualDisconnect: true);
                if (device.AutoRePairOnDisconnect)
                {
                    _ = TriggerAutoUnpairForRePairAsync(device.DeviceId, TimeSpan.FromMilliseconds(350));
                }
            }
            return outcome;
        }
        finally
        {
            _manualDisconnectInFlight.TryRemove(deviceId, out _);
        }
    }

    public async Task RemoveLocalDeviceProfileAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        // Strictly deletes local SQLite profile only; never touches Windows Bluetooth pairing state.
        _autoReconnectEngine.NotifyDeviceRemoved(deviceId);
        await _deviceRepository.DeleteLocalProfileAsync(deviceId, cancellationToken).ConfigureAwait(false);
        _devices.TryRemove(deviceId, out _);
        UpdateBleAdvertisementTargets();
        EnforceAutoUnpairForDisconnectedTargets();
        EvaluateAutoRePairListener();
        DeviceRemoved?.Invoke(this, new DeviceRemovedEventArgs(deviceId));
        _logger.LogInformation("Removed local application profile for {DeviceId} (Windows pairing preserved).", deviceId);
    }

    public async Task<UnpairOutcome> UnpairAndDeleteDeviceAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        var snapshot = _devices.TryGetValue(deviceId, out var existing) ? existing.Clone() : null;
        var rawAddress = snapshot?.RawBluetoothAddress ?? 0;

        // Stop any active auto-reconnect attempts immediately
        _autoReconnectEngine.NotifyDeviceRemoved(deviceId);

        // Best-effort clean disconnect if currently connected before removing pairing
        if (snapshot is not null && snapshot.ConnectionState == ConnectionState.Connected)
        {
            _manualDisconnectInFlight[deviceId] = 1;
            try
            {
                await _connectionManager.DisconnectAsync(snapshot, TimeSpan.FromSeconds(3), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Pre-unpair disconnect best-effort failed for {DeviceId}.", deviceId);
            }
            finally
            {
                _manualDisconnectInFlight.TryRemove(deviceId, out _);
            }
        }

        var unpairResult = await _pairingService.UnpairDeviceAsync(deviceId, rawAddress, cancellationToken)
            .ConfigureAwait(false);

        if (!unpairResult.IsSuccess)
        {
            if (snapshot is not null)
            {
                await RecordHistoryAsync(
                    snapshot,
                    ConnectionEventType.DeviceUnpaired,
                    "Failed",
                    unpairResult.Message).ConfigureAwait(false);
            }
            return unpairResult;
        }

        await _deviceRepository.DeleteLocalProfileAsync(deviceId, cancellationToken).ConfigureAwait(false);
        _devices.TryRemove(deviceId, out _);
        UpdateBleAdvertisementTargets();
        EnforceAutoUnpairForDisconnectedTargets();
        EvaluateAutoRePairListener();
        DeviceRemoved?.Invoke(this, new DeviceRemovedEventArgs(deviceId));

        if (snapshot is not null)
        {
            await RecordHistoryAsync(
                snapshot,
                ConnectionEventType.DeviceUnpaired,
                unpairResult.WindowsUnpaired ? "Unpaired" : "Removed",
                unpairResult.Message).ConfigureAwait(false);
        }

        _logger.LogInformation("Unpaired and deleted Bluetooth device {DeviceId} (WindowsUnpaired={WinUnpaired}).",
            deviceId, unpairResult.WindowsUnpaired);

        return unpairResult with { LocalProfileRemoved = true };
    }

    private async Task RefreshDevicesLockedAsync(CancellationToken cancellationToken)
    {
        var liveDevices = await _discovery.EnumeratePairedDevicesAsync(cancellationToken).ConfigureAwait(false);
        var seenLiveIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var liveAddresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var live in liveDevices)
        {
            seenLiveIds.Add(live.DeviceId);
            if (!string.IsNullOrWhiteSpace(live.BluetoothAddress))
            {
                liveAddresses.Add(live.BluetoothAddress);
            }

            await MergeAndNotifyDeviceAsync(live, isUpdate: _devices.ContainsKey(live.DeviceId), cancellationToken)
                .ConfigureAwait(false);
        }

        // Remove stale ghost duplicates belonging to old/unplugged adapters when an active adapter
        // is already reporting the same remote Bluetooth device, and mark remaining absent profiles offline.
        foreach (var existing in _devices.Values.ToList())
        {
            if (seenLiveIds.Contains(existing.DeviceId))
            {
                continue;
            }

            if (_radioService.CurrentStatus.IsAdapterAvailable
                && !string.IsNullOrWhiteSpace(existing.BluetoothAddress)
                && liveAddresses.Contains(existing.BluetoothAddress))
            {
                _autoReconnectEngine.NotifyDeviceRemoved(existing.DeviceId);
                _devices.TryRemove(existing.DeviceId, out _);
                DeviceRemoved?.Invoke(this, new DeviceRemovedEventArgs(existing.DeviceId));
                continue;
            }

            existing.IsAvailable = false;
            if (existing.AutoRePairOnDisconnect)
            {
                existing.IsPaired = false;
                existing.ConnectionState = ConnectionState.Disconnected;
                existing.LastError = "Waiting for Pairing Mode (e.g. SHARE + PS) — will auto-pair & stop scan.";
            }
            else
            {
                existing.ConnectionState = ConnectionState.Unavailable;
            }
            DeviceAddedOrUpdated?.Invoke(this, new DeviceDiscoveredEventArgs(existing.Clone(), isUpdate: true));
        }

        UpdateBleAdvertisementTargets();
        EnforceAutoUnpairForDisconnectedTargets();
        EvaluateAutoRePairListener();
        _ = RefreshBatteryLevelsAsync(delayBeforeRead: TimeSpan.Zero);
    }

    private void OnDeviceDiscovered(object? sender, DeviceDiscoveredEventArgs e)
    {
        _ = Task.Run(async () =>
        {
            if (_disposed) return;
            try
            {
                await MergeAndNotifyDeviceAsync(e.Device, isUpdate: false, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error processing discovered device {Id}.", e.Device.DeviceId);
            }
        });
    }

    private void OnDeviceUpdated(object? sender, DeviceDiscoveredEventArgs e)
    {
        _ = Task.Run(async () =>
        {
            if (_disposed) return;
            try
            {
                await MergeAndNotifyDeviceAsync(e.Device, isUpdate: true, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error processing updated device {Id}.", e.Device.DeviceId);
            }
        });
    }

    private void OnDeviceRemoved(object? sender, DeviceRemovedEventArgs e)
    {
        if (_devices.TryGetValue(e.DeviceId, out var existing))
        {
            existing.IsAvailable = false;
            existing.IsPaired = false;
            ClearBatteryTelemetry(existing);
            var prev = existing.ConnectionState;
            existing.ConnectionState = existing.AutoRePairOnDisconnect
                ? ConnectionState.Disconnected
                : ConnectionState.Unavailable;
            if (existing.AutoRePairOnDisconnect)
            {
                existing.LastError = "Waiting for Pairing Mode (e.g. SHARE + PS) — will auto-pair & stop scan.";
            }
            _autoReconnectEngine.NotifyDeviceRemoved(e.DeviceId);
            UpdateBleAdvertisementTargets();
            EvaluateAutoRePairListener();

            var snapshot = existing.Clone();
            DeviceAddedOrUpdated?.Invoke(this, new DeviceDiscoveredEventArgs(snapshot, isUpdate: true));
            if (prev != existing.ConnectionState)
            {
                DeviceConnectionStateChanged?.Invoke(this, new DeviceStateChangedEventArgs(snapshot, prev, existing.ConnectionState));
            }
        }
    }

    private void OnDeviceAvailabilityChanged(object? sender, DeviceAvailabilityChangedEventArgs e)
    {
        if (!_devices.TryGetValue(e.DeviceId, out var device))
        {
            return;
        }

        var wasAvailable = device.IsAvailable;
        device.IsAvailable = e.IsAvailable;
        device.LastSeen = _clock.UtcNow;
        if (e.SignalStrengthDbm.HasValue)
        {
            device.SignalStrengthDbm = e.SignalStrengthDbm;
        }

        var snapshot = device.Clone();
        DeviceAddedOrUpdated?.Invoke(this, new DeviceDiscoveredEventArgs(snapshot, isUpdate: true));

        if (!wasAvailable && e.IsAvailable)
        {
            _ = RecordHistoryAsync(snapshot, ConnectionEventType.DeviceAvailable, "Available",
                e.SignalStrengthDbm.HasValue ? $"Signal {e.SignalStrengthDbm} dBm" : null);
        }
        else if (wasAvailable && !e.IsAvailable)
        {
            _ = RecordHistoryAsync(snapshot, ConnectionEventType.DeviceUnavailable, "Unavailable", null);
        }

        _autoReconnectEngine.NotifyDeviceObserved(snapshot, availabilityJustTurnedOn: !wasAvailable && e.IsAvailable);
        UpdateBleAdvertisementTargets();
    }

    private void OnAudioEndpointStateChanged(object? sender, AudioEndpointStateChangedEventArgs e)
    {
        var ep = e.Endpoint;
        var matched = _devices.Values.FirstOrDefault(d =>
            (ep.ContainerId.HasValue && d.ContainerId == ep.ContainerId)
            || (!string.IsNullOrWhiteSpace(d.BluetoothAddress)
                && !string.IsNullOrWhiteSpace(ep.InstanceId)
                && ep.InstanceId.Contains(d.BluetoothAddress.Replace(":", string.Empty), StringComparison.OrdinalIgnoreCase)));

        if (matched is null)
        {
            return;
        }

        matched.HasAudioEndpoint = true;
        ApplySupportMetadata(matched);

        var newState = ep.IsActive
            ? ConnectionState.Connected
            : _audioEndpointService.HasActiveAudioEndpoint(matched)
                ? ConnectionState.Connected
                : ConnectionState.Disconnected;

        ApplyVerifiedConnectionState(
            matched.DeviceId,
            newState,
            isManualDisconnect: _manualDisconnectInFlight.ContainsKey(matched.DeviceId));
    }

    private void OnRadioStateChanged(object? sender, RadioStateChangedEventArgs e)
    {
        // Suppress delayed OS disconnect notifications during radio toggle / adapter hot-plug settling window
        _suppressUnexpectedDisconnectUntilUtc = _clock.UtcNow.AddSeconds(5);

        _autoReconnectEngine.NotifyRadioStateChanged(e.CurrentStatus);
        UpdateBleAdvertisementTargets();

        if (!e.CurrentStatus.IsEnabled || !e.CurrentStatus.IsAdapterAvailable)
        {
            StopAutoRePairListener();
            foreach (var dev in _devices.Values)
            {
                if (dev.ConnectionState == ConnectionState.Connected || dev.BatteryLevelPercent.HasValue)
                {
                    dev.ConnectionState = ConnectionState.Disconnected;
                    dev.IsAvailable = false;
                    ClearBatteryTelemetry(dev);
                    DeviceAddedOrUpdated?.Invoke(this, new DeviceDiscoveredEventArgs(dev.Clone(), isUpdate: true));
                }
            }
        }
        else if (e.CurrentStatus.IsEnabled && (!e.PreviousStatus.IsEnabled || !e.PreviousStatus.IsAdapterAvailable))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _clock.DelayAsync(TimeSpan.FromSeconds(1.5), CancellationToken.None).ConfigureAwait(false);
                    if (!_disposed)
                    {
                        await RefreshDevicesAsync().ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error refreshing devices after Bluetooth radio turned on.");
                }
            });
        }
    }

    private void OnReconnectionStatusChanged(object? sender, ReconnectionStatusEventArgs e)
    {
        if (!_devices.TryGetValue(e.DeviceId, out var device))
        {
            return;
        }

        device.ReconnectState = e.State;
        device.CurrentRetryAttempt = e.Attempt;
        device.MaxRetryAttempts = e.MaxAttempts;
        device.NextRetryAt = e.NextRetryAt;
        if (e.State == ReconnectTrackingState.Connected)
        {
            device.ConnectionState = ConnectionState.Connected;
            device.LastConnected = _clock.UtcNow;
            device.LastError = null;
        }
        else if (e.State == ReconnectTrackingState.Connecting)
        {
            device.ConnectionState = ConnectionState.Connecting;
        }
        else if (device.ConnectionState == ConnectionState.Connecting)
        {
            device.ConnectionState = ConnectionState.Disconnected;
        }

        if (!string.IsNullOrWhiteSpace(e.Message) && e.State != ReconnectTrackingState.Connected)
        {
            device.LastError = e.Message;
        }

        DeviceAddedOrUpdated?.Invoke(this, new DeviceDiscoveredEventArgs(device.Clone(), isUpdate: true));
        UpdateBleAdvertisementTargets();
    }

    private void OnEngineActivityRecorded(object? sender, ConnectionHistoryEntry entry)
    {
        HistoryEntryRecorded?.Invoke(this, entry);
    }

    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        _autoReconnectEngine.ApplySettings(settings);
        UpdateBleAdvertisementTargets();
    }

    private void OnPowerModeChanged(object? sender, SystemPowerEventArgs e)
    {
        _suppressUnexpectedDisconnectUntilUtc = _clock.UtcNow.AddSeconds(8);
        if (e.Mode is SystemPowerMode.Suspend or SystemPowerMode.Shutdown)
        {
            StopAutoRePairListener();
        }
        _autoReconnectEngine.NotifySystemPowerChanged(e.Mode);

        _ = RecordHistoryAsync(
            new BluetoothDeviceInfo { DeviceId = "SYSTEM_POWER", DeviceName = "Windows Power" },
            ConnectionEventType.SystemPowerEvent,
            e.Mode.ToString(),
            null);

        if (e.Mode == SystemPowerMode.Resume)
        {
            // Give Windows Bluetooth stack a brief window to re-initialize hardware after sleep
            _ = Task.Run(async () =>
            {
                try
                {
                    await _clock.DelayAsync(TimeSpan.FromSeconds(2.5), CancellationToken.None).ConfigureAwait(false);
                    if (_disposed) return;

                    var radio = await _radioService.RefreshAsync().ConfigureAwait(false);
                    _autoReconnectEngine.NotifyRadioStateChanged(radio);
                    await RefreshDevicesAsync().ConfigureAwait(false);
                    _autoReconnectEngine.TriggerEvaluationPass();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error recovering Bluetooth state after Windows resume.");
                }
            });
        }
    }

    private async Task MergeAndNotifyDeviceAsync(
        BluetoothDeviceInfo incoming,
        bool isUpdate,
        CancellationToken cancellationToken)
    {
        var now = _clock.UtcNow;
        ConnectionState? previousState = null;
        bool availabilityTurnedOn = false;

        BluetoothDeviceInfo merged;
        if (_devices.TryGetValue(incoming.DeviceId, out var existing))
        {
            previousState = existing.ConnectionState;
            availabilityTurnedOn = !existing.IsAvailable && incoming.IsAvailable;

            // Preserve user local preferences and timestamps
            existing.DeviceName = string.IsNullOrWhiteSpace(incoming.DeviceName) ? existing.DeviceName : incoming.DeviceName;
            existing.DeviceType = incoming.DeviceType != BluetoothProtocolType.Unknown ? incoming.DeviceType : existing.DeviceType;
            existing.Category = incoming.Category != BluetoothDeviceCategory.Unknown ? incoming.Category : existing.Category;
            existing.BluetoothAddress = incoming.BluetoothAddress ?? existing.BluetoothAddress;
            existing.RawBluetoothAddress = incoming.RawBluetoothAddress != 0 ? incoming.RawBluetoothAddress : existing.RawBluetoothAddress;
            existing.ContainerId = incoming.ContainerId ?? existing.ContainerId;
            existing.IsPaired = incoming.IsPaired;
            existing.IsAvailable = incoming.IsAvailable;
            existing.IsConnectable = incoming.IsConnectable;
            existing.HasAudioEndpoint = incoming.HasAudioEndpoint || existing.HasAudioEndpoint;
            existing.HasAudioPlaybackSink = incoming.HasAudioPlaybackSink || existing.HasAudioPlaybackSink;
            existing.SignalStrengthDbm = incoming.SignalStrengthDbm ?? existing.SignalStrengthDbm;
            existing.LastSeen = now;

            // Don't overwrite an active Connecting state with stale Disconnected watcher noise unless truly Connected
            if (incoming.ConnectionState == ConnectionState.Connected || existing.ConnectionState != ConnectionState.Connecting)
            {
                existing.ConnectionState = incoming.ConnectionState;
            }

            if (incoming.ConnectionState == ConnectionState.Connected)
            {
                existing.LastConnected = now;
            }
            else if (existing.ConnectionState != ConnectionState.Connected)
            {
                ClearBatteryTelemetry(existing);
            }

            ApplySupportMetadata(existing);
            merged = existing;
        }
        else
        {
            incoming.FirstSeen = now;
            incoming.LastSeen = now;
            ApplySupportMetadata(incoming);
            _devices[incoming.DeviceId] = incoming;
            merged = incoming;
        }

        try
        {
            await _deviceRepository.UpsertAsync(merged, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist Bluetooth device {Id}.", merged.DeviceId);
        }

        var snapshot = merged.Clone();
        DeviceAddedOrUpdated?.Invoke(this, new DeviceDiscoveredEventArgs(snapshot, isUpdate));

        if (previousState.HasValue && previousState.Value != snapshot.ConnectionState)
        {
            HandleStateTransition(snapshot, previousState.Value, snapshot.ConnectionState,
                isManualDisconnect: _manualDisconnectInFlight.ContainsKey(snapshot.DeviceId));
        }

        _autoReconnectEngine.NotifyDeviceObserved(snapshot, availabilityTurnedOn);
        UpdateBleAdvertisementTargets();

        // Universal invariant for AutoRePairOnDisconnect devices:
        // If radio is ON and a whitelisted device is observed Paired + Disconnected by ANY path
        // (power-off, radio off/on, USB dongle replug, sleep/resume, app restart, Windows Settings disconnect),
        // automatically unpair it to clear stale link keys and immediately start listening for Pairing Mode.
        if (snapshot.AutoRePairOnDisconnect
            && snapshot.IsPaired
            && snapshot.ConnectionState != ConnectionState.Connected
            && _radioService.CurrentStatus.IsEnabled
            && _radioService.CurrentStatus.IsAdapterAvailable)
        {
            var delay = previousState == ConnectionState.Connected
                ? TimeSpan.FromMilliseconds(700)
                : TimeSpan.FromMilliseconds(250);
            _ = TriggerAutoUnpairForRePairAsync(snapshot.DeviceId, delay);
        }
    }

    private void ApplyVerifiedConnectionState(string deviceId, ConnectionState newState, bool isManualDisconnect)
    {
        if (!_devices.TryGetValue(deviceId, out var device))
        {
            return;
        }

        var previous = device.ConnectionState;
        if (previous == newState)
        {
            return;
        }

        var now = _clock.UtcNow;
        device.ConnectionState = newState;
        device.LastSeen = now;
        if (newState == ConnectionState.Connected)
        {
            device.LastConnected = now;
            _ = _deviceRepository.UpdateLastConnectedAsync(device.DeviceId, now);
        }

        var snapshot = device.Clone();
        DeviceAddedOrUpdated?.Invoke(this, new DeviceDiscoveredEventArgs(snapshot, isUpdate: true));
        HandleStateTransition(snapshot, previous, newState, isManualDisconnect);
        _autoReconnectEngine.NotifyDeviceObserved(snapshot);
        UpdateBleAdvertisementTargets();
    }

    private void HandleStateTransition(
        BluetoothDeviceInfo device,
        ConnectionState previous,
        ConnectionState current,
        bool isManualDisconnect)
    {
        DeviceConnectionStateChanged?.Invoke(this, new DeviceStateChangedEventArgs(device, previous, current));

        if (previous == ConnectionState.Connected && current == ConnectionState.Disconnected)
        {
            if (_devices.TryGetValue(device.DeviceId, out var liveDev) && ClearBatteryTelemetry(liveDev))
            {
                DeviceAddedOrUpdated?.Invoke(this, new DeviceDiscoveredEventArgs(liveDev.Clone(), isUpdate: true));
            }

            // If user opted this device into Auto Unpair & Re-Pair mode (e.g. DualShock 4 on BT 2.0),
            // automatically unpair it to purge stale link keys and wait for Pairing Mode instead of reporting failure.
            if (device.AutoRePairOnDisconnect)
            {
                if (_suppressAutoUnpairUntilByDeviceId.TryGetValue(device.DeviceId, out var suppressUntil)
                    && _clock.UtcNow < suppressUntil)
                {
                    return;
                }

                _isAutoRePairListenerPaused = false;
                _ = TriggerAutoUnpairForRePairAsync(device.DeviceId, delayBeforeUnpair: TimeSpan.FromMilliseconds(900));
                return;
            }

            var withinRadioGraceWindow = _clock.UtcNow < _suppressUnexpectedDisconnectUntilUtc;
            var unexpected = !isManualDisconnect && !withinRadioGraceWindow && _radioService.CurrentStatus.IsEnabled;
            _ = RecordHistoryAsync(
                device,
                unexpected ? ConnectionEventType.UnexpectedDisconnection : ConnectionEventType.Disconnected,
                unexpected ? "UnexpectedDisconnection" : "Disconnected",
                unexpected
                    ? "Device disconnected unexpectedly while Bluetooth radio was active."
                    : withinRadioGraceWindow
                        ? "Device disconnected during Bluetooth radio state transition."
                        : null);

            if (unexpected)
            {
                _notificationService.NotifyDisconnected(device, unexpected: true);
            }
        }
        else if (current == ConnectionState.Connected)
        {
            if (device.AutoRePairOnDisconnect)
            {
                // Device is connected -> re-evaluate listener so scanning stops immediately if no other devices wait
                EvaluateAutoRePairListener();
            }

            _ = RefreshBatteryLevelsAsync(delayBeforeRead: TimeSpan.FromMilliseconds(700));
        }
    }

    private void EnforceAutoUnpairForDisconnectedTargets()
    {
        if (!_radioService.CurrentStatus.IsEnabled || !_radioService.CurrentStatus.IsAdapterAvailable)
        {
            return;
        }

        foreach (var dev in _devices.Values)
        {
            if (dev.AutoRePairOnDisconnect
                && dev.IsPaired
                && dev.ConnectionState != ConnectionState.Connected)
            {
                _ = TriggerAutoUnpairForRePairAsync(dev.DeviceId, TimeSpan.FromMilliseconds(250));
            }
        }
    }

    private async Task TriggerAutoUnpairForRePairAsync(string deviceId, TimeSpan delayBeforeUnpair)
    {
        if (_disposed) return;

        // Do not attempt unpair while Bluetooth radio is OFF — Windows cannot remove pairing keys
        // while the adapter is down; EnforceAutoUnpairForDisconnectedTargets will run once radio turns back ON.
        if (!_radioService.CurrentStatus.IsEnabled || !_radioService.CurrentStatus.IsAdapterAvailable)
        {
            return;
        }

        if (_suppressAutoUnpairUntilByDeviceId.TryGetValue(deviceId, out var suppressUntil)
            && _clock.UtcNow < suppressUntil)
        {
            return;
        }

        if (!_autoUnpairInProgressById.TryAdd(deviceId, 1))
        {
            return;
        }

        try
        {
            if (delayBeforeUnpair > TimeSpan.Zero)
            {
                await _clock.DelayAsync(delayBeforeUnpair, CancellationToken.None).ConfigureAwait(false);
            }

            if (_disposed
                || !_radioService.CurrentStatus.IsEnabled
                || !_radioService.CurrentStatus.IsAdapterAvailable
                || !_devices.TryGetValue(deviceId, out var device))
            {
                return;
            }

            // Re-check: if device reconnected on its own, is within post-repair grace window, or user turned off AutoRePair
            if (!device.AutoRePairOnDisconnect
                || device.ConnectionState == ConnectionState.Connected
                || (_suppressAutoUnpairUntilByDeviceId.TryGetValue(deviceId, out var suppressNow) && _clock.UtcNow < suppressNow))
            {
                return;
            }

            const int maxUnpairAttempts = 4;
            UnpairOutcome? unpair = null;
            for (int attempt = 1; attempt <= maxUnpairAttempts; attempt++)
            {
                if (_disposed
                    || !_radioService.CurrentStatus.IsEnabled
                    || !_radioService.CurrentStatus.IsAdapterAvailable
                    || !_devices.TryGetValue(deviceId, out device)
                    || !device.AutoRePairOnDisconnect
                    || device.ConnectionState == ConnectionState.Connected
                    || (_suppressAutoUnpairUntilByDeviceId.TryGetValue(deviceId, out var suppressCheck) && _clock.UtcNow < suppressCheck))
                {
                    return;
                }

                _autoReconnectEngine.NotifyDeviceRemoved(deviceId);
                unpair = await _pairingService.UnpairDeviceAsync(device.DeviceId, device.RawBluetoothAddress, CancellationToken.None)
                    .ConfigureAwait(false);

                if (unpair.IsSuccess)
                {
                    break;
                }

                _logger.LogWarning(
                    "Auto-Unpair attempt {Attempt}/{Max} for '{Device}' did not succeed yet: {Message}",
                    attempt, maxUnpairAttempts, device.EffectiveDisplayName, unpair.Message);

                if (attempt < maxUnpairAttempts)
                {
                    await _clock.DelayAsync(TimeSpan.FromMilliseconds(1200), CancellationToken.None).ConfigureAwait(false);
                }
            }

            if (unpair is null || !unpair.IsSuccess)
            {
                return;
            }

            _isAutoRePairListenerPaused = false;
            device.IsPaired = false;
            device.IsAvailable = false;
            device.ConnectionState = ConnectionState.Disconnected;
            device.LastError = "Auto-unpaired. Press Pairing Mode (e.g. SHARE + PS) to auto-pair & connect.";

            await RecordHistoryAsync(
                device,
                ConnectionEventType.AutoUnpairedForRePair,
                "AutoUnpaired",
                "Cleared stale pairing key automatically; waiting for device Pairing Mode.");

            DeviceAddedOrUpdated?.Invoke(this, new DeviceDiscoveredEventArgs(device.Clone(), isUpdate: true));
            EvaluateAutoRePairListener();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during Auto-Unpair for Re-Pair on device {DeviceId}.", deviceId);
        }
        finally
        {
            _autoUnpairInProgressById.TryRemove(deviceId, out _);
        }
    }

    private bool HasPendingAutoRePairTargets() =>
        _devices.Values.Any(d =>
            d.AutoRePairOnDisconnect
            && !string.IsNullOrWhiteSpace(d.BluetoothAddress)
            && d.ConnectionState != ConnectionState.Connected
            && !d.IsPaired);

    private void EvaluateAutoRePairListener()
    {
        if (_disposed || !_started)
        {
            return;
        }

        var shouldRun = !_isAutoRePairListenerPaused
                        && !_isManualScanActive
                        && _autoRePairInProgressByMac.IsEmpty
                        && _radioService.CurrentStatus.IsEnabled
                        && _radioService.CurrentStatus.IsAdapterAvailable
                        && HasPendingAutoRePairTargets();

        if (!shouldRun)
        {
            StopAutoRePairListener();
            return;
        }

        lock (_autoRePairLock)
        {
            if (_autoRePairLoopCts is not null && !_autoRePairLoopCts.IsCancellationRequested)
            {
                return;
            }

            _autoRePairLoopCts = new CancellationTokenSource();
            var token = _autoRePairLoopCts.Token;
            SetAutoRePairListenerActive(true);
            _autoRePairLoopTask = Task.Run(() => RunAutoRePairListenerLoopAsync(token), CancellationToken.None);
            _logger.LogInformation("Started smart Auto Re-Pair listener for explicitly whitelisted offline device(s).");
        }
    }

    private void StopAutoRePairListener(bool stopUnderlyingScanner = true)
    {
        CancellationTokenSource? toCancel;
        lock (_autoRePairLock)
        {
            toCancel = _autoRePairLoopCts;
            _autoRePairLoopCts = null;
        }

        if (toCancel is not null)
        {
            try { toCancel.Cancel(); } catch { }
            toCancel.Dispose();
        }

        if (stopUnderlyingScanner && _isAutoRePairListenerActive && !_isManualScanActive)
        {
            _ = _pairingService.StopNearbyScanAsync(CancellationToken.None);
        }

        SetAutoRePairListenerActive(false);
    }

    private void SetAutoRePairListenerActive(bool active)
    {
        if (_isAutoRePairListenerActive == active)
        {
            return;
        }

        _isAutoRePairListenerActive = active;
        AutoRePairListenerStateChanged?.Invoke(this, active);
    }

    private async Task RunAutoRePairListenerLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!HasPendingAutoRePairTargets() || _isManualScanActive || _isAutoRePairListenerPaused || !_radioService.CurrentStatus.IsEnabled)
                {
                    break;
                }

                // Duty-cycled inquiry: 6s active scan -> stop -> 5s rest to avoid Bluetooth 2.0 radio lag on other controllers
                await _pairingService.StartNearbyScanAsync(token).ConfigureAwait(false);
                await _clock.DelayAsync(TimeSpan.FromSeconds(6), token).ConfigureAwait(false);

                if (token.IsCancellationRequested || _isManualScanActive)
                {
                    break;
                }

                await _pairingService.StopNearbyScanAsync(CancellationToken.None).ConfigureAwait(false);

                if (!HasPendingAutoRePairTargets())
                {
                    break;
                }

                await _clock.DelayAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped immediately upon pairing, pause, manual scan, or radio off
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Auto Re-Pair listener loop encountered an error.");
        }
        finally
        {
            if (!_isManualScanActive)
            {
                try
                {
                    await _pairingService.StopNearbyScanAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore shutdown scan stop failure
                }
            }

            lock (_autoRePairLock)
            {
                if (_autoRePairLoopCts?.Token == token)
                {
                    _autoRePairLoopCts.Dispose();
                    _autoRePairLoopCts = null;
                }
            }

            SetAutoRePairListenerActive(false);
        }
    }

    private void OnNearbyDeviceForAutoRePair(object? sender, DiscoveredNearbyDevice nearby)
    {
        if (_disposed
            || _isManualScanActive
            || _isAutoRePairListenerPaused
            || !nearby.IsPresent
            || string.IsNullOrWhiteSpace(nearby.BluetoothAddress))
        {
            return;
        }

        // Strict MAC whitelist check: ONLY auto-pair devices explicitly opted in by the user
        var target = _devices.Values.FirstOrDefault(d =>
            d.AutoRePairOnDisconnect
            && !string.IsNullOrWhiteSpace(d.BluetoothAddress)
            && d.BluetoothAddress.Equals(nearby.BluetoothAddress, StringComparison.OrdinalIgnoreCase)
            && d.ConnectionState != ConnectionState.Connected);

        if (target is null)
        {
            return;
        }

        var normalizedMac = nearby.BluetoothAddress.ToUpperInvariant();
        if (_autoRePairCooldownUntilByMac.TryGetValue(normalizedMac, out var cooldownUntil)
            && _clock.UtcNow < cooldownUntil)
        {
            return;
        }

        if (!_autoRePairInProgressByMac.TryAdd(normalizedMac, 1))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            bool shouldReevaluateAfterRelease = false;
            try
            {
                _logger.LogInformation(
                    "Whitelisted Auto Re-Pair device '{Device}' ({Mac}) detected in Pairing Mode. Stopping scan and auto-pairing...",
                    target.EffectiveDisplayName,
                    normalizedMac);

                // Stop scanning IMMEDIATELY before pairing
                StopAutoRePairListener(stopUnderlyingScanner: true);

                var options = new PairingOptions
                {
                    AutoTryDefaultPin0000 = true,
                    DefaultPin = "0000",
                    DeviceCategory = target.Category
                };

                var outcome = await _pairingService.PairDeviceAsync(
                    nearby.DeviceId,
                    _ => Task.FromResult(new PairingPromptResponse(Accepted: true, EnteredPin: "0000")),
                    options,
                    CancellationToken.None).ConfigureAwait(false);

                if (outcome.IsSuccess)
                {
                    var now = _clock.UtcNow;
                    _autoRePairCooldownUntilByMac.TryRemove(normalizedMac, out _);
                    _suppressAutoUnpairUntilByDeviceId[target.DeviceId] = now.AddSeconds(6);
                    target.IsPaired = true;
                    target.IsAvailable = true;
                    target.ConnectionState = ConnectionState.Connected;
                    target.LastConnected = now;
                    target.LastSeen = now;
                    target.LastError = null;

                    await _deviceRepository.UpsertAsync(target, CancellationToken.None).ConfigureAwait(false);
                    DeviceAddedOrUpdated?.Invoke(this, new DeviceDiscoveredEventArgs(target.Clone(), isUpdate: true));

                    await RecordHistoryAsync(
                        target,
                        ConnectionEventType.AutoRePaired,
                        "Paired",
                        "Automatically re-paired by whitelisted MAC address; discovery scan stopped.");

                    _notificationService.NotifyConnected(target);
                    _logger.LogInformation("Auto Re-Pair succeeded for '{Device}' ({Mac}); scanning remains stopped.",
                        target.EffectiveDisplayName, normalizedMac);

                    // Refresh paired device list cleanly; listener will NOT restart because target is now paired & connected!
                    await RefreshDevicesAsync(CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    _logger.LogWarning("Auto Re-Pair attempt for '{Device}' ({Mac}) did not complete: {Message}",
                        target.EffectiveDisplayName, normalizedMac, outcome.Message);
                    _autoRePairCooldownUntilByMac[normalizedMac] = _clock.UtcNow.AddSeconds(8);
                    target.LastError = $"Auto Re-Pair retrying next Pairing Mode ({outcome.Status}).";
                    DeviceAddedOrUpdated?.Invoke(this, new DeviceDiscoveredEventArgs(target.Clone(), isUpdate: true));

                    await _clock.DelayAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
                    shouldReevaluateAfterRelease = true;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error during Auto Re-Pair execution for {Mac}.", normalizedMac);
                _autoRePairCooldownUntilByMac[normalizedMac] = _clock.UtcNow.AddSeconds(5);
                shouldReevaluateAfterRelease = true;
            }
            finally
            {
                _autoRePairInProgressByMac.TryRemove(normalizedMac, out _);
                if (shouldReevaluateAfterRelease)
                {
                    EvaluateAutoRePairListener();
                }
            }
        });
    }

    private void StartBatteryPollingLoop()
    {
        if (_batteryService is null)
        {
            return;
        }

        StopBatteryPollingLoop();
        _batteryPollCts = new CancellationTokenSource();
        var token = _batteryPollCts.Token;
        _batteryPollTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            try
            {
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    if (_disposed || !_radioService.CurrentStatus.IsEnabled)
                    {
                        continue;
                    }

                    await RefreshBatteryLevelsAsync(delayBeforeRead: TimeSpan.Zero, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Periodic battery polling loop ended unexpectedly.");
            }
        }, CancellationToken.None);
    }

    private void StopBatteryPollingLoop()
    {
        var cts = Interlocked.Exchange(ref _batteryPollCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        _batteryPollTask = null;
    }

    private async Task RefreshBatteryLevelsAsync(TimeSpan delayBeforeRead, CancellationToken cancellationToken = default)
    {
        if (_disposed || _batteryService is null || !_radioService.CurrentStatus.IsEnabled)
        {
            return;
        }

        if (delayBeforeRead > TimeSpan.Zero)
        {
            try
            {
                await _clock.DelayAsync(delayBeforeRead, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        if (_disposed || !_radioService.CurrentStatus.IsEnabled)
        {
            return;
        }

        var connected = _devices.Values
            .Where(d => d.ConnectionState == ConnectionState.Connected)
            .Select(d => d.Clone())
            .ToList();

        if (connected.Count == 0)
        {
            return;
        }

        if (!await _batteryRefreshLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var readings = await _batteryService.ReadBatteryLevelsAsync(connected, cancellationToken).ConfigureAwait(false);

            foreach (var pair in readings)
            {
                if (!_devices.TryGetValue(pair.Key, out var live) || live.ConnectionState != ConnectionState.Connected)
                {
                    continue;
                }

                var reading = pair.Value;
                var clampedPct = Math.Clamp(reading.Percentage, 0, 100);
                var changed = live.BatteryLevelPercent != clampedPct
                              || live.IsBatteryCharging != reading.IsCharging
                              || live.BatterySource != reading.Source
                              || !string.Equals(live.BatterySourceDetails, reading.Details, StringComparison.Ordinal);

                live.BatteryLevelPercent = clampedPct;
                live.IsBatteryCharging = reading.IsCharging;
                live.BatterySource = reading.Source;
                live.BatterySourceDetails = reading.Details;
                live.BatteryUpdatedAt = reading.MeasuredAt;

                if (changed)
                {
                    DeviceAddedOrUpdated?.Invoke(this, new DeviceDiscoveredEventArgs(live.Clone(), isUpdate: true));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Battery level refresh encountered an error.");
        }
        finally
        {
            _batteryRefreshLock.Release();
        }
    }

    private static bool ClearBatteryTelemetry(BluetoothDeviceInfo device)
    {
        var hadValue = device.BatteryLevelPercent.HasValue || device.BatterySource != BatteryReadingSource.None;
        device.BatteryLevelPercent = null;
        device.IsBatteryCharging = null;
        device.BatterySource = BatteryReadingSource.None;
        device.BatterySourceDetails = null;
        device.BatteryUpdatedAt = null;
        return hadValue;
    }

    private void ApplySupportMetadata(BluetoothDeviceInfo device)
    {
        var (level, mechanism, details) = _connectionManager.EvaluateSupport(device);
        device.SupportLevel = level;
        device.PreferredMechanism = mechanism;
        device.SupportDetails = details;
    }

    private void UpdateBleAdvertisementTargets()
    {
        var settings = _settingsService.Current;
        var enabled = settings.EnableBleAdvertisementAssist
                      && settings.AutoReconnectGloballyEnabled
                      && _radioService.CurrentStatus.IsEnabled;

        if (!enabled)
        {
            _discovery.SetBleAdvertisementAssistTargets(Array.Empty<ulong>(), enabled: false);
            return;
        }

        var bleTargets = _devices.Values
            .Where(d => d.IsPaired
                        && d.AutoReconnectEnabled
                        && d.DeviceType is BluetoothProtocolType.LowEnergy or BluetoothProtocolType.DualMode
                        && d.ConnectionState != ConnectionState.Connected
                        && d.RawBluetoothAddress != 0)
            .Select(d => d.RawBluetoothAddress)
            .Distinct()
            .ToArray();

        _discovery.SetBleAdvertisementAssistTargets(bleTargets, bleTargets.Length > 0);
    }

    private async Task RecordHistoryAsync(
        BluetoothDeviceInfo device,
        ConnectionEventType eventType,
        string result,
        string? errorMessage)
    {
        var entry = new ConnectionHistoryEntry
        {
            DeviceId = device.DeviceId,
            DeviceDisplayName = device.EffectiveDisplayName,
            Timestamp = _clock.UtcNow,
            EventType = eventType,
            Result = result,
            ErrorMessage = errorMessage
        };

        try
        {
            await _historyRepository.AddAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to persist monitoring history record.");
        }

        HistoryEntryRecorded?.Invoke(this, entry);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync().ConfigureAwait(false);
        _syncLock.Dispose();
        _batteryRefreshLock.Dispose();
    }
}
