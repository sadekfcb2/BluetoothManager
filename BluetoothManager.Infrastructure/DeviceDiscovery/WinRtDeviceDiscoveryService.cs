using System.Collections.Concurrent;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Events;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using BluetoothManager.Infrastructure.Bluetooth;
using Microsoft.Extensions.Logging;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Enumeration;
using Windows.Media.Audio;

namespace BluetoothManager.Infrastructure.DeviceDiscovery;

/// <summary>
/// Real-time Bluetooth Classic and BLE device discovery backed by Windows.Devices.Enumeration.DeviceWatcher
/// and on-demand passive BluetoothLEAdvertisementWatcher for battery-conscious BLE presence detection.
/// Never initiates pairing automatically.
/// </summary>
public sealed class WinRtDeviceDiscoveryService(
    IAudioEndpointService audioEndpointService,
    IClock clock,
    ILogger<WinRtDeviceDiscoveryService> logger)
    : IBluetoothDeviceDiscovery
{
    private static readonly string[] ClassicRequestedProperties =
    [
        "System.Devices.Aep.DeviceAddress",
        "System.Devices.Aep.IsConnected",
        "System.Devices.Aep.IsPresent",
        "System.Devices.Aep.IsPaired",
        "System.Devices.Aep.Category",
        "System.Devices.ContainerId",
        "System.Devices.Aep.SignalStrength"
    ];

    private static readonly string[] BleRequestedProperties =
    [
        "System.Devices.Aep.DeviceAddress",
        "System.Devices.Aep.IsConnected",
        "System.Devices.Aep.IsPresent",
        "System.Devices.Aep.IsPaired",
        "System.Devices.Aep.Category",
        "System.Devices.ContainerId",
        "System.Devices.Aep.SignalStrength",
        "System.Devices.Aep.Bluetooth.Le.IsConnectable"
    ];

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly ConcurrentDictionary<string, DeviceSnapshotRecord> _knownDevices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<ulong, string> _bleAddressToDeviceId = new();
    private readonly ConcurrentDictionary<ulong, DateTimeOffset> _lastAdvSignalByAddress = new();
    private readonly object _advLock = new();

    private HashSet<ulong> _advTargets = [];
    private bool _advAssistEnabled;
    private DeviceWatcher? _classicWatcher;
    private DeviceWatcher? _bleWatcher;
    private DeviceWatcher? _audioPlaybackWatcher;
    private BluetoothLEAdvertisementWatcher? _bleAdvWatcher;
    private readonly ConcurrentDictionary<Guid, string> _audioPlaybackSinkByContainer = new();
    private readonly ConcurrentDictionary<string, byte> _audioPlaybackSinkIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public event EventHandler<DeviceDiscoveredEventArgs>? DeviceDiscovered;
    public event EventHandler<DeviceDiscoveredEventArgs>? DeviceUpdated;
    public event EventHandler<DeviceRemovedEventArgs>? DeviceRemoved;
    public event EventHandler<DeviceAvailabilityChangedEventArgs>? DeviceAvailabilityChanged;

    public bool IsWatching { get; private set; }

    public async Task StartWatchingAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || IsWatching)
            {
                return;
            }

            StartAudioPlaybackSinkWatcher();

            var classicSelector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            _classicWatcher = DeviceInformation.CreateWatcher(
                classicSelector,
                ClassicRequestedProperties,
                DeviceInformationKind.AssociationEndpoint);
            _classicWatcher.Added += OnClassicDeviceAdded;
            _classicWatcher.Updated += OnClassicDeviceUpdated;
            _classicWatcher.Removed += OnDeviceRemovedFromWatcher;
            _classicWatcher.Stopped += OnWatcherStopped;

            var bleSelector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
            _bleWatcher = DeviceInformation.CreateWatcher(
                bleSelector,
                BleRequestedProperties,
                DeviceInformationKind.AssociationEndpoint);
            _bleWatcher.Added += OnBleDeviceAdded;
            _bleWatcher.Updated += OnBleDeviceUpdated;
            _bleWatcher.Removed += OnDeviceRemovedFromWatcher;
            _bleWatcher.Stopped += OnWatcherStopped;

            _classicWatcher.Start();
            _bleWatcher.Start();
            IsWatching = true;
            logger.LogInformation("Started real-time Bluetooth Classic and BLE paired DeviceWatchers.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to start Bluetooth DeviceWatchers.");
            throw;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopWatchingAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            StopWatcher(ref _classicWatcher, OnClassicDeviceAdded, OnClassicDeviceUpdated, OnDeviceRemovedFromWatcher, OnWatcherStopped);
            StopWatcher(ref _bleWatcher, OnBleDeviceAdded, OnBleDeviceUpdated, OnDeviceRemovedFromWatcher, OnWatcherStopped);

            if (_audioPlaybackWatcher is not null)
            {
                _audioPlaybackWatcher.Added -= OnAudioPlaybackSinkAdded;
                _audioPlaybackWatcher.Removed -= OnAudioPlaybackSinkRemoved;
                if (_audioPlaybackWatcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                {
                    _audioPlaybackWatcher.Stop();
                }
                _audioPlaybackWatcher = null;
            }

            StopBleAdvertisementWatcher();
            IsWatching = false;
            logger.LogInformation("Stopped Bluetooth DeviceWatchers.");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task<IReadOnlyList<BluetoothDeviceInfo>> EnumeratePairedDevicesAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<BluetoothDeviceInfo>();
        var audioEndpoints = audioEndpointService.GetBluetoothAudioEndpoints();

        try
        {
            var classicTask = DeviceInformation.FindAllAsync(
                BluetoothDevice.GetDeviceSelectorFromPairingState(true),
                ClassicRequestedProperties,
                DeviceInformationKind.AssociationEndpoint).AsTask(cancellationToken);

            var bleTask = DeviceInformation.FindAllAsync(
                BluetoothLEDevice.GetDeviceSelectorFromPairingState(true),
                BleRequestedProperties,
                DeviceInformationKind.AssociationEndpoint).AsTask(cancellationToken);

            var classicDevices = await classicTask.ConfigureAwait(false);
            var bleDevices = await bleTask.ConfigureAwait(false);

            var activeAdapterMac = await GetActiveAdapterMacNormalizedAsync(cancellationToken).ConfigureAwait(false);

            foreach (var info in classicDevices)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!BelongsToActiveAdapter(info.Id, activeAdapterMac))
                {
                    continue;
                }

                var model = await BuildDeviceModelAsync(info, BluetoothProtocolType.Classic, audioEndpoints, cancellationToken)
                    .ConfigureAwait(false);
                if (model is null)
                {
                    continue;
                }

                TrackSnapshot(info, model);
                results.Add(model);
            }

            foreach (var info in bleDevices)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!BelongsToActiveAdapter(info.Id, activeAdapterMac))
                {
                    continue;
                }

                var model = await BuildDeviceModelAsync(info, BluetoothProtocolType.LowEnergy, audioEndpoints, cancellationToken)
                    .ConfigureAwait(false);
                if (model is null)
                {
                    continue;
                }

                TrackSnapshot(info, model);
                results.Add(model);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error enumerating paired Bluetooth devices.");
        }

        return results;
    }

    public void SetBleAdvertisementAssistTargets(IReadOnlyCollection<ulong> bluetoothAddresses, bool enabled)
    {
        lock (_advLock)
        {
            if (_disposed)
            {
                return;
            }

            _advTargets = bluetoothAddresses.Where(a => a != 0).ToHashSet();
            _advAssistEnabled = enabled;

            if (_advAssistEnabled && _advTargets.Count > 0)
            {
                StartBleAdvertisementWatcherLocked();
            }
            else
            {
                StopBleAdvertisementWatcherLocked();
            }
        }
    }

    private void StartAudioPlaybackSinkWatcher()
    {
        try
        {
            var selector = AudioPlaybackConnection.GetDeviceSelector();
            _audioPlaybackWatcher = DeviceInformation.CreateWatcher(
                selector,
                ["System.Devices.ContainerId"],
                DeviceInformationKind.DeviceInterface);
            _audioPlaybackWatcher.Added += OnAudioPlaybackSinkAdded;
            _audioPlaybackWatcher.Removed += OnAudioPlaybackSinkRemoved;
            _audioPlaybackWatcher.Start();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "AudioPlaybackConnection watcher unavailable on this Windows build.");
        }
    }

    private void OnAudioPlaybackSinkAdded(DeviceWatcher sender, DeviceInformation args)
    {
        _audioPlaybackSinkIds[args.Id] = 1;
        if (TryGetGuidProperty(args.Properties, "System.Devices.ContainerId", out var containerId))
        {
            _audioPlaybackSinkByContainer[containerId] = args.Id;
        }
    }

    private void OnAudioPlaybackSinkRemoved(DeviceWatcher sender, DeviceInformationUpdate args)
    {
        _audioPlaybackSinkIds.TryRemove(args.Id, out _);
        foreach (var pair in _audioPlaybackSinkByContainer)
        {
            if (string.Equals(pair.Value, args.Id, StringComparison.OrdinalIgnoreCase))
            {
                _audioPlaybackSinkByContainer.TryRemove(pair.Key, out _);
            }
        }
    }

    private void OnClassicDeviceAdded(DeviceWatcher sender, DeviceInformation args)
    {
        _ = HandleDeviceAddedAsync(args, BluetoothProtocolType.Classic);
    }

    private void OnBleDeviceAdded(DeviceWatcher sender, DeviceInformation args)
    {
        _ = HandleDeviceAddedAsync(args, BluetoothProtocolType.LowEnergy);
    }

    private void OnClassicDeviceUpdated(DeviceWatcher sender, DeviceInformationUpdate args)
    {
        _ = HandleDeviceUpdatedAsync(args, BluetoothProtocolType.Classic);
    }

    private void OnBleDeviceUpdated(DeviceWatcher sender, DeviceInformationUpdate args)
    {
        _ = HandleDeviceUpdatedAsync(args, BluetoothProtocolType.LowEnergy);
    }

    private void OnDeviceRemovedFromWatcher(DeviceWatcher sender, DeviceInformationUpdate args)
    {
        if (_disposed) return;

        if (_knownDevices.TryRemove(args.Id, out var removed))
        {
            if (removed.Model.RawBluetoothAddress != 0)
            {
                _bleAddressToDeviceId.TryRemove(removed.Model.RawBluetoothAddress, out _);
            }
        }

        logger.LogInformation("Paired Bluetooth device removed from Windows enumeration: {DeviceId}", args.Id);
        DeviceRemoved?.Invoke(this, new DeviceRemovedEventArgs(args.Id));
    }

    private void OnWatcherStopped(DeviceWatcher sender, object args)
    {
        logger.LogDebug("DeviceWatcher stopped (Status={Status}).", sender.Status);
    }

    private async Task HandleDeviceAddedAsync(DeviceInformation info, BluetoothProtocolType protocol)
    {
        if (_disposed) return;
        try
        {
            var activeAdapterMac = await GetActiveAdapterMacNormalizedAsync(CancellationToken.None).ConfigureAwait(false);
            if (!BelongsToActiveAdapter(info.Id, activeAdapterMac))
            {
                return;
            }

            var endpoints = audioEndpointService.GetBluetoothAudioEndpoints();
            var model = await BuildDeviceModelAsync(info, protocol, endpoints, CancellationToken.None).ConfigureAwait(false);
            if (model is null)
            {
                return;
            }

            TrackSnapshot(info, model);
            DeviceDiscovered?.Invoke(this, new DeviceDiscoveredEventArgs(model, isUpdate: false));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error processing discovered Bluetooth device {Id}.", info.Id);
        }
    }

    private async Task HandleDeviceUpdatedAsync(DeviceInformationUpdate update, BluetoothProtocolType protocol)
    {
        if (_disposed) return;
        try
        {
            var activeAdapterMac = await GetActiveAdapterMacNormalizedAsync(CancellationToken.None).ConfigureAwait(false);
            if (!BelongsToActiveAdapter(update.Id, activeAdapterMac))
            {
                return;
            }

            if (!_knownDevices.TryGetValue(update.Id, out var record))
            {
                var fetched = await DeviceInformation.CreateFromIdAsync(
                    update.Id,
                    protocol == BluetoothProtocolType.LowEnergy ? BleRequestedProperties : ClassicRequestedProperties,
                    DeviceInformationKind.AssociationEndpoint).AsTask().ConfigureAwait(false);

                await HandleDeviceAddedAsync(fetched, protocol).ConfigureAwait(false);
                return;
            }

            var wasAvailable = record.Model.IsAvailable;
            record.DeviceInformation.Update(update);

            var endpoints = audioEndpointService.GetBluetoothAudioEndpoints();
            var updatedModel = await BuildDeviceModelAsync(
                record.DeviceInformation,
                protocol,
                endpoints,
                CancellationToken.None).ConfigureAwait(false);

            if (updatedModel is null)
            {
                return;
            }

            record.Model = updatedModel;
            DeviceUpdated?.Invoke(this, new DeviceDiscoveredEventArgs(updatedModel, isUpdate: true));

            if (wasAvailable != updatedModel.IsAvailable)
            {
                DeviceAvailabilityChanged?.Invoke(
                    this,
                    new DeviceAvailabilityChangedEventArgs(updatedModel.DeviceId, updatedModel.IsAvailable, updatedModel.SignalStrengthDbm));
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Error updating Bluetooth device {Id}.", update.Id);
        }
    }

    private async Task<BluetoothDeviceInfo?> BuildDeviceModelAsync(
        DeviceInformation info,
        BluetoothProtocolType protocol,
        IReadOnlyList<AudioEndpointInfo> audioEndpoints,
        CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var rawAepConnected = TryGetBoolProperty(info.Properties, "System.Devices.Aep.IsConnected", out var conn) && conn;
        var isPresent = TryGetBoolProperty(info.Properties, "System.Devices.Aep.IsPresent", out var pres) && pres;
        var isConnectable = !TryGetBoolProperty(info.Properties, "System.Devices.Aep.Bluetooth.Le.IsConnectable", out var connectable) || connectable;
        var isPaired = info.Pairing?.IsPaired ?? (TryGetBoolProperty(info.Properties, "System.Devices.Aep.IsPaired", out var paired) && paired);

        // Windows can retain stale Aep.IsConnected=True on offline/historical adapters while Aep.IsPresent=False.
        // Start conservative and require either verified WinRT ConnectionStatus or live presence.
        var isConnected = rawAepConnected && isPresent;
        bool winRtHandleValid = false;

        TryGetGuidProperty(info.Properties, "System.Devices.ContainerId", out var containerId);
        var addressStr = TryGetStringProperty(info.Properties, "System.Devices.Aep.DeviceAddress");
        var rawAddress = BluetoothDeviceClassifier.ParseBluetoothAddress(addressStr);
        var aepCategory = TryGetCategoryString(info.Properties);
        short? rssi = TryGetSignalStrength(info.Properties);

        BluetoothDeviceCategory category = BluetoothDeviceCategory.Unknown;
        string name = info.Name;

        // Inspect live WinRT metadata (ClassOfDevice or Appearance + authoritative ConnectionStatus)
        if (protocol == BluetoothProtocolType.Classic)
        {
            try
            {
                using var btDevice = await BluetoothDevice.FromIdAsync(info.Id).AsTask(cancellationToken).ConfigureAwait(false);
                if (btDevice is not null)
                {
                    winRtHandleValid = true;
                    if (!string.IsNullOrWhiteSpace(btDevice.Name))
                    {
                        name = btDevice.Name;
                    }

                    if (btDevice.BluetoothAddress != 0)
                    {
                        rawAddress = btDevice.BluetoothAddress;
                        addressStr = BluetoothDeviceClassifier.FormatBluetoothAddress(rawAddress);
                    }

                    // Authoritative connection status from live Bluetooth stack
                    isConnected = btDevice.ConnectionStatus == BluetoothConnectionStatus.Connected;
                    if (isConnected)
                    {
                        isPresent = true;
                    }

                    var hasAudio = HasMatchingAudioEndpoint(audioEndpoints, containerId, addressStr);
                    category = BluetoothDeviceClassifier.ClassifyClassic(btDevice.ClassOfDevice, hasAudio, aepCategory, name);
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "BluetoothDevice.FromIdAsync unavailable for {Id} (adapter likely offline/historical).", info.Id);
                isConnected = false;
            }
        }
        else if (protocol == BluetoothProtocolType.LowEnergy)
        {
            try
            {
                using var leDevice = await BluetoothLEDevice.FromIdAsync(info.Id).AsTask(cancellationToken).ConfigureAwait(false);
                if (leDevice is not null)
                {
                    winRtHandleValid = true;
                    if (!string.IsNullOrWhiteSpace(leDevice.Name))
                    {
                        name = leDevice.Name;
                    }

                    if (leDevice.BluetoothAddress != 0)
                    {
                        rawAddress = leDevice.BluetoothAddress;
                        addressStr = BluetoothDeviceClassifier.FormatBluetoothAddress(rawAddress);
                    }

                    isConnected = leDevice.ConnectionStatus == BluetoothConnectionStatus.Connected;
                    if (isConnected)
                    {
                        isPresent = true;
                    }

                    var hasAudio = HasMatchingAudioEndpoint(audioEndpoints, containerId, addressStr);
                    category = BluetoothDeviceClassifier.ClassifyLowEnergy(leDevice.Appearance, hasAudio, aepCategory, name);
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "BluetoothLEDevice.FromIdAsync unavailable for {Id} (adapter likely offline/historical).", info.Id);
                isConnected = false;
            }
        }

        var hasAudioEndpoint = HasMatchingAudioEndpoint(audioEndpoints, containerId, addressStr);
        var hasActiveAudio = HasActiveMatchingAudioEndpoint(audioEndpoints, containerId, addressStr);
        if (hasActiveAudio)
        {
            isConnected = true;
            isPresent = true;
        }

        if (category == BluetoothDeviceCategory.Unknown)
        {
            category = protocol == BluetoothProtocolType.LowEnergy
                ? BluetoothDeviceClassifier.ClassifyLowEnergy(null, hasAudioEndpoint, aepCategory, name)
                : BluetoothDeviceClassifier.ClassifyClassic(null, hasAudioEndpoint, aepCategory, name);
        }

        var hasAudioPlaybackSink = containerId != Guid.Empty && _audioPlaybackSinkByContainer.ContainsKey(containerId);

        // For paired Classic audio devices, Windows often reports Aep.IsPresent=false while unplugged/standby
        // even though KSPROPERTY_ONESHOT_RECONNECT can still page them; mark available if present, connected, or audio-endpoint-backed.
        var effectiveAvailable = isConnected || isPresent || (winRtHandleValid && hasAudioEndpoint && isPaired);

        return new BluetoothDeviceInfo
        {
            DeviceId = info.Id,
            DeviceName = string.IsNullOrWhiteSpace(name) ? (addressStr ?? "Unknown Bluetooth Device") : name,
            DeviceType = protocol,
            Category = category,
            BluetoothAddress = rawAddress != 0 ? BluetoothDeviceClassifier.FormatBluetoothAddress(rawAddress) : addressStr,
            RawBluetoothAddress = rawAddress,
            ContainerId = containerId != Guid.Empty ? containerId : null,
            IsPaired = isPaired,
            IsAvailable = effectiveAvailable,
            IsConnectable = isConnectable,
            ConnectionState = isConnected ? ConnectionState.Connected : ConnectionState.Disconnected,
            HasAudioEndpoint = hasAudioEndpoint,
            HasAudioPlaybackSink = hasAudioPlaybackSink,
            SignalStrengthDbm = rssi,
            FirstSeen = now,
            LastSeen = now,
            LastConnected = isConnected ? now : null
        };
    }

    private static async Task<string?> GetActiveAdapterMacNormalizedAsync(CancellationToken cancellationToken)
    {
        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(cancellationToken).ConfigureAwait(false);
            if (adapter is not null && adapter.BluetoothAddress != 0)
            {
                return BluetoothDeviceClassifier.FormatBluetoothAddress(adapter.BluetoothAddress);
            }
        }
        catch
        {
            // No active Bluetooth adapter right now
        }

        return null;
    }

    /// <summary>
    /// When a local Bluetooth adapter is active, filters out stale Windows AEP entries
    /// bound to previously plugged-in historical adapters (different local adapter MAC in DeviceId).
    /// </summary>
    private static bool BelongsToActiveAdapter(string deviceId, string? activeAdapterMac)
    {
        if (string.IsNullOrWhiteSpace(activeAdapterMac))
        {
            return true;
        }

        var localMac = TryExtractLocalAdapterMacFromDeviceId(deviceId);
        if (string.IsNullOrWhiteSpace(localMac))
        {
            return true;
        }

        return localMac.Equals(activeAdapterMac, StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryExtractLocalAdapterMacFromDeviceId(string deviceId)
    {
        // Standard Windows AEP ID formats:
        //   Bluetooth#Bluetooth71:22:10:59:70:11-4c:47:6b:fe:94:7c
        //   BluetoothLE#BluetoothLE71:22:10:59:70:11-4c:47:6b:fe:94:7c
        var dashIdx = deviceId.IndexOf('-');
        if (dashIdx < 17)
        {
            return null;
        }

        var candidate = deviceId.Substring(dashIdx - 17, 17);
        return BluetoothDeviceClassifier.ParseBluetoothAddress(candidate) != 0 ? candidate : null;
    }

    private void TrackSnapshot(DeviceInformation info, BluetoothDeviceInfo model)
    {
        _knownDevices[model.DeviceId] = new DeviceSnapshotRecord(info, model);
        if (model.DeviceType == BluetoothProtocolType.LowEnergy && model.RawBluetoothAddress != 0)
        {
            _bleAddressToDeviceId[model.RawBluetoothAddress] = model.DeviceId;
        }
    }

    private void StartBleAdvertisementWatcherLocked()
    {
        if (_bleAdvWatcher is not null)
        {
            if (_bleAdvWatcher.Status is BluetoothLEAdvertisementWatcherStatus.Created or BluetoothLEAdvertisementWatcherStatus.Stopped)
            {
                try
                {
                    _bleAdvWatcher.Start();
                    logger.LogDebug("Started passive BLE advertisement watcher for {Count} paired target(s).", _advTargets.Count);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Unable to start passive BLE advertisement watcher.");
                }
            }
            return;
        }

        try
        {
            _bleAdvWatcher = new BluetoothLEAdvertisementWatcher
            {
                // Passive scanning minimizes radio power consumption
                ScanningMode = BluetoothLEScanningMode.Passive
            };
            _bleAdvWatcher.Received += OnBleAdvertisementReceived;
            _bleAdvWatcher.Stopped += OnBleAdvertisementWatcherStopped;
            _bleAdvWatcher.Start();
            logger.LogDebug("Created and started passive BLE advertisement watcher for {Count} paired target(s).", _advTargets.Count);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "BLE advertisement watcher could not be started (adapter may be off or BLE unsupported).");
            _bleAdvWatcher = null;
        }
    }

    private void StopBleAdvertisementWatcher()
    {
        lock (_advLock)
        {
            StopBleAdvertisementWatcherLocked();
        }
    }

    private void StopBleAdvertisementWatcherLocked()
    {
        if (_bleAdvWatcher is null)
        {
            return;
        }

        try
        {
            if (_bleAdvWatcher.Status == BluetoothLEAdvertisementWatcherStatus.Started)
            {
                _bleAdvWatcher.Stop();
                logger.LogDebug("Stopped passive BLE advertisement watcher (idle/battery save).");
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Error stopping BLE advertisement watcher.");
        }
    }

    private void OnBleAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        if (_disposed) return;

        bool isTarget;
        lock (_advLock)
        {
            isTarget = _advAssistEnabled && _advTargets.Contains(args.BluetoothAddress);
        }

        if (!isTarget)
        {
            return;
        }

        // Throttle duplicate advertisement bursts to at most once every 5 seconds per device
        var now = clock.UtcNow;
        if (_lastAdvSignalByAddress.TryGetValue(args.BluetoothAddress, out var last)
            && (now - last) < TimeSpan.FromSeconds(5))
        {
            return;
        }
        _lastAdvSignalByAddress[args.BluetoothAddress] = now;

        if (_bleAddressToDeviceId.TryGetValue(args.BluetoothAddress, out var deviceId))
        {
            logger.LogDebug(
                "Passive BLE advertisement detected for paired device {DeviceId} (RSSI={Rssi} dBm).",
                deviceId,
                args.RawSignalStrengthInDBm);

            DeviceAvailabilityChanged?.Invoke(
                this,
                new DeviceAvailabilityChangedEventArgs(deviceId, isAvailable: true, args.RawSignalStrengthInDBm));
        }
    }

    private void OnBleAdvertisementWatcherStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
    {
        if (args.Error != BluetoothError.Success)
        {
            logger.LogDebug("BLE advertisement watcher stopped with BluetoothError={Error}.", args.Error);
        }
    }

    private static bool HasMatchingAudioEndpoint(
        IReadOnlyList<AudioEndpointInfo> endpoints,
        Guid containerId,
        string? address)
    {
        if (containerId != Guid.Empty && endpoints.Any(e => e.ContainerId == containerId))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(address))
        {
            var compact = address.Replace(":", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
            if (compact.Length == 12 &&
                endpoints.Any(e => !string.IsNullOrWhiteSpace(e.InstanceId)
                                   && e.InstanceId.Contains(compact, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasActiveMatchingAudioEndpoint(
        IReadOnlyList<AudioEndpointInfo> endpoints,
        Guid containerId,
        string? address)
    {
        if (containerId != Guid.Empty && endpoints.Any(e => e.ContainerId == containerId && e.IsActive))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(address))
        {
            var compact = address.Replace(":", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
            if (compact.Length == 12 &&
                endpoints.Any(e => e.IsActive && !string.IsNullOrWhiteSpace(e.InstanceId)
                                   && e.InstanceId.Contains(compact, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetBoolProperty(IReadOnlyDictionary<string, object> props, string key, out bool value)
    {
        if (props.TryGetValue(key, out var raw) && raw is bool b)
        {
            value = b;
            return true;
        }

        value = false;
        return false;
    }

    private static bool TryGetGuidProperty(IReadOnlyDictionary<string, object> props, string key, out Guid value)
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

    private static string? TryGetStringProperty(IReadOnlyDictionary<string, object> props, string key)
    {
        return props.TryGetValue(key, out var raw) ? raw as string : null;
    }

    private static string? TryGetCategoryString(IReadOnlyDictionary<string, object> props)
    {
        if (!props.TryGetValue("System.Devices.Aep.Category", out var raw) || raw is null)
        {
            return null;
        }

        return raw switch
        {
            string s => s,
            IEnumerable<string> list => string.Join(",", list),
            _ => raw.ToString()
        };
    }

    private static short? TryGetSignalStrength(IReadOnlyDictionary<string, object> props)
    {
        if (!props.TryGetValue("System.Devices.Aep.SignalStrength", out var raw) || raw is null)
        {
            return null;
        }

        return raw switch
        {
            short s => s,
            int i when i is >= short.MinValue and <= short.MaxValue => (short)i,
            sbyte sb => sb,
            _ => null
        };
    }

    private static void StopWatcher(
        ref DeviceWatcher? watcher,
        Windows.Foundation.TypedEventHandler<DeviceWatcher, DeviceInformation> onAdded,
        Windows.Foundation.TypedEventHandler<DeviceWatcher, DeviceInformationUpdate> onUpdated,
        Windows.Foundation.TypedEventHandler<DeviceWatcher, DeviceInformationUpdate> onRemoved,
        Windows.Foundation.TypedEventHandler<DeviceWatcher, object> onStopped)
    {
        if (watcher is null)
        {
            return;
        }

        watcher.Added -= onAdded;
        watcher.Updated -= onUpdated;
        watcher.Removed -= onRemoved;
        watcher.Stopped -= onStopped;

        if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
        {
            watcher.Stop();
        }

        watcher = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopWatchingAsync().ConfigureAwait(false);

        lock (_advLock)
        {
            if (_bleAdvWatcher is not null)
            {
                _bleAdvWatcher.Received -= OnBleAdvertisementReceived;
                _bleAdvWatcher.Stopped -= OnBleAdvertisementWatcherStopped;
                _bleAdvWatcher = null;
            }
        }

        _lifecycleLock.Dispose();
    }

    private sealed class DeviceSnapshotRecord(DeviceInformation deviceInformation, BluetoothDeviceInfo model)
    {
        public DeviceInformation DeviceInformation { get; } = deviceInformation;
        public BluetoothDeviceInfo Model { get; set; } = model;
    }
}
