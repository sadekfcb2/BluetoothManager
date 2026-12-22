using System.Collections.Concurrent;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Events;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;

namespace BluetoothManager.Tests.Mocks;

public sealed class TestClock : IClock
{
    public DateTimeOffset UtcNow { get; set; } = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    public ConcurrentQueue<TimeSpan> RecordedDelays { get; } = new();
    public TimeSpan ActualDelayPerCall { get; set; } = TimeSpan.FromMilliseconds(5);

    public async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        RecordedDelays.Enqueue(delay);
        UtcNow = UtcNow.Add(delay);
        if (ActualDelayPerCall > TimeSpan.Zero)
        {
            await Task.Delay(ActualDelayPerCall, cancellationToken);
        }
        else
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }
}

public sealed class MockBluetoothDiscovery : IBluetoothDeviceDiscovery
{
    private readonly List<BluetoothDeviceInfo> _pairedDevices = [];
    public event EventHandler<DeviceDiscoveredEventArgs>? DeviceDiscovered;
    public event EventHandler<DeviceDiscoveredEventArgs>? DeviceUpdated;
    public event EventHandler<DeviceRemovedEventArgs>? DeviceRemoved;
    public event EventHandler<DeviceAvailabilityChangedEventArgs>? DeviceAvailabilityChanged;

    public bool IsWatching { get; private set; }
    public bool BleAssistEnabled { get; private set; }
    public HashSet<ulong> BleAssistTargets { get; private set; } = [];

    public void SeedPairedDevice(BluetoothDeviceInfo device)
    {
        var idx = _pairedDevices.FindIndex(d => d.DeviceId.Equals(device.DeviceId, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) _pairedDevices[idx] = device.Clone();
        else _pairedDevices.Add(device.Clone());
    }

    public void RemoveSeededDevice(string deviceId) =>
        _pairedDevices.RemoveAll(d => d.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase));

    public Task StartWatchingAsync(CancellationToken cancellationToken = default)
    {
        IsWatching = true;
        return Task.CompletedTask;
    }

    public Task StopWatchingAsync(CancellationToken cancellationToken = default)
    {
        IsWatching = false;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BluetoothDeviceInfo>> EnumeratePairedDevicesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<BluetoothDeviceInfo>>(_pairedDevices.Select(d => d.Clone()).ToList());

    public void SetBleAdvertisementAssistTargets(IReadOnlyCollection<ulong> bluetoothAddresses, bool enabled)
    {
        BleAssistEnabled = enabled;
        BleAssistTargets = bluetoothAddresses.ToHashSet();
    }

    public void EmitDiscovered(BluetoothDeviceInfo device)
    {
        SeedPairedDevice(device);
        DeviceDiscovered?.Invoke(this, new DeviceDiscoveredEventArgs(device.Clone(), isUpdate: false));
    }

    public void EmitUpdated(BluetoothDeviceInfo device)
    {
        SeedPairedDevice(device);
        DeviceUpdated?.Invoke(this, new DeviceDiscoveredEventArgs(device.Clone(), isUpdate: true));
    }

    public void EmitRemoved(string deviceId)
    {
        RemoveSeededDevice(deviceId);
        DeviceRemoved?.Invoke(this, new DeviceRemovedEventArgs(deviceId));
    }

    public void EmitAvailabilityChanged(string deviceId, bool isAvailable, short? rssi = null) =>
        DeviceAvailabilityChanged?.Invoke(this, new DeviceAvailabilityChangedEventArgs(deviceId, isAvailable, rssi));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class MockBluetoothConnectionManager : IBluetoothConnectionManager
{
    private readonly ConcurrentDictionary<string, Queue<ConnectionAttemptOutcome>> _scriptedOutcomes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConnectionState> _verifiedStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _activeConcurrencyByDevice = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentQueue<string> AttemptOrder { get; } = new();
    public ConcurrentDictionary<string, int> AttemptCounts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int MaxObservedPerDeviceConcurrency { get; private set; }
    public TimeSpan SimulatedConnectLatency { get; set; } = TimeSpan.FromMilliseconds(15);
    public Func<BluetoothDeviceInfo, CancellationToken, Task<ConnectionAttemptOutcome>>? CustomConnectHandler { get; set; }

    public void SetVerifiedState(string deviceId, ConnectionState state) => _verifiedStates[deviceId] = state;

    public void EnqueueOutcome(string deviceId, ConnectionAttemptOutcome outcome)
    {
        var q = _scriptedOutcomes.GetOrAdd(deviceId, _ => new Queue<ConnectionAttemptOutcome>());
        lock (q)
        {
            q.Enqueue(outcome);
        }
    }

    public (ConnectionSupportLevel SupportLevel, ConnectionMechanismType PreferredMechanism, string Details) EvaluateSupport(
        BluetoothDeviceInfo device)
    {
        if (device.HasAudioEndpoint)
            return (ConnectionSupportLevel.FullProgrammatic, ConnectionMechanismType.CoreAudioBtKsProperty, "Mock Core Audio");
        if (device.DeviceType == BluetoothProtocolType.LowEnergy)
            return (ConnectionSupportLevel.ConnectOnlyOrPartial, ConnectionMechanismType.WinRtBleGattSession, "Mock BLE GATT");
        if (device.Category == BluetoothDeviceCategory.Gamepad)
            return (ConnectionSupportLevel.OsManagedOrPeripheralInitiated, ConnectionMechanismType.Unsupported, "Mock Classic HID");
        return (ConnectionSupportLevel.ConnectOnlyOrPartial, ConnectionMechanismType.WinRtClassicRfcomm, "Mock Classic RFCOMM");
    }

    public async Task<ConnectionAttemptOutcome> ConnectAsync(
        BluetoothDeviceInfo device,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var currentConcurrent = _activeConcurrencyByDevice.AddOrUpdate(device.DeviceId, 1, (_, c) => c + 1);
        if (currentConcurrent > MaxObservedPerDeviceConcurrency)
        {
            MaxObservedPerDeviceConcurrency = currentConcurrent;
        }

        try
        {
            AttemptOrder.Enqueue(device.DeviceId);
            AttemptCounts.AddOrUpdate(device.DeviceId, 1, (_, c) => c + 1);

            if (SimulatedConnectLatency > TimeSpan.Zero)
            {
                await Task.Delay(SimulatedConnectLatency, cancellationToken);
            }

            if (CustomConnectHandler is not null)
            {
                var custom = await CustomConnectHandler(device, cancellationToken);
                if (custom.IsSuccess)
                {
                    _verifiedStates[device.DeviceId] = ConnectionState.Connected;
                }
                return custom;
            }

            if (_scriptedOutcomes.TryGetValue(device.DeviceId, out var q))
            {
                ConnectionAttemptOutcome? next = null;
                lock (q)
                {
                    if (q.Count > 0) next = q.Dequeue();
                }

                if (next is not null)
                {
                    if (next.IsSuccess)
                    {
                        _verifiedStates[device.DeviceId] = ConnectionState.Connected;
                    }
                    return next;
                }
            }

            _verifiedStates[device.DeviceId] = ConnectionState.Connected;
            return ConnectionAttemptOutcome.Connected(
                ConnectionMechanismType.CoreAudioBtKsProperty,
                "Mock verified connected.",
                SimulatedConnectLatency);
        }
        finally
        {
            _activeConcurrencyByDevice.AddOrUpdate(device.DeviceId, 0, (_, c) => Math.Max(0, c - 1));
        }
    }

    public Task<ConnectionAttemptOutcome> DisconnectAsync(
        BluetoothDeviceInfo device,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        _verifiedStates[device.DeviceId] = ConnectionState.Disconnected;
        return Task.FromResult(ConnectionAttemptOutcome.Disconnected(
            ConnectionMechanismType.CoreAudioBtKsProperty,
            "Mock verified disconnected.",
            TimeSpan.Zero));
    }

    public Task<ConnectionState> VerifyConnectionStateAsync(
        BluetoothDeviceInfo device,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_verifiedStates.TryGetValue(device.DeviceId, out var s)
            ? s
            : device.ConnectionState);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class MockBluetoothRadioController : IBluetoothRadioController
{
    public event EventHandler<RadioStateChangedEventArgs>? RadioStateChanged;

    public RadioStatusInfo Status { get; set; } = new()
    {
        State = BluetoothRadioState.On,
        AdapterName = "Mock Intel Bluetooth",
        IsAdapterAvailable = true,
        IsClassicSupported = true,
        IsLowEnergySupported = true,
        CanToggleState = true,
        StatusMessage = "Bluetooth radio is turned on."
    };

    public bool DenyTogglePermission { get; set; }

    public Task<RadioStatusInfo> InitializeAsync(CancellationToken cancellationToken = default) => Task.FromResult(Status);
    public Task<RadioStatusInfo> GetStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(Status);

    public Task<(bool Success, RadioStatusInfo Status, string Message)> SetRadioEnabledAsync(
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        if (!Status.IsAdapterAvailable)
            return Task.FromResult((false, Status, "No adapter available."));

        if (DenyTogglePermission)
            return Task.FromResult((false, Status with { CanToggleState = false }, "Permission denied by Windows."));

        var prev = Status;
        Status = Status with { State = enabled ? BluetoothRadioState.On : BluetoothRadioState.Off };
        RadioStateChanged?.Invoke(this, new RadioStateChangedEventArgs(prev, Status));
        return Task.FromResult((true, Status, enabled ? "Bluetooth radio enabled." : "Bluetooth radio disabled."));
    }

    public void SimulateExternalChange(BluetoothRadioState newState, bool adapterAvailable = true)
    {
        var prev = Status;
        Status = Status with { State = newState, IsAdapterAvailable = adapterAvailable };
        RadioStateChanged?.Invoke(this, new RadioStateChangedEventArgs(prev, Status));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class MockAudioEndpointService : IAudioEndpointService
{
    public event EventHandler<AudioEndpointStateChangedEventArgs>? EndpointStateChanged;
    public List<AudioEndpointInfo> Endpoints { get; } = [];

    public void StartMonitoring() { }
    public void StopMonitoring() { }
    public IReadOnlyList<AudioEndpointInfo> GetBluetoothAudioEndpoints() => Endpoints.ToList();
    public IReadOnlyList<AudioEndpointInfo> FindEndpointsForDevice(BluetoothDeviceInfo device) =>
        Endpoints.Where(e => device.ContainerId.HasValue && e.ContainerId == device.ContainerId).ToList();
    public bool HasActiveAudioEndpoint(BluetoothDeviceInfo device) => FindEndpointsForDevice(device).Any(e => e.IsActive);

    public (bool CommandAccepted, int EndpointsSignaled, string DiagnosticMessage) TrySendReconnectCommand(BluetoothDeviceInfo device) =>
        (true, 1, "Mock accepted");

    public (bool CommandAccepted, int EndpointsSignaled, string DiagnosticMessage) TrySendDisconnectCommand(BluetoothDeviceInfo device) =>
        (true, 1, "Mock accepted");

    public void EmitEndpointChanged(AudioEndpointInfo info) =>
        EndpointStateChanged?.Invoke(this, new AudioEndpointStateChangedEventArgs(info));

    public void Dispose() { }
}

public sealed class MockSystemPowerMonitor : ISystemPowerMonitor
{
    public event EventHandler<SystemPowerEventArgs>? PowerModeChanged;
    public void Start() { }
    public void Stop() { }
    public void Emit(SystemPowerMode mode) => PowerModeChanged?.Invoke(this, new SystemPowerEventArgs(mode));
    public void Dispose() { }
}

public sealed class InMemoryDeviceRepository : IDeviceRepository
{
    public ConcurrentDictionary<string, BluetoothDeviceInfo> Store { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<IReadOnlyList<BluetoothDeviceInfo>> GetAllAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<BluetoothDeviceInfo>>(Store.Values.Select(d => d.Clone()).ToList());

    public Task<BluetoothDeviceInfo?> GetByIdAsync(string deviceId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Store.TryGetValue(deviceId, out var d) ? d.Clone() : null);

    public Task UpsertAsync(BluetoothDeviceInfo device, CancellationToken cancellationToken = default)
    {
        Store[device.DeviceId] = device.Clone();
        return Task.CompletedTask;
    }

    public Task UpdatePreferencesAsync(string deviceId, bool autoReconnectEnabled, int priority, string? localDisplayName, bool? autoRePairOnDisconnect = null, CancellationToken cancellationToken = default)
    {
        if (Store.TryGetValue(deviceId, out var d))
        {
            d.AutoReconnectEnabled = autoReconnectEnabled;
            d.Priority = priority;
            d.LocalDisplayName = localDisplayName;
            if (autoRePairOnDisconnect.HasValue)
            {
                d.AutoRePairOnDisconnect = autoRePairOnDisconnect.Value;
            }
        }
        return Task.CompletedTask;
    }

    public Task UpdateLastSeenAsync(string deviceId, DateTimeOffset lastSeen, CancellationToken cancellationToken = default)
    {
        if (Store.TryGetValue(deviceId, out var d)) d.LastSeen = lastSeen;
        return Task.CompletedTask;
    }

    public Task UpdateLastConnectedAsync(string deviceId, DateTimeOffset lastConnected, CancellationToken cancellationToken = default)
    {
        if (Store.TryGetValue(deviceId, out var d)) d.LastConnected = lastConnected;
        return Task.CompletedTask;
    }

    public Task DeleteLocalProfileAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        Store.TryRemove(deviceId, out _);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryHistoryRepository : IConnectionHistoryRepository
{
    private long _nextId;
    public ConcurrentQueue<ConnectionHistoryEntry> Entries { get; } = new();

    public Task AddAsync(ConnectionHistoryEntry entry, CancellationToken cancellationToken = default)
    {
        entry.Id = Interlocked.Increment(ref _nextId);
        Entries.Enqueue(entry);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ConnectionHistoryEntry>> GetRecentAsync(int limit = 200, string? deviceId = null, CancellationToken cancellationToken = default)
    {
        IEnumerable<ConnectionHistoryEntry> q = Entries.Reverse();
        if (!string.IsNullOrWhiteSpace(deviceId))
            q = q.Where(e => e.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult<IReadOnlyList<ConnectionHistoryEntry>>(q.Take(limit).ToList());
    }

    public Task<int> GetFailureCountAsync(string deviceId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Entries.Count(e =>
            e.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase) &&
            e.Result is "TimedOut" or "Failed" or "DeviceUnreachable"));

    public Task ClearAllAsync(CancellationToken cancellationToken = default)
    {
        while (Entries.TryDequeue(out _)) { }
        return Task.CompletedTask;
    }
}

public sealed class InMemoryAppSettingsService : IAppSettingsService
{
    public event EventHandler<AppSettings>? SettingsChanged;
    public AppSettings Current { get; private set; } = new();
    public string SettingsFilePath => "memory://appsettings.json";

    public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current.Clone());

    public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        Current = settings.Clone();
        SettingsChanged?.Invoke(this, Current.Clone());
        return Task.CompletedTask;
    }
}

public sealed class RecordingNotificationPresenter : INotificationPresenter
{
    public ConcurrentQueue<(string Title, string Message, bool IsError)> Notifications { get; } = new();

    public void ShowNotification(string title, string message, bool isError = false) =>
        Notifications.Enqueue((title, message, isError));
}

public sealed class StubBluetoothPairingService : IBluetoothPairingService
{
    public event EventHandler<DiscoveredNearbyDevice>? NearbyDeviceDiscovered;
    public event EventHandler<DiscoveredNearbyDevice>? NearbyDeviceUpdated;
    public event EventHandler<string>? NearbyDeviceRemoved;
    public event EventHandler<bool>? ScanningStateChanged;

    public bool IsScanning { get; private set; }
    public bool FailUnpair { get; set; }
    public int FailFirstNUnpairs { get; set; }
    public int UnpairAttemptCount { get; private set; }
    public List<string> UnpairedDeviceIds { get; } = [];
    public List<string> PairedDeviceIds { get; } = [];

    public void EmitNearbyDiscovered(DiscoveredNearbyDevice device) => NearbyDeviceDiscovered?.Invoke(this, device);
    public void EmitNearbyUpdated(DiscoveredNearbyDevice device) => NearbyDeviceUpdated?.Invoke(this, device);
    public void EmitNearbyRemoved(string deviceId) => NearbyDeviceRemoved?.Invoke(this, deviceId);

    public Task StartNearbyScanAsync(CancellationToken cancellationToken = default)
    {
        IsScanning = true;
        ScanningStateChanged?.Invoke(this, true);
        return Task.CompletedTask;
    }

    public Task StopNearbyScanAsync(CancellationToken cancellationToken = default)
    {
        IsScanning = false;
        ScanningStateChanged?.Invoke(this, false);
        return Task.CompletedTask;
    }

    public Task<PairingOutcome> PairDeviceAsync(
        string deviceId,
        Func<PairingPromptRequest, Task<PairingPromptResponse>> promptCallback,
        PairingOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        IsScanning = false;
        ScanningStateChanged?.Invoke(this, false);
        PairedDeviceIds.Add(deviceId);
        return Task.FromResult(new PairingOutcome
        {
            DeviceId = deviceId,
            Status = PairingResultStatus.Paired,
            Message = "Mock paired."
        });
    }

    public Task<UnpairOutcome> UnpairDeviceAsync(
        string deviceId,
        ulong rawBluetoothAddress = 0,
        CancellationToken cancellationToken = default)
    {
        UnpairAttemptCount++;
        if (FailUnpair || UnpairAttemptCount <= FailFirstNUnpairs)
        {
            return Task.FromResult(new UnpairOutcome
            {
                DeviceId = deviceId,
                IsSuccess = false,
                WindowsUnpaired = false,
                Message = "Windows denied permission to unpair."
            });
        }

        UnpairedDeviceIds.Add(deviceId);
        return Task.FromResult(new UnpairOutcome
        {
            DeviceId = deviceId,
            IsSuccess = true,
            WindowsUnpaired = true,
            Message = "Mock unpaired from Windows."
        });
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class MockBluetoothBatteryService : IBluetoothBatteryService
{
    public ConcurrentDictionary<string, BatteryReading> ScriptedReadings { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int PollCount { get; private set; }

    public Task<IReadOnlyDictionary<string, BatteryReading>> ReadBatteryLevelsAsync(
        IReadOnlyList<BluetoothDeviceInfo> connectedDevices,
        CancellationToken cancellationToken = default)
    {
        PollCount++;
        var result = new Dictionary<string, BatteryReading>(StringComparer.OrdinalIgnoreCase);
        foreach (var dev in connectedDevices)
        {
            if (ScriptedReadings.TryGetValue(dev.DeviceId, out var reading))
            {
                result[dev.DeviceId] = reading;
            }
        }
        return Task.FromResult<IReadOnlyDictionary<string, BatteryReading>>(result);
    }
}
