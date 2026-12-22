using System.Collections.Concurrent;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using Microsoft.Extensions.Logging;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace BluetoothManager.Infrastructure.Bluetooth;

/// <summary>
/// On-demand WinRT nearby unpaired Bluetooth Classic & BLE discovery and explicit interactive pairing service.
/// Handles Bluetooth 2.0 legacy PIN ("0000" auto-try with interactive fallback), SSP ConfirmOnly/ConfirmPinMatch,
/// keyboard DisplayPin, and explicit Windows unpairing (WinRT UnpairAsync + Win32 BluetoothRemoveDevice fallback).
/// </summary>
public sealed class WinRtBluetoothPairingService(
    IClock clock,
    ILogger<WinRtBluetoothPairingService> logger)
    : IBluetoothPairingService
{
    private static readonly string[] ScanRequestedProperties =
    [
        "System.Devices.Aep.DeviceAddress",
        "System.Devices.Aep.CanPair",
        "System.Devices.Aep.IsPaired",
        "System.Devices.Aep.IsPresent",
        "System.Devices.Aep.Category",
        "System.Devices.Aep.SignalStrength",
        "System.Devices.Aep.Bluetooth.Le.IsConnectable"
    ];

    private readonly SemaphoreSlim _scanLock = new(1, 1);
    private readonly SemaphoreSlim _pairLock = new(1, 1);
    private readonly ConcurrentDictionary<string, NearbyRecord> _discovered = new(StringComparer.OrdinalIgnoreCase);

    private DeviceWatcher? _classicScanWatcher;
    private DeviceWatcher? _bleScanWatcher;
    private string? _activeAdapterMac;
    private bool _isScanning;
    private bool _disposed;

    public event EventHandler<DiscoveredNearbyDevice>? NearbyDeviceDiscovered;
    public event EventHandler<DiscoveredNearbyDevice>? NearbyDeviceUpdated;
    public event EventHandler<string>? NearbyDeviceRemoved;
    public event EventHandler<bool>? ScanningStateChanged;

    public bool IsScanning => _isScanning;

    public async Task StartNearbyScanAsync(CancellationToken cancellationToken = default)
    {
        await _scanLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || _isScanning)
            {
                return;
            }

            _discovered.Clear();
            var adapter = await TryGetActiveAdapterAsync(cancellationToken).ConfigureAwait(false);
            if (adapter is null)
            {
                logger.LogWarning("Cannot start nearby Bluetooth scan: no active Bluetooth adapter found.");
                ScanningStateChanged?.Invoke(this, false);
                return;
            }

            _activeAdapterMac = adapter.BluetoothAddress != 0
                ? BluetoothDeviceClassifier.FormatBluetoothAddress(adapter.BluetoothAddress)
                : null;

            bool startedAny = false;

            if (adapter.IsClassicSupported)
            {
                try
                {
                    var classicSelector = BluetoothDevice.GetDeviceSelectorFromPairingState(false);
                    _classicScanWatcher = DeviceInformation.CreateWatcher(
                        classicSelector,
                        ScanRequestedProperties,
                        DeviceInformationKind.AssociationEndpoint);
                    _classicScanWatcher.Added += OnClassicNearbyAdded;
                    _classicScanWatcher.Updated += OnClassicNearbyUpdated;
                    _classicScanWatcher.Removed += OnNearbyRemoved;
                    _classicScanWatcher.Stopped += OnScanWatcherStopped;
                    _classicScanWatcher.Start();
                    startedAny = true;
                    logger.LogInformation("Started nearby Bluetooth Classic discovery scan.");
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Unable to start Bluetooth Classic nearby scan watcher.");
                    StopWatcher(ref _classicScanWatcher, OnClassicNearbyAdded, OnClassicNearbyUpdated, OnNearbyRemoved, OnScanWatcherStopped);
                }
            }

            if (adapter.IsLowEnergySupported)
            {
                try
                {
                    var bleSelector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(false);
                    _bleScanWatcher = DeviceInformation.CreateWatcher(
                        bleSelector,
                        ScanRequestedProperties,
                        DeviceInformationKind.AssociationEndpoint);
                    _bleScanWatcher.Added += OnBleNearbyAdded;
                    _bleScanWatcher.Updated += OnBleNearbyUpdated;
                    _bleScanWatcher.Removed += OnNearbyRemoved;
                    _bleScanWatcher.Stopped += OnScanWatcherStopped;
                    _bleScanWatcher.Start();
                    startedAny = true;
                    logger.LogInformation("Started nearby Bluetooth LE discovery scan.");
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Unable to start Bluetooth LE nearby scan watcher (adapter may be Classic-only).");
                    StopWatcher(ref _bleScanWatcher, OnBleNearbyAdded, OnBleNearbyUpdated, OnNearbyRemoved, OnScanWatcherStopped);
                }
            }

            _isScanning = startedAny;
            ScanningStateChanged?.Invoke(this, _isScanning);
        }
        finally
        {
            _scanLock.Release();
        }
    }

    public async Task StopNearbyScanAsync(CancellationToken cancellationToken = default)
    {
        await _scanLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            StopWatchersLocked();
        }
        finally
        {
            _scanLock.Release();
        }
    }

    public async Task<PairingOutcome> PairDeviceAsync(
        string deviceId,
        Func<PairingPromptRequest, Task<PairingPromptResponse>> promptCallback,
        PairingOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentNullException.ThrowIfNull(promptCallback);

        var effectiveOptions = options ?? new PairingOptions();

        if (!await _pairLock.WaitAsync(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false))
        {
            return new PairingOutcome
            {
                DeviceId = deviceId,
                Status = PairingResultStatus.OperationAlreadyInProgress,
                Message = "Another pairing operation is already in progress. Please wait for it to finish."
            };
        }

        try
        {
            var adapter = await TryGetActiveAdapterAsync(cancellationToken).ConfigureAwait(false);
            if (adapter is null)
            {
                return new PairingOutcome
                {
                    DeviceId = deviceId,
                    Status = PairingResultStatus.RadioUnavailable,
                    Message = "No active Bluetooth adapter detected."
                };
            }

            try
            {
                var radio = await adapter.GetRadioAsync().AsTask(cancellationToken).ConfigureAwait(false);
                if (radio is not null && radio.State != RadioState.On)
                {
                    return new PairingOutcome
                    {
                        DeviceId = deviceId,
                        Status = PairingResultStatus.RadioUnavailable,
                        Message = "Bluetooth radio is turned off. Turn Bluetooth on before pairing."
                    };
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Unable to query adapter radio state before pairing; continuing.");
            }

            // Stop active inquiry scan and let HCI settle briefly (prevents Command Disallowed on Bluetooth 2.0/USB adapters)
            var wasScanning = _isScanning;
            await StopNearbyScanAsync(cancellationToken).ConfigureAwait(false);
            if (wasScanning)
            {
                await Task.Delay(350, cancellationToken).ConfigureAwait(false);
            }

            var deviceInfo = await TryLoadDeviceInfoAsync(deviceId, cancellationToken).ConfigureAwait(false);
            if (deviceInfo is null)
            {
                return new PairingOutcome
                {
                    DeviceId = deviceId,
                    Status = PairingResultStatus.NotReadyToPair,
                    Message = "The selected device is no longer reachable. Put it in pairing mode and scan again."
                };
            }

            var displayName = !string.IsNullOrWhiteSpace(deviceInfo.Name) ? deviceInfo.Name : deviceId;

            if (deviceInfo.Pairing.IsPaired)
            {
                return new PairingOutcome
                {
                    DeviceId = deviceId,
                    Status = PairingResultStatus.AlreadyPaired,
                    Message = $"'{displayName}' is already paired with Windows."
                };
            }

            if (!deviceInfo.Pairing.CanPair)
            {
                return new PairingOutcome
                {
                    DeviceId = deviceId,
                    Status = PairingResultStatus.NotReadyToPair,
                    Message = $"'{displayName}' is not currently in pairing mode (CanPair = false)."
                };
            }

            var category = effectiveOptions.DeviceCategory;
            if (category == BluetoothDeviceCategory.Unknown && _discovered.TryGetValue(deviceId, out var known))
            {
                category = known.Model.Category;
            }
            if (category == BluetoothDeviceCategory.Unknown)
            {
                category = BluetoothDeviceClassifier.ClassifyClassic(null, false, null, displayName);
            }

            // IMPORTANT: Do NOT include DisplayPin for gamepads/audio/non-keyboard devices.
            // On Bluetooth 2.0/Legacy adapters, including DisplayPin causes Windows to generate a random
            // keyboard PIN for gamepads (e.g. Switch Pro Controller / DualShock 4), which immediately fails.
            var ceremonies = category == BluetoothDeviceCategory.Keyboard
                ? DevicePairingKinds.ProvidePin | DevicePairingKinds.DisplayPin | DevicePairingKinds.ConfirmOnly | DevicePairingKinds.ConfirmPinMatch
                : DevicePairingKinds.ProvidePin | DevicePairingKinds.ConfirmOnly | DevicePairingKinds.ConfirmPinMatch;

            logger.LogInformation(
                "Initiating explicit user pairing for '{Device}' (Category={Category}, AutoTry0000={AutoPin}, Ceremonies={Ceremonies}).",
                displayName,
                category,
                effectiveOptions.AutoTryDefaultPin0000,
                ceremonies);

            PairingPassResult passResult;

            if (effectiveOptions.AutoTryDefaultPin0000)
            {
                // Mode A: Automatically try default PIN ("0000") first when ProvidePin is requested
                var defaultPin = string.IsNullOrWhiteSpace(effectiveOptions.DefaultPin) ? "0000" : effectiveOptions.DefaultPin.Trim();
                passResult = await ExecutePairingWithProtectionFallbackAsync(
                    deviceId,
                    displayName,
                    ceremonies,
                    prefilledPin: defaultPin,
                    promptCallback,
                    cancellationToken).ConfigureAwait(false);

                // If auto "0000" did not succeed and user didn't cancel or get blocked by permissions,
                // prompt the user to enter a custom PIN and retry!
                if (!IsPairingSuccess(passResult.Status)
                    && !passResult.UserCancelled
                    && passResult.Status is not PairingResultStatus.AccessDenied
                    and not PairingResultStatus.RadioUnavailable
                    and not PairingResultStatus.OperationAlreadyInProgress)
                {
                    logger.LogInformation(
                        "Automatic pairing (default PIN '{Pin}') did not succeed for '{Device}' (Status={Status}, ProvidePinRequested={PinReq}). Prompting user for PIN.",
                        defaultPin,
                        displayName,
                        passResult.Status,
                        passResult.ProvidePinRequested);

                    var manualPrompt = await promptCallback(new PairingPromptRequest
                    {
                        DeviceId = deviceId,
                        DeviceName = displayName,
                        CeremonyKind = PairingCeremonyKind.ProvidePin,
                        Message = passResult.ProvidePinRequested
                            ? $"Default PIN '{defaultPin}' was not accepted by '{displayName}'. Enter the pairing PIN below:"
                            : $"Automatic pairing with '{displayName}' did not complete ({passResult.Status}). Enter the device PIN (e.g. 0000 or 1234) to retry:"
                    }).ConfigureAwait(false);

                    if (!manualPrompt.Accepted)
                    {
                        return new PairingOutcome
                        {
                            DeviceId = deviceId,
                            Status = PairingResultStatus.PairingCanceled,
                            Message = $"Pairing with '{displayName}' was cancelled."
                        };
                    }

                    var userPin = manualPrompt.EnteredPin?.Trim();
                    if (!string.IsNullOrEmpty(userPin))
                    {
                        passResult = await ExecutePairingWithProtectionFallbackAsync(
                            deviceId,
                            displayName,
                            DevicePairingKinds.ProvidePin | DevicePairingKinds.ConfirmOnly | DevicePairingKinds.ConfirmPinMatch,
                            prefilledPin: userPin,
                            promptCallback,
                            cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            else
            {
                // Mode B: Auto-try 0000 disabled -> immediately show the PIN entry dialog before starting pairing
                var immediatePrompt = await promptCallback(new PairingPromptRequest
                {
                    DeviceId = deviceId,
                    DeviceName = displayName,
                    CeremonyKind = PairingCeremonyKind.ProvidePin,
                    Message = $"Enter the pairing PIN for '{displayName}' (leave empty to pair without PIN):"
                }).ConfigureAwait(false);

                if (!immediatePrompt.Accepted)
                {
                    return new PairingOutcome
                    {
                        DeviceId = deviceId,
                        Status = PairingResultStatus.PairingCanceled,
                        Message = $"Pairing with '{displayName}' was cancelled."
                    };
                }

                var userPin = string.IsNullOrWhiteSpace(immediatePrompt.EnteredPin)
                    ? null
                    : immediatePrompt.EnteredPin.Trim();

                var manualCeremonies = userPin is not null
                    ? DevicePairingKinds.ProvidePin | DevicePairingKinds.ConfirmOnly | DevicePairingKinds.ConfirmPinMatch
                    : ceremonies;

                passResult = await ExecutePairingWithProtectionFallbackAsync(
                    deviceId,
                    displayName,
                    manualCeremonies,
                    prefilledPin: userPin,
                    promptCallback,
                    cancellationToken).ConfigureAwait(false);
            }

            // Rare fallback: if a non-keyboard device explicitly requires DisplayPin (RequiredHandlerNotRegistered)
            if (passResult.Status == PairingResultStatus.RequiredHandlerNotRegistered
                && !ceremonies.HasFlag(DevicePairingKinds.DisplayPin))
            {
                logger.LogInformation("Retrying pairing for '{Device}' with DisplayPin enabled.", displayName);
                passResult = await ExecuteSinglePairingPassAsync(
                    deviceId,
                    displayName,
                    ceremonies | DevicePairingKinds.DisplayPin,
                    DevicePairingProtectionLevel.Default,
                    prefilledPin: null,
                    promptCallback,
                    cancellationToken).ConfigureAwait(false);
            }

            var message = BuildOutcomeMessage(displayName, passResult.Status);
            logger.LogInformation("Pairing finished for '{Device}': Status={Status} ({Message}).",
                displayName, passResult.Status, message);

            if (IsPairingSuccess(passResult.Status))
            {
                _discovered.TryRemove(deviceId, out _);
                NearbyDeviceRemoved?.Invoke(this, deviceId);
            }

            return new PairingOutcome
            {
                DeviceId = deviceId,
                Status = passResult.Status,
                Message = message
            };
        }
        catch (OperationCanceledException)
        {
            return new PairingOutcome
            {
                DeviceId = deviceId,
                Status = PairingResultStatus.PairingCanceled,
                Message = "Pairing was cancelled."
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error pairing device {DeviceId}.", deviceId);
            return new PairingOutcome
            {
                DeviceId = deviceId,
                Status = PairingResultStatus.Failed,
                Message = $"Pairing failed: {ex.Message}"
            };
        }
        finally
        {
            _pairLock.Release();
        }
    }

    private async Task<PairingPassResult> ExecutePairingWithProtectionFallbackAsync(
        string deviceId,
        string displayName,
        DevicePairingKinds ceremonies,
        string? prefilledPin,
        Func<PairingPromptRequest, Task<PairingPromptResponse>> promptCallback,
        CancellationToken cancellationToken)
    {
        var first = await ExecuteSinglePairingPassAsync(
            deviceId,
            displayName,
            ceremonies,
            DevicePairingProtectionLevel.Default,
            prefilledPin,
            promptCallback,
            cancellationToken).ConfigureAwait(false);

        if (IsPairingSuccess(first.Status) || first.UserCancelled)
        {
            return first;
        }

        // Legacy Bluetooth 2.0 adapters / HID controllers often fail Default protection negotiation
        // and succeed with DevicePairingProtectionLevel.None (standard legacy PIN link key).
        if (first.Status is PairingResultStatus.ProtectionLevelCouldNotBeMet
            or PairingResultStatus.Failed
            or PairingResultStatus.ConnectionRejected)
        {
            logger.LogInformation(
                "Retrying pairing for '{Device}' with ProtectionLevel=None after {Status}.",
                displayName,
                first.Status);

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);

            var second = await ExecuteSinglePairingPassAsync(
                deviceId,
                displayName,
                ceremonies,
                DevicePairingProtectionLevel.None,
                prefilledPin,
                promptCallback,
                cancellationToken).ConfigureAwait(false);

            return second with
            {
                ProvidePinRequested = first.ProvidePinRequested || second.ProvidePinRequested
            };
        }

        return first;
    }

    private async Task<PairingPassResult> ExecuteSinglePairingPassAsync(
        string deviceId,
        string displayName,
        DevicePairingKinds ceremonies,
        DevicePairingProtectionLevel protectionLevel,
        string? prefilledPin,
        Func<PairingPromptRequest, Task<PairingPromptResponse>> promptCallback,
        CancellationToken cancellationToken)
    {
        var deviceInfo = await TryLoadDeviceInfoAsync(deviceId, cancellationToken).ConfigureAwait(false);
        if (deviceInfo is null)
        {
            return new PairingPassResult(PairingResultStatus.NotReadyToPair, false, false);
        }

        if (deviceInfo.Pairing.IsPaired)
        {
            return new PairingPassResult(PairingResultStatus.AlreadyPaired, false, false);
        }

        bool providePinRequested = false;
        bool userCancelled = false;
        var customPairing = deviceInfo.Pairing.Custom;

        async void OnPairingRequested(DeviceInformationCustomPairing sender, DevicePairingRequestedEventArgs args)
        {
            var deferral = args.GetDeferral();
            try
            {
                logger.LogInformation(
                    "Windows pairing ceremony requested for '{Device}': Kind={Kind}, Protection={Protection}.",
                    displayName,
                    args.PairingKind,
                    protectionLevel);

                switch (args.PairingKind)
                {
                    case DevicePairingKinds.ConfirmOnly:
                        args.Accept();
                        break;

                    case DevicePairingKinds.ConfirmPinMatch:
                    {
                        var response = await promptCallback(new PairingPromptRequest
                        {
                            DeviceId = deviceId,
                            DeviceName = displayName,
                            CeremonyKind = PairingCeremonyKind.ConfirmPinMatch,
                            Pin = args.Pin,
                            Message = $"Confirm that the code below matches the PIN displayed on '{displayName}':"
                        }).ConfigureAwait(false);

                        if (response.Accepted)
                        {
                            args.Accept();
                        }
                        else
                        {
                            userCancelled = true;
                        }
                        break;
                    }

                    case DevicePairingKinds.DisplayPin:
                    {
                        args.Accept();
                        _ = promptCallback(new PairingPromptRequest
                        {
                            DeviceId = deviceId,
                            DeviceName = displayName,
                            CeremonyKind = PairingCeremonyKind.DisplayPin,
                            Pin = args.Pin,
                            Message = $"Type this PIN on '{displayName}' and press Enter:"
                        });
                        break;
                    }

                    case DevicePairingKinds.ProvidePin:
                    {
                        providePinRequested = true;
                        if (!string.IsNullOrEmpty(prefilledPin))
                        {
                            logger.LogInformation("Supplying PIN automatically for '{Device}' during ProvidePin ceremony.", displayName);
                            args.Accept(prefilledPin);
                        }
                        else
                        {
                            var response = await promptCallback(new PairingPromptRequest
                            {
                                DeviceId = deviceId,
                                DeviceName = displayName,
                                CeremonyKind = PairingCeremonyKind.ProvidePin,
                                Message = $"Enter the pairing PIN for '{displayName}' (commonly 0000 or 1234):"
                            }).ConfigureAwait(false);

                            if (response.Accepted && !string.IsNullOrWhiteSpace(response.EnteredPin))
                            {
                                args.Accept(response.EnteredPin.Trim());
                            }
                            else
                            {
                                userCancelled = true;
                            }
                        }
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error during pairing ceremony callback for '{Device}'.", displayName);
            }
            finally
            {
                deferral.Complete();
            }
        }

        customPairing.PairingRequested += OnPairingRequested;
        try
        {
            var result = await customPairing
                .PairAsync(ceremonies, protectionLevel)
                .AsTask(cancellationToken)
                .ConfigureAwait(false);

            return new PairingPassResult(MapPairingStatus(result.Status), providePinRequested, userCancelled);
        }
        finally
        {
            customPairing.PairingRequested -= OnPairingRequested;
        }
    }

    public async Task<UnpairOutcome> UnpairDeviceAsync(
        string deviceId,
        ulong rawBluetoothAddress = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);

        await _pairLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopNearbyScanAsync(cancellationToken).ConfigureAwait(false);

            var info = await TryLoadDeviceInfoAsync(deviceId, cancellationToken).ConfigureAwait(false);

            if (info is not null)
            {
                if (!info.Pairing.IsPaired)
                {
                    return new UnpairOutcome
                    {
                        DeviceId = deviceId,
                        IsSuccess = true,
                        WindowsUnpaired = false,
                        Message = $"'{info.Name}' was already unpaired in Windows."
                    };
                }

                logger.LogInformation("Initiating explicit Windows unpair for '{Name}' ({Id}).", info.Name, deviceId);
                var result = await info.Pairing.UnpairAsync().AsTask(cancellationToken).ConfigureAwait(false);

                if (result.Status is DeviceUnpairingResultStatus.Unpaired or DeviceUnpairingResultStatus.AlreadyUnpaired)
                {
                    logger.LogInformation("WinRT UnpairAsync succeeded for '{Name}': {Status}.", info.Name, result.Status);
                    return new UnpairOutcome
                    {
                        DeviceId = deviceId,
                        IsSuccess = true,
                        WindowsUnpaired = result.Status == DeviceUnpairingResultStatus.Unpaired,
                        Message = $"Successfully unpaired '{info.Name}' from Windows."
                    };
                }

                if (result.Status == DeviceUnpairingResultStatus.AccessDenied)
                {
                    return new UnpairOutcome
                    {
                        DeviceId = deviceId,
                        IsSuccess = false,
                        WindowsUnpaired = false,
                        Message = $"Windows denied permission to unpair '{info.Name}'."
                    };
                }

                logger.LogWarning("WinRT UnpairAsync returned {Status} for '{Name}'; attempting Win32 fallback if Classic.", result.Status, info.Name);
            }

            var addr = rawBluetoothAddress != 0
                ? rawBluetoothAddress
                : TryExtractRemoteAddressFromDeviceId(deviceId);

            if (addr != 0)
            {
                var (removedOrAbsent, wasRemoved, diag) = Win32BluetoothDisconnectHelper.TryRemoveClassicPairing(addr, logger);
                // If WinRT saw the device IS still paired and failed to unpair (e.g. radio turned off),
                // ERROR_NOT_FOUND from Win32 must NOT be treated as a successful unpair.
                var winRtStillSawPaired = info is not null && info.Pairing.IsPaired;
                if (wasRemoved || (removedOrAbsent && !winRtStillSawPaired))
                {
                    return new UnpairOutcome
                    {
                        DeviceId = deviceId,
                        IsSuccess = true,
                        WindowsUnpaired = wasRemoved,
                        Message = wasRemoved
                            ? "Successfully unpaired device from Windows."
                            : "Device was no longer paired in Windows."
                    };
                }

                return new UnpairOutcome
                {
                    DeviceId = deviceId,
                    IsSuccess = false,
                    WindowsUnpaired = false,
                    Message = $"Unable to unpair device from Windows ({diag})."
                };
            }

            if (info is null)
            {
                return new UnpairOutcome
                {
                    DeviceId = deviceId,
                    IsSuccess = true,
                    WindowsUnpaired = false,
                    Message = "Device was no longer present in Windows Bluetooth records."
                };
            }

            return new UnpairOutcome
            {
                DeviceId = deviceId,
                IsSuccess = false,
                WindowsUnpaired = false,
                Message = "Windows could not unpair this device. You can remove it from Windows Settings -> Bluetooth & devices."
            };
        }
        catch (OperationCanceledException)
        {
            return new UnpairOutcome
            {
                DeviceId = deviceId,
                IsSuccess = false,
                Message = "Unpair operation was cancelled."
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error unpairing device {DeviceId}.", deviceId);
            return new UnpairOutcome
            {
                DeviceId = deviceId,
                IsSuccess = false,
                Message = $"Error unpairing device: {ex.Message}"
            };
        }
        finally
        {
            _pairLock.Release();
        }
    }

    private async Task<DeviceInformation?> TryLoadDeviceInfoAsync(string deviceId, CancellationToken cancellationToken)
    {
        try
        {
            return await DeviceInformation.CreateFromIdAsync(
                deviceId,
                ScanRequestedProperties,
                DeviceInformationKind.AssociationEndpoint).AsTask(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "DeviceInformation.CreateFromIdAsync could not open {DeviceId}.", deviceId);
            return null;
        }
    }

    private static bool IsPairingSuccess(PairingResultStatus status) =>
        status is PairingResultStatus.Paired or PairingResultStatus.AlreadyPaired;

    private static ulong TryExtractRemoteAddressFromDeviceId(string deviceId)
    {
        var dashIdx = deviceId.LastIndexOf('-');
        if (dashIdx < 0 || dashIdx + 1 >= deviceId.Length)
        {
            return 0;
        }

        return BluetoothDeviceClassifier.ParseBluetoothAddress(deviceId[(dashIdx + 1)..]);
    }

    private void OnClassicNearbyAdded(DeviceWatcher sender, DeviceInformation args) =>
        HandleNearbyAdded(args, BluetoothProtocolType.Classic);

    private void OnBleNearbyAdded(DeviceWatcher sender, DeviceInformation args) =>
        HandleNearbyAdded(args, BluetoothProtocolType.LowEnergy);

    private void OnClassicNearbyUpdated(DeviceWatcher sender, DeviceInformationUpdate args) =>
        HandleNearbyUpdated(args, BluetoothProtocolType.Classic);

    private void OnBleNearbyUpdated(DeviceWatcher sender, DeviceInformationUpdate args) =>
        HandleNearbyUpdated(args, BluetoothProtocolType.LowEnergy);

    private void HandleNearbyAdded(DeviceInformation info, BluetoothProtocolType protocol)
    {
        if (_disposed || !BelongsToActiveAdapter(info.Id))
        {
            return;
        }

        var model = BuildNearbyModel(info, protocol);
        if (model.IsPaired || !model.CanPair)
        {
            return;
        }

        _discovered[info.Id] = new NearbyRecord(info, model);
        NearbyDeviceDiscovered?.Invoke(this, model.Clone());
    }

    private void HandleNearbyUpdated(DeviceInformationUpdate update, BluetoothProtocolType protocol)
    {
        if (_disposed || !BelongsToActiveAdapter(update.Id))
        {
            return;
        }

        if (!_discovered.TryGetValue(update.Id, out var record))
        {
            return;
        }

        record.DeviceInfo.Update(update);
        var updated = BuildNearbyModel(record.DeviceInfo, protocol);
        record.Model = updated;

        if (updated.IsPaired)
        {
            _discovered.TryRemove(update.Id, out _);
            NearbyDeviceRemoved?.Invoke(this, update.Id);
            return;
        }

        NearbyDeviceUpdated?.Invoke(this, updated.Clone());
    }

    private void OnNearbyRemoved(DeviceWatcher sender, DeviceInformationUpdate args)
    {
        if (_disposed) return;
        if (_discovered.TryRemove(args.Id, out _))
        {
            NearbyDeviceRemoved?.Invoke(this, args.Id);
        }
    }

    private void OnScanWatcherStopped(DeviceWatcher sender, object args)
    {
        logger.LogDebug("Nearby scan watcher stopped (Status={Status}).", sender.Status);
    }

    private DiscoveredNearbyDevice BuildNearbyModel(DeviceInformation info, BluetoothProtocolType protocol)
    {
        var addressStr = info.Properties.TryGetValue("System.Devices.Aep.DeviceAddress", out var addrObj)
            ? addrObj as string
            : null;
        var rawAddress = BluetoothDeviceClassifier.ParseBluetoothAddress(addressStr);
        var formattedAddress = rawAddress != 0
            ? BluetoothDeviceClassifier.FormatBluetoothAddress(rawAddress)
            : addressStr;

        var canPair = info.Pairing?.CanPair ?? (TryGetBool(info.Properties, "System.Devices.Aep.CanPair", out var cp) && cp);
        var isPaired = info.Pairing?.IsPaired ?? (TryGetBool(info.Properties, "System.Devices.Aep.IsPaired", out var ip) && ip);
        var isPresent = !TryGetBool(info.Properties, "System.Devices.Aep.IsPresent", out var pres) || pres;

        string? categoryMeta = null;
        if (info.Properties.TryGetValue("System.Devices.Aep.Category", out var catObj) && catObj is not null)
        {
            categoryMeta = catObj is IEnumerable<string> list ? string.Join(",", list) : catObj.ToString();
        }

        short? rssi = null;
        if (info.Properties.TryGetValue("System.Devices.Aep.SignalStrength", out var sigObj) && sigObj is not null)
        {
            rssi = sigObj switch
            {
                short s => s,
                int i when i is >= short.MinValue and <= short.MaxValue => (short)i,
                sbyte sb => sb,
                _ => null
            };
        }

        var category = protocol == BluetoothProtocolType.LowEnergy
            ? BluetoothDeviceClassifier.ClassifyLowEnergy(null, hasAudioEndpoint: false, categoryMeta, info.Name)
            : BluetoothDeviceClassifier.ClassifyClassic(null, hasAudioEndpoint: false, categoryMeta, info.Name);

        return new DiscoveredNearbyDevice
        {
            DeviceId = info.Id,
            Name = info.Name ?? string.Empty,
            BluetoothAddress = formattedAddress,
            RawBluetoothAddress = rawAddress,
            DeviceType = protocol,
            Category = category,
            CanPair = canPair,
            IsPaired = isPaired,
            IsPresent = isPresent,
            SignalStrengthDbm = rssi,
            LastSeen = clock.UtcNow
        };
    }

    private bool BelongsToActiveAdapter(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(_activeAdapterMac))
        {
            return true;
        }

        var dashIdx = deviceId.IndexOf('-');
        if (dashIdx < 17)
        {
            return true;
        }

        var candidate = deviceId.Substring(dashIdx - 17, 17);
        if (BluetoothDeviceClassifier.ParseBluetoothAddress(candidate) == 0)
        {
            return true;
        }

        return candidate.Equals(_activeAdapterMac, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<BluetoothAdapter?> TryGetActiveAdapterAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await BluetoothAdapter.GetDefaultAsync().AsTask(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private void StopWatchersLocked()
    {
        StopWatcher(ref _classicScanWatcher, OnClassicNearbyAdded, OnClassicNearbyUpdated, OnNearbyRemoved, OnScanWatcherStopped);
        StopWatcher(ref _bleScanWatcher, OnBleNearbyAdded, OnBleNearbyUpdated, OnNearbyRemoved, OnScanWatcherStopped);

        if (_isScanning)
        {
            _isScanning = false;
            ScanningStateChanged?.Invoke(this, false);
            logger.LogInformation("Stopped nearby Bluetooth discovery scan.");
        }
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

    private static bool TryGetBool(IReadOnlyDictionary<string, object> props, string key, out bool value)
    {
        if (props.TryGetValue(key, out var raw) && raw is bool b)
        {
            value = b;
            return true;
        }

        value = false;
        return false;
    }

    private static PairingResultStatus MapPairingStatus(DevicePairingResultStatus status) => status switch
    {
        DevicePairingResultStatus.Paired => PairingResultStatus.Paired,
        DevicePairingResultStatus.AlreadyPaired => PairingResultStatus.AlreadyPaired,
        DevicePairingResultStatus.NotReadyToPair => PairingResultStatus.NotReadyToPair,
        DevicePairingResultStatus.NotPaired => PairingResultStatus.NotPaired,
        DevicePairingResultStatus.ConnectionRejected => PairingResultStatus.ConnectionRejected,
        DevicePairingResultStatus.TooManyConnections => PairingResultStatus.TooManyConnections,
        DevicePairingResultStatus.HardwareFailure => PairingResultStatus.HardwareFailure,
        DevicePairingResultStatus.AuthenticationTimeout => PairingResultStatus.AuthenticationTimeout,
        DevicePairingResultStatus.AuthenticationNotAllowed => PairingResultStatus.AuthenticationNotAllowed,
        DevicePairingResultStatus.AuthenticationFailure => PairingResultStatus.AuthenticationFailure,
        DevicePairingResultStatus.NoSupportedProfiles => PairingResultStatus.NoSupportedProfiles,
        DevicePairingResultStatus.ProtectionLevelCouldNotBeMet => PairingResultStatus.ProtectionLevelCouldNotBeMet,
        DevicePairingResultStatus.AccessDenied => PairingResultStatus.AccessDenied,
        DevicePairingResultStatus.InvalidCeremonyData => PairingResultStatus.InvalidCeremonyData,
        DevicePairingResultStatus.PairingCanceled => PairingResultStatus.PairingCanceled,
        DevicePairingResultStatus.OperationAlreadyInProgress => PairingResultStatus.OperationAlreadyInProgress,
        DevicePairingResultStatus.RequiredHandlerNotRegistered => PairingResultStatus.RequiredHandlerNotRegistered,
        DevicePairingResultStatus.RejectedByHandler => PairingResultStatus.RejectedByHandler,
        DevicePairingResultStatus.RemoteDeviceHasAssociation => PairingResultStatus.RemoteDeviceHasAssociation,
        _ => PairingResultStatus.Failed
    };

    private static string BuildOutcomeMessage(string deviceName, PairingResultStatus status) => status switch
    {
        PairingResultStatus.Paired => $"Successfully paired with '{deviceName}'.",
        PairingResultStatus.AlreadyPaired => $"'{deviceName}' is already paired.",
        PairingResultStatus.NotReadyToPair => $"'{deviceName}' is not ready to pair. Make sure pairing mode is active.",
        PairingResultStatus.ConnectionRejected => $"'{deviceName}' rejected the pairing connection.",
        PairingResultStatus.AuthenticationTimeout => $"Pairing with '{deviceName}' timed out waiting for confirmation.",
        PairingResultStatus.AuthenticationFailure => $"Pairing authentication failed (wrong PIN or rejected on '{deviceName}').",
        PairingResultStatus.PairingCanceled or PairingResultStatus.RejectedByHandler => $"Pairing with '{deviceName}' was cancelled.",
        PairingResultStatus.AccessDenied => "Windows denied permission to pair this Bluetooth device.",
        PairingResultStatus.HardwareFailure => "Bluetooth adapter hardware error occurred during pairing.",
        PairingResultStatus.NoSupportedProfiles => $"'{deviceName}' does not expose a supported Windows Bluetooth profile.",
        _ => $"Pairing with '{deviceName}' did not complete ({status})."
    };

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopNearbyScanAsync().ConfigureAwait(false);
        _scanLock.Dispose();
        _pairLock.Dispose();
    }

    private sealed record PairingPassResult(
        PairingResultStatus Status,
        bool ProvidePinRequested,
        bool UserCancelled);

    private sealed class NearbyRecord(DeviceInformation deviceInfo, DiscoveredNearbyDevice model)
    {
        public DeviceInformation DeviceInfo { get; } = deviceInfo;
        public DiscoveredNearbyDevice Model { get; set; } = model;
    }
}
