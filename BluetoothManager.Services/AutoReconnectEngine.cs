using System.Collections.Concurrent;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Events;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using Microsoft.Extensions.Logging;

namespace BluetoothManager.Services;

/// <summary>
/// Production automatic Bluetooth reconnection engine.
/// Features:
/// - Priority-ordered dispatch queue (lower Priority value connects first)
/// - Per-device concurrency locking preventing duplicate simultaneous attempts
/// - Configurable exponential backoff with maximum retry ceiling
/// - Independent connection state verification before reporting success
/// - Immediate cancellation when device becomes unavailable, disabled, connected, radio turns off, or OS sleeps
/// - Manual disconnect cooldown suppression so user disconnects are respected
/// - Never initiates pairing or modifies Windows pairing records
/// </summary>
public sealed class AutoReconnectEngine : IAutoReconnectEngine
{
    private readonly IBluetoothConnectionManager _connectionManager;
    private readonly IDeviceRepository _deviceRepository;
    private readonly IConnectionHistoryRepository _historyRepository;
    private readonly INotificationService _notificationService;
    private readonly IClock _clock;
    private readonly ILogger<AutoReconnectEngine> _logger;

    private readonly ConcurrentDictionary<string, DeviceWorkerEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _queueLock = new();
    private readonly PriorityQueue<string, (int Priority, long Sequence)> _dispatchQueue = new();
    private readonly HashSet<string> _queuedIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _queueSignal = new(0);

    private CancellationTokenSource? _engineCts;
    private Task? _dispatcherTask;
    private SemaphoreSlim _concurrencyGate = new(2, 2);
    private long _sequenceCounter;

    private RetryPolicyConfig _retryPolicy = new();
    private volatile bool _isRunning;
    private volatile bool _isGloballyEnabled = true;
    private volatile bool _isRadioOn = true;
    private volatile bool _isSystemSuspended;
    private bool _disposed;

    public event EventHandler<ReconnectionStatusEventArgs>? ReconnectionStatusChanged;
    public event EventHandler<ConnectionHistoryEntry>? ActivityRecorded;

    public bool IsRunning => _isRunning;
    public bool IsGloballyEnabled => _isGloballyEnabled;

    public int ActiveWaitingCount => _entries.Values.Count(e =>
        e.State is ReconnectTrackingState.Queued
            or ReconnectTrackingState.Connecting
            or ReconnectTrackingState.Verifying
            or ReconnectTrackingState.BackoffWaiting);

    public AutoReconnectEngine(
        IBluetoothConnectionManager connectionManager,
        IDeviceRepository deviceRepository,
        IConnectionHistoryRepository historyRepository,
        INotificationService notificationService,
        IClock clock,
        ILogger<AutoReconnectEngine> logger)
    {
        _connectionManager = connectionManager;
        _deviceRepository = deviceRepository;
        _historyRepository = historyRepository;
        _notificationService = notificationService;
        _clock = clock;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _isRunning)
        {
            return Task.CompletedTask;
        }

        _engineCts = new CancellationTokenSource();
        _isRunning = true;
        _dispatcherTask = Task.Run(() => RunDispatcherLoopAsync(_engineCts.Token), CancellationToken.None);
        _logger.LogInformation("AutoReconnectEngine started (GloballyEnabled={Enabled}, MaxConcurrent={Max}).",
            _isGloballyEnabled, _retryPolicy.MaxConcurrentAttempts);

        TriggerEvaluationPass();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (!_isRunning)
        {
            return;
        }

        _isRunning = false;
        CancelAllWorkers("AutoReconnectEngine stopped");

        if (_engineCts is not null)
        {
            await _engineCts.CancelAsync().ConfigureAwait(false);
        }

        if (_dispatcherTask is not null)
        {
            try
            {
                await _dispatcherTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Shutdown timeout or cancellation
            }
            _dispatcherTask = null;
        }

        _engineCts?.Dispose();
        _engineCts = null;
        _logger.LogInformation("AutoReconnectEngine stopped.");
    }

    public void ApplySettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var wasEnabled = _isGloballyEnabled;
        _isGloballyEnabled = settings.AutoReconnectGloballyEnabled;
        var newPolicy = settings.ToRetryPolicy();

        if (newPolicy.MaxConcurrentAttempts != _retryPolicy.MaxConcurrentAttempts)
        {
            var oldGate = _concurrencyGate;
            _concurrencyGate = new SemaphoreSlim(newPolicy.MaxConcurrentAttempts, newPolicy.MaxConcurrentAttempts);
            // Old gate left for GC once active callers release it
            _ = oldGate;
        }

        _retryPolicy = newPolicy;

        if (!_isGloballyEnabled)
        {
            CancelAllWorkers("Global automatic reconnection disabled");
            foreach (var entry in _entries.Values)
            {
                if (entry.Device.ConnectionState != ConnectionState.Connected)
                {
                    UpdateEntryState(entry, ReconnectTrackingState.Disabled, 0, null, "Global auto-reconnect disabled.");
                }
            }
        }
        else if (!wasEnabled)
        {
            TriggerEvaluationPass();
        }
    }

    public void NotifyDeviceObserved(BluetoothDeviceInfo device, bool availabilityJustTurnedOn = false)
    {
        if (_disposed)
        {
            return;
        }

        var entry = _entries.GetOrAdd(device.DeviceId, _ => new DeviceWorkerEntry(device.Clone()));
        var previousDevice = entry.Device;
        var wasAutoEnabled = previousDevice.AutoReconnectEnabled;
        var wasAvailable = previousDevice.IsAvailable;
        var wasConnected = previousDevice.ConnectionState == ConnectionState.Connected;

        entry.Device = device.Clone();

        // Device is connected -> cancel any pending retries, reset counters
        if (device.ConnectionState == ConnectionState.Connected)
        {
            entry.SuppressedByManualDisconnect = false;
            entry.CancelWorker();
            entry.RetryCount = 0;
            UpdateEntryState(entry, ReconnectTrackingState.Connected, 0, null, null);
            return;
        }

        // If device disappeared / went unavailable, stop retrying and clear manual-disconnect suppression
        // so that when the device returns later it can auto-reconnect cleanly.
        if (!device.IsAvailable)
        {
            entry.SuppressedByManualDisconnect = false;
            entry.CancelWorker();
            entry.RetryCount = 0;
            UpdateEntryState(entry, ReconnectTrackingState.Idle, 0, null, "Device is currently unavailable.");
            return;
        }

        // If device just became available again, reset exhausted retry counters and manual disconnect suppression
        if (availabilityJustTurnedOn || (!wasAvailable && device.IsAvailable))
        {
            entry.SuppressedByManualDisconnect = false;
            entry.RetryCount = 0;
            if (entry.State == ReconnectTrackingState.MaxRetriesReached)
            {
                entry.State = ReconnectTrackingState.Idle;
            }
        }

        // User toggled AutoReconnect OFF -> stop any active attempt immediately
        if (!device.AutoReconnectEnabled)
        {
            entry.CancelWorker();
            entry.RetryCount = 0;
            UpdateEntryState(entry, ReconnectTrackingState.Disabled, 0, null, null);
            return;
        }

        // User toggled AutoReconnect ON -> clear suppression and retry exhaustion
        if (!wasAutoEnabled && device.AutoReconnectEnabled)
        {
            entry.SuppressedByManualDisconnect = false;
            entry.RetryCount = 0;
            if (entry.State is ReconnectTrackingState.Disabled or ReconnectTrackingState.MaxRetriesReached or ReconnectTrackingState.SuppressedByManualDisconnect)
            {
                entry.State = ReconnectTrackingState.Idle;
            }
        }

        // If device just disconnected unexpectedly (and wasn't manually disconnected), reset retry count
        if (wasConnected && device.ConnectionState == ConnectionState.Disconnected && !entry.SuppressedByManualDisconnect)
        {
            entry.RetryCount = 0;
        }

        EvaluateAndEnqueue(entry);
    }

    public void NotifyDeviceRemoved(string deviceId)
    {
        if (_entries.TryRemove(deviceId, out var entry))
        {
            entry.CancelWorker();
            entry.AttemptGate.Dispose();
        }
    }

    public void NotifyRadioStateChanged(RadioStatusInfo radioStatus)
    {
        var wasOn = _isRadioOn;
        _isRadioOn = radioStatus.IsEnabled && radioStatus.IsAdapterAvailable;

        if (!_isRadioOn)
        {
            CancelAllWorkers("Bluetooth radio turned off or adapter unavailable");
            foreach (var entry in _entries.Values)
            {
                if (entry.Device.ConnectionState != ConnectionState.Connected)
                {
                    UpdateEntryState(entry, ReconnectTrackingState.Idle, 0, null, "Bluetooth radio is unavailable.");
                }
            }
        }
        else if (!wasOn && _isRadioOn)
        {
            _logger.LogInformation("Bluetooth radio became available; scheduling auto-reconnect evaluation.");
            foreach (var entry in _entries.Values)
            {
                entry.RetryCount = 0;
                entry.SuppressedByManualDisconnect = false;
            }
            TriggerEvaluationPass();
        }
    }

    public void NotifySystemPowerChanged(SystemPowerMode powerMode)
    {
        switch (powerMode)
        {
            case SystemPowerMode.Suspend:
            case SystemPowerMode.Shutdown:
                _isSystemSuspended = true;
                CancelAllWorkers($"Windows power transition: {powerMode}");
                break;

            case SystemPowerMode.Resume:
                _isSystemSuspended = false;
                foreach (var entry in _entries.Values)
                {
                    entry.RetryCount = 0;
                    entry.SuppressedByManualDisconnect = false;
                }
                TriggerEvaluationPass();
                break;
        }
    }

    public void TriggerEvaluationPass()
    {
        if (!_isRunning || !_isGloballyEnabled || !_isRadioOn || _isSystemSuspended)
        {
            return;
        }

        var ordered = _entries.Values
            .OrderBy(e => e.Device.Priority)
            .ThenByDescending(e => e.Device.LastConnected ?? DateTimeOffset.MinValue)
            .ThenBy(e => e.Device.EffectiveDisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var entry in ordered)
        {
            EvaluateAndEnqueue(entry);
        }
    }

    public async Task<ConnectionAttemptOutcome> ManualConnectAsync(
        BluetoothDeviceInfo device,
        CancellationToken cancellationToken = default)
    {
        var entry = _entries.GetOrAdd(device.DeviceId, _ => new DeviceWorkerEntry(device.Clone()));
        entry.Device = device.Clone();
        entry.SuppressedByManualDisconnect = false;
        entry.RetryCount = 0;

        // Cancel any background backoff loop so manual request executes immediately without conflict
        entry.CancelWorker();

        if (!_isRadioOn)
        {
            var radioFail = ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.RadioUnavailable,
                ConnectionMechanismType.None,
                "Bluetooth radio is turned off or unavailable.");
            await RecordHistoryAsync(device, ConnectionEventType.ManualConnectRequested, radioFail.Result.ToString(), radioFail.Message, cancellationToken)
                .ConfigureAwait(false);
            return radioFail;
        }

        // Prevent duplicate simultaneous connection attempt for the same device
        if (!await entry.AttemptGate.WaitAsync(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false))
        {
            return ConnectionAttemptOutcome.Failure(
                ConnectionAttemptResult.Failed,
                ConnectionMechanismType.None,
                "A connection attempt for this device is already in progress.");
        }

        try
        {
            await RecordHistoryAsync(device, ConnectionEventType.ManualConnectRequested, "Started", null, cancellationToken)
                .ConfigureAwait(false);

            UpdateEntryState(entry, ReconnectTrackingState.Connecting, 1, null, "Manual connection requested...");
            var timeout = TimeSpan.FromSeconds(_retryPolicy.ConnectionTimeoutSeconds);
            var outcome = await _connectionManager.ConnectAsync(entry.Device, timeout, cancellationToken).ConfigureAwait(false);

            await HandleOutcomeAsync(entry, outcome, isManual: true, attemptNumber: 1, cancellationToken).ConfigureAwait(false);
            return outcome;
        }
        finally
        {
            entry.AttemptGate.Release();
        }
    }

    public async Task<ConnectionAttemptOutcome> ManualDisconnectAsync(
        BluetoothDeviceInfo device,
        CancellationToken cancellationToken = default)
    {
        var entry = _entries.GetOrAdd(device.DeviceId, _ => new DeviceWorkerEntry(device.Clone()));
        entry.Device = device.Clone();
        entry.SuppressedByManualDisconnect = true;
        entry.CancelWorker();

        await entry.AttemptGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RecordHistoryAsync(device, ConnectionEventType.ManualDisconnectRequested, "Started", null, cancellationToken)
                .ConfigureAwait(false);

            var timeout = TimeSpan.FromSeconds(_retryPolicy.ConnectionTimeoutSeconds);
            var outcome = await _connectionManager.DisconnectAsync(entry.Device, timeout, cancellationToken).ConfigureAwait(false);

            if (outcome.IsDisconnectSuccess)
            {
                entry.Device.ConnectionState = ConnectionState.Disconnected;
                UpdateEntryState(entry, ReconnectTrackingState.SuppressedByManualDisconnect, 0, null,
                    "Disconnected by user. Auto-reconnect paused until device returns or manual connect.");
                await RecordHistoryAsync(device, ConnectionEventType.Disconnected, outcome.Result.ToString(), outcome.Message, cancellationToken)
                    .ConfigureAwait(false);
                _notificationService.NotifyDisconnected(entry.Device, unexpected: false);
            }
            else
            {
                await RecordHistoryAsync(device, ConnectionEventType.ManualDisconnectRequested, outcome.Result.ToString(),
                    outcome.ErrorDetails ?? outcome.Message, cancellationToken).ConfigureAwait(false);
            }

            return outcome;
        }
        finally
        {
            entry.AttemptGate.Release();
        }
    }

    public (ReconnectTrackingState State, int Attempt, int MaxAttempts, DateTimeOffset? NextRetryAt, string? LastError) GetDeviceTrackingState(string deviceId)
    {
        if (_entries.TryGetValue(deviceId, out var entry))
        {
            return (entry.State, entry.RetryCount, _retryPolicy.MaxRetryCount, entry.NextRetryAt, entry.LastError);
        }

        return (ReconnectTrackingState.Idle, 0, _retryPolicy.MaxRetryCount, null, null);
    }

    private void EvaluateAndEnqueue(DeviceWorkerEntry entry)
    {
        if (!_isRunning || !_isGloballyEnabled || !_isRadioOn || _isSystemSuspended)
        {
            return;
        }

        var dev = entry.Device;
        if (!dev.IsPaired || !dev.AutoReconnectEnabled || !dev.IsAvailable)
        {
            return;
        }

        if (dev.ConnectionState == ConnectionState.Connected)
        {
            UpdateEntryState(entry, ReconnectTrackingState.Connected, 0, null, null);
            return;
        }

        if (entry.SuppressedByManualDisconnect)
        {
            UpdateEntryState(entry, ReconnectTrackingState.SuppressedByManualDisconnect, 0, null,
                "Auto-reconnect paused after manual disconnect.");
            return;
        }

        if (entry.State is ReconnectTrackingState.Unsupported or ReconnectTrackingState.MaxRetriesReached)
        {
            return;
        }

        // Prevent duplicate queueing or overlapping workers for the same device
        if (entry.IsWorkerActive)
        {
            return;
        }

        lock (_queueLock)
        {
            if (!_queuedIds.Add(dev.DeviceId))
            {
                return;
            }

            var seq = Interlocked.Increment(ref _sequenceCounter);
            _dispatchQueue.Enqueue(dev.DeviceId, (dev.Priority, seq));
        }

        UpdateEntryState(entry, ReconnectTrackingState.Queued, entry.RetryCount, null, "Queued for automatic reconnection.");
        _queueSignal.Release();
    }

    private async Task RunDispatcherLoopAsync(CancellationToken engineToken)
    {
        while (!engineToken.IsCancellationRequested)
        {
            try
            {
                await _queueSignal.WaitAsync(engineToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            // Acquire a concurrency slot BEFORE dequeuing so the highest-priority queued device
            // always wins the next available slot deterministically (no thread-pool race).
            var gate = _concurrencyGate;
            try
            {
                await gate.WaitAsync(engineToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            string? deviceId;
            lock (_queueLock)
            {
                if (!_dispatchQueue.TryDequeue(out deviceId, out _))
                {
                    gate.Release();
                    continue;
                }
                _queuedIds.Remove(deviceId);
            }

            if (deviceId is null || !_entries.TryGetValue(deviceId, out var entry))
            {
                gate.Release();
                continue;
            }

            // Re-validate eligibility before spawning worker
            if (!CanAttemptAutoReconnect(entry))
            {
                gate.Release();
                continue;
            }

            var workerCts = entry.TryBeginWorker(engineToken);
            if (workerCts is null)
            {
                gate.Release();
                continue; // Already active (duplicate prevention)
            }

            _ = Task.Run(() => RunSingleAttemptAndScheduleRetryAsync(entry, workerCts, gate), CancellationToken.None);
        }
    }

    private async Task RunSingleAttemptAndScheduleRetryAsync(
        DeviceWorkerEntry entry,
        CancellationTokenSource workerCts,
        SemaphoreSlim acquiredGate)
    {
        var token = workerCts.Token;
        bool shouldScheduleBackoff = false;
        int retryNumberForBackoff = 0;

        try
        {
            try
            {
                token.ThrowIfCancellationRequested();

                // Per-device exclusive lock guarantees zero duplicate simultaneous connection attempts
                if (!await entry.AttemptGate.WaitAsync(0, token).ConfigureAwait(false))
                {
                    _logger.LogDebug("Skipping duplicate connection attempt for '{Device}'.", entry.Device.EffectiveDisplayName);
                    return;
                }

                try
                {
                    if (!CanAttemptAutoReconnect(entry))
                    {
                        UpdateEntryState(entry, ReconnectTrackingState.Idle, 0, null, "Reconnection stopped: preconditions changed.");
                        return;
                    }

                    var attemptNumber = entry.RetryCount + 1;
                    if (attemptNumber == 1)
                    {
                        await RecordHistoryAsync(
                            entry.Device,
                            ConnectionEventType.AutoReconnectScheduled,
                            "Scheduled",
                            $"Priority {entry.Device.Priority}",
                            token).ConfigureAwait(false);
                    }

                    // Step 3 of Engine spec: independently verify if already connected before connecting
                    var preState = await _connectionManager.VerifyConnectionStateAsync(entry.Device, token).ConfigureAwait(false);
                    if (preState == ConnectionState.Connected)
                    {
                        entry.Device.ConnectionState = ConnectionState.Connected;
                        entry.RetryCount = 0;
                        UpdateEntryState(entry, ReconnectTrackingState.Connected, 0, null, "Already connected.");
                        return;
                    }

                    entry.Device.LastAttemptAt = _clock.UtcNow;
                    UpdateEntryState(
                        entry,
                        ReconnectTrackingState.Connecting,
                        attemptNumber,
                        null,
                        attemptNumber == 1
                            ? "Attempting automatic reconnection..."
                            : $"Retry attempt {attemptNumber - 1} of {_retryPolicy.MaxRetryCount}...");

                    if (attemptNumber > 1)
                    {
                        await RecordHistoryAsync(
                            entry.Device,
                            ConnectionEventType.RetryAttempt,
                            $"Attempt {attemptNumber - 1}/{_retryPolicy.MaxRetryCount}",
                            null,
                            token).ConfigureAwait(false);
                    }

                    var timeout = TimeSpan.FromSeconds(_retryPolicy.ConnectionTimeoutSeconds);
                    var outcome = await _connectionManager.ConnectAsync(entry.Device, timeout, token).ConfigureAwait(false);

                    var canRetry = await HandleOutcomeAsync(entry, outcome, isManual: false, attemptNumber: attemptNumber, token)
                        .ConfigureAwait(false);

                    if (!canRetry)
                    {
                        return;
                    }

                    var nextRetryNumber = attemptNumber; // 1st failure -> retry 1
                    if (nextRetryNumber > _retryPolicy.MaxRetryCount)
                    {
                        UpdateEntryState(
                            entry,
                            ReconnectTrackingState.MaxRetriesReached,
                            _retryPolicy.MaxRetryCount,
                            null,
                            $"Stopped after {_retryPolicy.MaxRetryCount} failed retry attempt(s).");

                        await RecordHistoryAsync(
                            entry.Device,
                            ConnectionEventType.RetryExhausted,
                            "MaxRetriesReached",
                            entry.LastError ?? $"Reached maximum retry limit ({_retryPolicy.MaxRetryCount}).",
                            token).ConfigureAwait(false);

                        _notificationService.NotifyConnectionFailed(
                            entry.Device,
                            entry.LastError ?? $"Could not reconnect after {_retryPolicy.MaxRetryCount} retries.");
                        return;
                    }

                    entry.RetryCount = nextRetryNumber;
                    retryNumberForBackoff = nextRetryNumber;
                    shouldScheduleBackoff = true;
                }
                finally
                {
                    entry.AttemptGate.Release();
                }
            }
            finally
            {
                // Release global concurrency slot BEFORE sleeping in exponential backoff
                acquiredGate.Release();
            }

            if (shouldScheduleBackoff)
            {
                var delay = _retryPolicy.CalculateDelay(retryNumberForBackoff);
                var nextAt = _clock.UtcNow + delay;

                UpdateEntryState(
                    entry,
                    ReconnectTrackingState.BackoffWaiting,
                    retryNumberForBackoff,
                    nextAt,
                    $"Retrying in {Math.Ceiling(delay.TotalSeconds)}s (retry {retryNumberForBackoff}/{_retryPolicy.MaxRetryCount})...");

                _logger.LogInformation(
                    "Scheduling retry {Retry}/{Max} for '{Device}' in {DelaySeconds:F1}s.",
                    retryNumberForBackoff,
                    _retryPolicy.MaxRetryCount,
                    entry.Device.EffectiveDisplayName,
                    delay.TotalSeconds);

                await _clock.DelayAsync(delay, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            shouldScheduleBackoff = false;
            _logger.LogDebug("Reconnection worker cancelled for '{Device}'.", entry.Device.EffectiveDisplayName);
        }
        catch (Exception ex)
        {
            shouldScheduleBackoff = false;
            _logger.LogError(ex, "Unhandled error in AutoReconnectEngine worker for '{Device}'.", entry.Device.EffectiveDisplayName);
            UpdateEntryState(entry, ReconnectTrackingState.Idle, entry.RetryCount, null, ex.Message);
        }
        finally
        {
            entry.EndWorker(workerCts);
        }

        // Re-enqueue for the next priority-ordered attempt once backoff elapses
        if (shouldScheduleBackoff && !token.IsCancellationRequested && CanAttemptAutoReconnect(entry))
        {
            EvaluateAndEnqueue(entry);
        }
    }

    private async Task<bool> HandleOutcomeAsync(
        DeviceWorkerEntry entry,
        ConnectionAttemptOutcome outcome,
        bool isManual,
        int attemptNumber,
        CancellationToken token)
    {
        if (outcome.IsSuccess)
        {
            var now = _clock.UtcNow;
            entry.Device.ConnectionState = ConnectionState.Connected;
            entry.Device.LastConnected = now;
            entry.Device.LastSeen = now;
            entry.RetryCount = 0;

            try
            {
                await _deviceRepository.UpdateLastConnectedAsync(entry.Device.DeviceId, now, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to update LastConnected timestamp in database for {DeviceId}.", entry.Device.DeviceId);
            }

            UpdateEntryState(entry, ReconnectTrackingState.Connected, 0, null, outcome.Message);

            await RecordHistoryAsync(
                entry.Device,
                ConnectionEventType.Connected,
                outcome.Result.ToString(),
                outcome.Message,
                token).ConfigureAwait(false);

            if (outcome.Result != ConnectionAttemptResult.AlreadyConnected)
            {
                _notificationService.NotifyConnected(entry.Device);
            }

            return false; // Done
        }

        var errorText = string.IsNullOrWhiteSpace(outcome.ErrorDetails)
            ? outcome.Message
            : $"{outcome.Message} ({outcome.ErrorDetails})";

        if (outcome.Result == ConnectionAttemptResult.UnsupportedMechanism)
        {
            UpdateEntryState(entry, ReconnectTrackingState.Unsupported, 0, null, errorText);
            await RecordHistoryAsync(
                entry.Device,
                ConnectionEventType.UnsupportedMechanism,
                outcome.Result.ToString(),
                errorText,
                token).ConfigureAwait(false);
            return false; // Stop retrying unsupported mechanisms
        }

        if (outcome.Result is ConnectionAttemptResult.PermissionDenied or ConnectionAttemptResult.RadioUnavailable or ConnectionAttemptResult.Cancelled)
        {
            UpdateEntryState(entry, ReconnectTrackingState.Idle, attemptNumber - 1, null, errorText);
            await RecordHistoryAsync(
                entry.Device,
                ConnectionEventType.ConnectionAttempt,
                outcome.Result.ToString(),
                errorText,
                token).ConfigureAwait(false);
            return false; // Do not spin retries when radio is off or access denied
        }

        // Retryable failure (TimedOut, DeviceUnreachable, VerificationFailed, Failed)
        await RecordHistoryAsync(
            entry.Device,
            ConnectionEventType.ConnectionAttempt,
            outcome.Result.ToString(),
            errorText,
            token).ConfigureAwait(false);

        entry.LastError = errorText;

        if (isManual)
        {
            UpdateEntryState(entry, ReconnectTrackingState.Idle, 0, null, errorText);
            _notificationService.NotifyConnectionFailed(entry.Device, outcome.Message);
            return false;
        }

        return outcome.IsRetryable;
    }

    private bool CanAttemptAutoReconnect(DeviceWorkerEntry entry)
    {
        if (!_isRunning || !_isGloballyEnabled || !_isRadioOn || _isSystemSuspended)
        {
            return false;
        }

        var dev = entry.Device;
        return dev.IsPaired
            && dev.AutoReconnectEnabled
            && dev.IsAvailable
            && dev.ConnectionState != ConnectionState.Connected
            && !entry.SuppressedByManualDisconnect;
    }

    private void CancelAllWorkers(string reason)
    {
        lock (_queueLock)
        {
            _dispatchQueue.Clear();
            _queuedIds.Clear();
        }

        foreach (var entry in _entries.Values)
        {
            entry.CancelWorker();
        }

        _logger.LogDebug("Cancelled all active reconnect workers: {Reason}", reason);
    }

    private void UpdateEntryState(
        DeviceWorkerEntry entry,
        ReconnectTrackingState state,
        int attempt,
        DateTimeOffset? nextRetryAt,
        string? message)
    {
        entry.State = state;
        entry.NextRetryAt = nextRetryAt;
        if (state == ReconnectTrackingState.Connected)
        {
            entry.LastError = null;
        }
        else if (!string.IsNullOrWhiteSpace(message))
        {
            entry.LastError = message;
        }

        entry.Device.ReconnectState = state;
        entry.Device.CurrentRetryAttempt = attempt;
        entry.Device.MaxRetryAttempts = _retryPolicy.MaxRetryCount;
        entry.Device.NextRetryAt = nextRetryAt;
        entry.Device.LastError = entry.LastError;

        ReconnectionStatusChanged?.Invoke(
            this,
            new ReconnectionStatusEventArgs(
                entry.Device.DeviceId,
                entry.Device.EffectiveDisplayName,
                state,
                attempt,
                _retryPolicy.MaxRetryCount,
                nextRetryAt,
                message));
    }

    private async Task RecordHistoryAsync(
        BluetoothDeviceInfo device,
        ConnectionEventType eventType,
        string result,
        string? errorMessage,
        CancellationToken cancellationToken)
    {
        var record = new ConnectionHistoryEntry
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
            await _historyRepository.AddAsync(record, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to persist connection history event {EventType} for {DeviceId}.", eventType, device.DeviceId);
        }

        ActivityRecorded?.Invoke(this, record);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync().ConfigureAwait(false);

        foreach (var entry in _entries.Values)
        {
            entry.AttemptGate.Dispose();
        }
        _entries.Clear();
        _queueSignal.Dispose();
        _concurrencyGate.Dispose();
    }

    private sealed class DeviceWorkerEntry(BluetoothDeviceInfo device)
    {
        private readonly object _workerLock = new();
        private CancellationTokenSource? _workerCts;

        public BluetoothDeviceInfo Device { get; set; } = device;
        public SemaphoreSlim AttemptGate { get; } = new(1, 1);
        public ReconnectTrackingState State { get; set; } = ReconnectTrackingState.Idle;
        public int RetryCount { get; set; }
        public DateTimeOffset? NextRetryAt { get; set; }
        public string? LastError { get; set; }
        public bool SuppressedByManualDisconnect { get; set; }

        public bool IsWorkerActive
        {
            get
            {
                lock (_workerLock)
                {
                    return _workerCts is not null && !_workerCts.IsCancellationRequested;
                }
            }
        }

        public CancellationTokenSource? TryBeginWorker(CancellationToken parentToken)
        {
            lock (_workerLock)
            {
                if (_workerCts is not null)
                {
                    return null;
                }

                _workerCts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
                return _workerCts;
            }
        }

        public void CancelWorker()
        {
            CancellationTokenSource? toCancel;
            lock (_workerLock)
            {
                toCancel = _workerCts;
            }

            if (toCancel is not null)
            {
                try
                {
                    toCancel.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Already disposed
                }
            }
        }

        public void EndWorker(CancellationTokenSource finishedCts)
        {
            lock (_workerLock)
            {
                if (ReferenceEquals(_workerCts, finishedCts))
                {
                    _workerCts = null;
                }
            }

            finishedCts.Dispose();
        }
    }
}
