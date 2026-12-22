using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Events;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using Microsoft.Extensions.Logging;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace BluetoothManager.Infrastructure.Bluetooth;

/// <summary>
/// Real Windows.Devices.Radios + BluetoothAdapter controller.
/// Detects adapter presence, removal, arrival, and external state toggles made via Windows Settings.
/// </summary>
public sealed class WinRtBluetoothRadioController(ILogger<WinRtBluetoothRadioController> logger)
    : IBluetoothRadioController
{
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private Radio? _bluetoothRadio;
    private DeviceWatcher? _adapterWatcher;
    private RadioStatusInfo _currentStatus = new()
    {
        State = BluetoothRadioState.Unknown,
        AdapterName = "Checking Bluetooth adapter..."
    };
    private bool _disposed;

    public event EventHandler<RadioStateChangedEventArgs>? RadioStateChanged;

    public async Task<RadioStatusInfo> InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            StartAdapterWatcherLocked();
            return await RefreshRadioInternalAsync(raiseIfChanged: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task<RadioStatusInfo> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RefreshRadioInternalAsync(raiseIfChanged: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task<(bool Success, RadioStatusInfo Status, string Message)> SetRadioEnabledAsync(
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var accessStatus = await Radio.RequestAccessAsync().AsTask(cancellationToken).ConfigureAwait(false);
            if (accessStatus != RadioAccessStatus.Allowed)
            {
                var deniedStatus = _currentStatus with
                {
                    CanToggleState = false,
                    StatusMessage = $"Windows denied radio control permission ({accessStatus}).",
                    UpdatedAt = DateTimeOffset.UtcNow
                };
                PublishStatusLocked(deniedStatus, raiseIfChanged: true);
                return (false, deniedStatus, deniedStatus.StatusMessage!);
            }

            if (_bluetoothRadio is null)
            {
                await RefreshRadioInternalAsync(raiseIfChanged: false, cancellationToken).ConfigureAwait(false);
            }

            if (_bluetoothRadio is null)
            {
                return (false, _currentStatus, "No Bluetooth adapter is currently available.");
            }

            var targetState = enabled ? RadioState.On : RadioState.Off;
            var setResult = await _bluetoothRadio.SetStateAsync(targetState).AsTask(cancellationToken).ConfigureAwait(false);

            var updated = await RefreshRadioInternalAsync(raiseIfChanged: true, cancellationToken).ConfigureAwait(false);

            if (setResult == RadioAccessStatus.Allowed)
            {
                var action = enabled ? "enabled" : "disabled";
                logger.LogInformation("Bluetooth radio {Action} successfully.", action);
                return (true, updated, $"Bluetooth radio {action}.");
            }

            var msg = $"Windows refused to change Bluetooth radio state ({setResult}).";
            logger.LogWarning("{Message}", msg);
            return (false, updated, msg);
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.LogWarning(ex, "Unauthorized to toggle Bluetooth radio.");
            return (false, _currentStatus, "Windows permissions prevent toggling Bluetooth from this process.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error changing Bluetooth radio state to {Enabled}.", enabled);
            return (false, _currentStatus, $"Failed to change Bluetooth radio state: {ex.Message}");
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private void StartAdapterWatcherLocked()
    {
        if (_adapterWatcher is not null)
        {
            return;
        }

        try
        {
            var selector = BluetoothAdapter.GetDeviceSelector();
            _adapterWatcher = DeviceInformation.CreateWatcher(selector);
            _adapterWatcher.Added += OnAdapterTopologyChanged;
            _adapterWatcher.Removed += OnAdapterTopologyRemoved;
            _adapterWatcher.Start();
            logger.LogDebug("Bluetooth adapter PnP watcher started.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to start Bluetooth adapter watcher.");
        }
    }

    private void OnAdapterTopologyChanged(DeviceWatcher sender, DeviceInformation args)
    {
        _ = Task.Run(async () =>
        {
            if (_disposed) return;
            try
            {
                logger.LogInformation("Bluetooth adapter detected: {Name} ({Id})", args.Name, args.Id);
                await GetStatusAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error refreshing Bluetooth radio after adapter arrival.");
            }
        });
    }

    private void OnAdapterTopologyRemoved(DeviceWatcher sender, DeviceInformationUpdate args)
    {
        _ = Task.Run(async () =>
        {
            if (_disposed) return;
            try
            {
                logger.LogWarning("Bluetooth adapter removed: {Id}", args.Id);
                await GetStatusAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error refreshing Bluetooth radio after adapter removal.");
            }
        });
    }

    private async Task<RadioStatusInfo> RefreshRadioInternalAsync(bool raiseIfChanged, CancellationToken cancellationToken)
    {
        try
        {
            RadioAccessStatus accessStatus;
            try
            {
                accessStatus = await Radio.RequestAccessAsync().AsTask(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Radio.RequestAccessAsync failed; continuing read-only inspection.");
                accessStatus = RadioAccessStatus.Unspecified;
            }

            BluetoothAdapter? adapter = null;
            try
            {
                adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "BluetoothAdapter.GetDefaultAsync failed.");
            }

            Radio? radio = null;
            if (adapter is not null)
            {
                try
                {
                    radio = await adapter.GetRadioAsync().AsTask(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "BluetoothAdapter.GetRadioAsync failed; falling back to Radio.GetRadiosAsync.");
                }
            }

            if (radio is null)
            {
                try
                {
                    var radios = await Radio.GetRadiosAsync().AsTask(cancellationToken).ConfigureAwait(false);
                    radio = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Radio.GetRadiosAsync failed.");
                }
            }

            AttachRadioLocked(radio);

            if (radio is null && adapter is null)
            {
                var notPresent = new RadioStatusInfo
                {
                    State = BluetoothRadioState.NotPresent,
                    AdapterName = "No Bluetooth Adapter Detected",
                    IsAdapterAvailable = false,
                    CanToggleState = false,
                    StatusMessage = "No active Bluetooth adapter was found on this PC.",
                    UpdatedAt = DateTimeOffset.UtcNow
                };
                PublishStatusLocked(notPresent, raiseIfChanged);
                return notPresent;
            }

            var mappedState = radio is not null
                ? MapRadioState(radio.State)
                : BluetoothRadioState.Unknown;

            var adapterName = !string.IsNullOrWhiteSpace(radio?.Name)
                ? radio.Name
                : "Windows Bluetooth Adapter";

            var address = adapter is not null && adapter.BluetoothAddress != 0
                ? BluetoothDeviceClassifier.FormatBluetoothAddress(adapter.BluetoothAddress)
                : null;

            var status = new RadioStatusInfo
            {
                State = mappedState,
                AdapterName = adapterName,
                RadioAddress = address,
                IsAdapterAvailable = true,
                IsClassicSupported = adapter?.IsClassicSupported ?? true,
                IsLowEnergySupported = adapter?.IsLowEnergySupported ?? false,
                CanToggleState = radio is not null && accessStatus == RadioAccessStatus.Allowed,
                StatusMessage = BuildStatusMessage(mappedState, accessStatus),
                UpdatedAt = DateTimeOffset.UtcNow
            };

            PublishStatusLocked(status, raiseIfChanged);
            return status;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error querying Bluetooth radio status.");
            var failed = _currentStatus with
            {
                StatusMessage = $"Error inspecting Bluetooth adapter: {ex.Message}",
                UpdatedAt = DateTimeOffset.UtcNow
            };
            PublishStatusLocked(failed, raiseIfChanged);
            return failed;
        }
    }

    private void AttachRadioLocked(Radio? radio)
    {
        if (ReferenceEquals(_bluetoothRadio, radio))
        {
            return;
        }

        if (_bluetoothRadio is not null)
        {
            _bluetoothRadio.StateChanged -= OnWinRtRadioStateChanged;
        }

        _bluetoothRadio = radio;

        if (_bluetoothRadio is not null)
        {
            _bluetoothRadio.StateChanged += OnWinRtRadioStateChanged;
        }
    }

    private void OnWinRtRadioStateChanged(Radio sender, object args)
    {
        _ = Task.Run(async () =>
        {
            if (_disposed) return;
            try
            {
                logger.LogInformation("External or local Bluetooth radio state change detected: {State}", sender.State);
                await GetStatusAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error handling radio StateChanged event.");
            }
        });
    }

    private void PublishStatusLocked(RadioStatusInfo newStatus, bool raiseIfChanged)
    {
        var previous = _currentStatus;
        _currentStatus = newStatus;

        if (raiseIfChanged &&
            (previous.State != newStatus.State
             || previous.IsAdapterAvailable != newStatus.IsAdapterAvailable
             || previous.CanToggleState != newStatus.CanToggleState
             || !string.Equals(previous.AdapterName, newStatus.AdapterName, StringComparison.Ordinal)))
        {
            RadioStateChanged?.Invoke(this, new RadioStateChangedEventArgs(previous, newStatus));
        }
    }

    private static BluetoothRadioState MapRadioState(RadioState state) => state switch
    {
        RadioState.On => BluetoothRadioState.On,
        RadioState.Off => BluetoothRadioState.Off,
        RadioState.Disabled => BluetoothRadioState.Disabled,
        _ => BluetoothRadioState.Unknown
    };

    private static string BuildStatusMessage(BluetoothRadioState state, RadioAccessStatus access)
    {
        var baseMsg = state switch
        {
            BluetoothRadioState.On => "Bluetooth radio is turned on and ready.",
            BluetoothRadioState.Off => "Bluetooth radio is turned off.",
            BluetoothRadioState.Disabled => "Bluetooth radio is disabled in hardware or Windows Device Manager.",
            BluetoothRadioState.NotPresent => "No Bluetooth adapter detected.",
            _ => "Bluetooth radio state is currently unknown."
        };

        if (access != RadioAccessStatus.Allowed && state != BluetoothRadioState.NotPresent)
        {
            return $"{baseMsg} (Radio toggle requires Windows radio access permission: {access}.)";
        }

        return baseMsg;
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;

        if (_bluetoothRadio is not null)
        {
            _bluetoothRadio.StateChanged -= OnWinRtRadioStateChanged;
            _bluetoothRadio = null;
        }

        if (_adapterWatcher is not null)
        {
            _adapterWatcher.Added -= OnAdapterTopologyChanged;
            _adapterWatcher.Removed -= OnAdapterTopologyRemoved;
            if (_adapterWatcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
            {
                _adapterWatcher.Stop();
            }
            _adapterWatcher = null;
        }

        _syncLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
