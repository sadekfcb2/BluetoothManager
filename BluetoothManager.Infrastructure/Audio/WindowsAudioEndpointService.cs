using System.Runtime.InteropServices;
using BluetoothManager.Core.Events;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using Microsoft.Extensions.Logging;
using static BluetoothManager.Infrastructure.Audio.CoreAudioInterop;

namespace BluetoothManager.Infrastructure.Audio;

/// <summary>
/// Windows Core Audio integration for Bluetooth audio endpoints (A2DP Stereo and HFP Hands-Free).
/// Uses documented IMMDeviceEnumerator, IDeviceTopology, and IKsControl with KSPROPSETID_BtAudio
/// (KSPROPERTY_ONESHOT_RECONNECT / KSPROPERTY_ONESHOT_DISCONNECT) from Windows SDK ksmedia.h.
/// </summary>
public sealed class WindowsAudioEndpointService(ILogger<WindowsAudioEndpointService> logger)
    : IAudioEndpointService
{
    private readonly object _monitorLock = new();
    private IMMDeviceEnumerator? _notificationEnumerator;
    private NotificationClient? _notificationClient;
    private bool _disposed;

    public event EventHandler<AudioEndpointStateChangedEventArgs>? EndpointStateChanged;

    public void StartMonitoring()
    {
        lock (_monitorLock)
        {
            if (_disposed || _notificationEnumerator is not null)
            {
                return;
            }

            try
            {
                var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                var client = new NotificationClient(this);
                var hr = enumerator.RegisterEndpointNotificationCallback(client);
                if (hr < 0)
                {
                    logger.LogWarning("RegisterEndpointNotificationCallback failed with HRESULT 0x{Hr:X8}.", hr);
                    Marshal.ReleaseComObject(enumerator);
                    return;
                }

                _notificationEnumerator = enumerator;
                _notificationClient = client;
                logger.LogDebug("Core Audio endpoint notification monitoring started.");
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unable to initialize Core Audio endpoint notification monitoring.");
            }
        }
    }

    public void StopMonitoring()
    {
        lock (_monitorLock)
        {
            if (_notificationEnumerator is not null && _notificationClient is not null)
            {
                try
                {
                    _notificationEnumerator.UnregisterEndpointNotificationCallback(_notificationClient);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Error unregistering Core Audio endpoint notification callback.");
                }
            }

            if (_notificationEnumerator is not null)
            {
                try
                {
                    Marshal.ReleaseComObject(_notificationEnumerator);
                }
                catch
                {
                    // Ignore COM cleanup error during shutdown
                }
                _notificationEnumerator = null;
            }

            _notificationClient = null;
        }
    }

    public IReadOnlyList<AudioEndpointInfo> GetBluetoothAudioEndpoints()
    {
        var results = new List<AudioEndpointInfo>();
        IMMDeviceEnumerator? enumerator = null;

        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            CollectEndpoints(enumerator, EDataFlow.eRender, isRender: true, results);
            CollectEndpoints(enumerator, EDataFlow.eCapture, isRender: false, results);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to enumerate Windows Core Audio endpoints.");
        }
        finally
        {
            ReleaseCom(enumerator);
        }

        return results;
    }

    public IReadOnlyList<AudioEndpointInfo> FindEndpointsForDevice(BluetoothDeviceInfo device)
    {
        var all = GetBluetoothAudioEndpoints();
        if (all.Count == 0)
        {
            return Array.Empty<AudioEndpointInfo>();
        }

        var matches = new List<AudioEndpointInfo>();

        // 1. Primary correlation: exact Windows ContainerId match (most reliable)
        if (device.ContainerId.HasValue && device.ContainerId.Value != Guid.Empty)
        {
            var container = device.ContainerId.Value;
            matches.AddRange(all.Where(e => e.ContainerId == container));
        }

        // 2. Secondary correlation: 12-hex Bluetooth address embedded in PnP InstanceId
        if (matches.Count == 0 && !string.IsNullOrWhiteSpace(device.BluetoothAddress))
        {
            var compactAddress = device.BluetoothAddress
                .Replace(":", string.Empty, StringComparison.Ordinal)
                .Replace("-", string.Empty, StringComparison.Ordinal);

            if (compactAddress.Length == 12)
            {
                matches.AddRange(all.Where(e =>
                    !string.IsNullOrWhiteSpace(e.InstanceId) &&
                    e.InstanceId.Contains(compactAddress, StringComparison.OrdinalIgnoreCase)));
            }
        }

        // Sort render (Stereo/A2DP) endpoints before capture endpoints
        return matches
            .OrderByDescending(m => m.IsRender)
            .ThenByDescending(m => m.FriendlyName.Contains("Stereo", StringComparison.OrdinalIgnoreCase)
                                    || m.FriendlyName.Contains("Headphones", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public bool HasActiveAudioEndpoint(BluetoothDeviceInfo device)
    {
        var endpoints = FindEndpointsForDevice(device);
        return endpoints.Any(e => e.IsActive);
    }

    public (bool CommandAccepted, int EndpointsSignaled, string DiagnosticMessage) TrySendReconnectCommand(
        BluetoothDeviceInfo device)
    {
        return SendBtAudioKsProperty(device, KSPROPERTY_ONESHOT_RECONNECT, "KSPROPERTY_ONESHOT_RECONNECT");
    }

    public (bool CommandAccepted, int EndpointsSignaled, string DiagnosticMessage) TrySendDisconnectCommand(
        BluetoothDeviceInfo device)
    {
        return SendBtAudioKsProperty(device, KSPROPERTY_ONESHOT_DISCONNECT, "KSPROPERTY_ONESHOT_DISCONNECT");
    }

    private (bool CommandAccepted, int EndpointsSignaled, string DiagnosticMessage) SendBtAudioKsProperty(
        BluetoothDeviceInfo device,
        uint propertyId,
        string propertyName)
    {
        var endpoints = FindEndpointsForDevice(device);
        if (endpoints.Count == 0)
        {
            return (false, 0, "No matching Bluetooth Core Audio endpoint was found for this device.");
        }

        IMMDeviceEnumerator? enumerator = null;
        int signaled = 0;
        var errors = new List<string>();

        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();

            foreach (var endpoint in endpoints)
            {
                if (endpoint.IsDisabled)
                {
                    errors.Add($"{endpoint.FriendlyName}: endpoint is disabled in Windows Sound settings.");
                    continue;
                }

                var (ok, detail) = SendKsPropertyToEndpoint(enumerator, endpoint.EndpointId, propertyId);
                if (ok)
                {
                    signaled++;
                    logger.LogInformation(
                        "{Property} accepted by Bluetooth audio driver for '{Device}' via endpoint '{Endpoint}'.",
                        propertyName,
                        device.EffectiveDisplayName,
                        endpoint.FriendlyName);
                }
                else
                {
                    errors.Add($"{endpoint.FriendlyName}: {detail}");
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Core Audio KS command {Property} failed for {Device}.", propertyName, device.EffectiveDisplayName);
            return (false, signaled, $"Core Audio error: {ex.Message}");
        }
        finally
        {
            ReleaseCom(enumerator);
        }

        if (signaled > 0)
        {
            return (true, signaled, $"Sent {propertyName} to {signaled} Bluetooth audio endpoint(s).");
        }

        var errorSummary = errors.Count > 0 ? string.Join(" | ", errors) : "Driver did not accept KSPROPSETID_BtAudio.";
        return (false, 0, errorSummary);
    }

    private static (bool Accepted, string Detail) SendKsPropertyToEndpoint(
        IMMDeviceEnumerator enumerator,
        string endpointId,
        uint propertyId)
    {
        IMMDevice? endpointDevice = null;
        IDeviceTopology? topology = null;
        IConnector? connector = null;
        IMMDevice? adapterDevice = null;
        IKsControl? ksControl = null;

        try
        {
            int hr = enumerator.GetDevice(endpointId, out endpointDevice);
            if (hr < 0 || endpointDevice is null)
            {
                return (false, $"GetDevice failed (0x{hr:X8})");
            }

            var iidTopology = IID_IDeviceTopology;
            hr = endpointDevice.Activate(ref iidTopology, CLSCTX_ALL, IntPtr.Zero, out var topologyObj);
            if (hr < 0 || topologyObj is not IDeviceTopology devTopology)
            {
                return (false, $"Activate(IDeviceTopology) failed (0x{hr:X8})");
            }
            topology = devTopology;

            hr = topology.GetConnector(0, out connector);
            if (hr < 0 || connector is null)
            {
                return (false, $"GetConnector(0) failed (0x{hr:X8})");
            }

            hr = connector.GetDeviceIdConnectedTo(out var connectedDeviceId);
            if (hr < 0 || string.IsNullOrWhiteSpace(connectedDeviceId))
            {
                return (false, $"GetDeviceIdConnectedTo failed (0x{hr:X8})");
            }

            hr = enumerator.GetDevice(connectedDeviceId, out adapterDevice);
            if (hr < 0 || adapterDevice is null)
            {
                return (false, $"GetDevice(adapter) failed (0x{hr:X8})");
            }

            var iidKsControl = IID_IKsControl;
            hr = adapterDevice.Activate(ref iidKsControl, CLSCTX_ALL, IntPtr.Zero, out var ksObj);
            if (hr < 0 || ksObj is not IKsControl ks)
            {
                return (false, $"Activate(IKsControl) failed (0x{hr:X8})");
            }
            ksControl = ks;

            var prop = new KsProperty
            {
                Set = KSPROPSETID_BtAudio,
                Id = propertyId,
                Flags = KSPROPERTY_TYPE_GET
            };

            var size = Marshal.SizeOf<KsProperty>();
            var propPtr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(prop, propPtr, false);
                hr = ksControl.KsProperty(propPtr, (uint)size, IntPtr.Zero, 0, out _);
            }
            finally
            {
                Marshal.FreeHGlobal(propPtr);
            }

            if (hr >= 0)
            {
                return (true, "S_OK");
            }

            return (false, $"KsProperty rejected (HRESULT 0x{hr:X8})");
        }
        finally
        {
            ReleaseCom(ksControl);
            ReleaseCom(adapterDevice);
            ReleaseCom(connector);
            ReleaseCom(topology);
            ReleaseCom(endpointDevice);
        }
    }

    private void CollectEndpoints(
        IMMDeviceEnumerator enumerator,
        EDataFlow flow,
        bool isRender,
        List<AudioEndpointInfo> target)
    {
        IMMDeviceCollection? collection = null;
        try
        {
            var hr = enumerator.EnumAudioEndpoints(flow, DEVICE_STATE_ACTIVE | DEVICE_STATE_UNPLUGGED | DEVICE_STATE_DISABLED, out collection);
            if (hr < 0 || collection is null)
            {
                return;
            }

            hr = collection.GetCount(out var count);
            if (hr < 0)
            {
                return;
            }

            for (uint i = 0; i < count; i++)
            {
                IMMDevice? mmDevice = null;
                try
                {
                    if (collection.Item(i, out mmDevice) < 0 || mmDevice is null)
                    {
                        continue;
                    }

                    var info = ReadEndpointInfo(enumerator, mmDevice, isRender);
                    if (info is not null && info.IsBluetoothAudioEndpoint)
                    {
                        target.Add(info);
                    }
                }
                finally
                {
                    ReleaseCom(mmDevice);
                }
            }
        }
        finally
        {
            ReleaseCom(collection);
        }
    }

    private AudioEndpointInfo? ReadEndpointInfo(IMMDeviceEnumerator enumerator, IMMDevice mmDevice, bool isRender)
    {
        IPropertyStore? store = null;
        try
        {
            if (mmDevice.GetId(out var endpointId) < 0 || string.IsNullOrWhiteSpace(endpointId))
            {
                return null;
            }

            mmDevice.GetState(out var state);

            string friendlyName = string.Empty;
            Guid? containerId = null;
            string? instanceId = null;

            if (mmDevice.OpenPropertyStore(STGM_READ, out store) >= 0 && store is not null)
            {
                friendlyName = ReadStringProperty(store, PKEY_Device_FriendlyName) ?? string.Empty;
                containerId = ReadGuidProperty(store, PKEY_Device_ContainerId);
                instanceId = ReadStringProperty(store, PKEY_Device_InstanceId);
            }

            // Check connected adapter instance ID too because endpoint InstanceId is often SWD\MMDEVAPI\...
            var adapterInstanceId = TryReadConnectedAdapterInstanceId(enumerator, mmDevice);
            var combinedInstance = adapterInstanceId ?? instanceId;

            var isBt = IsBluetoothEndpoint(combinedInstance, friendlyName);

            return new AudioEndpointInfo
            {
                EndpointId = endpointId,
                FriendlyName = friendlyName,
                ContainerId = containerId,
                InstanceId = combinedInstance,
                IsRender = isRender,
                IsActive = (state & DEVICE_STATE_ACTIVE) != 0,
                IsUnplugged = (state & DEVICE_STATE_UNPLUGGED) != 0,
                IsDisabled = (state & DEVICE_STATE_DISABLED) != 0,
                IsBluetoothAudioEndpoint = isBt
            };
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to inspect audio endpoint properties.");
            return null;
        }
        finally
        {
            ReleaseCom(store);
        }
    }

    private static string? TryReadConnectedAdapterInstanceId(IMMDeviceEnumerator enumerator, IMMDevice endpointDevice)
    {
        IDeviceTopology? topology = null;
        IConnector? connector = null;
        IMMDevice? adapterDevice = null;
        IPropertyStore? store = null;

        try
        {
            var iidTopology = IID_IDeviceTopology;
            if (endpointDevice.Activate(ref iidTopology, CLSCTX_ALL, IntPtr.Zero, out var topoObj) < 0 || topoObj is not IDeviceTopology devTopo)
            {
                return null;
            }
            topology = devTopo;

            if (topology.GetConnector(0, out connector) < 0 || connector is null)
            {
                return null;
            }

            if (connector.GetDeviceIdConnectedTo(out var adapterId) < 0 || string.IsNullOrWhiteSpace(adapterId))
            {
                return null;
            }

            if (enumerator.GetDevice(adapterId, out adapterDevice) < 0 || adapterDevice is null)
            {
                return null;
            }

            if (adapterDevice.OpenPropertyStore(STGM_READ, out store) >= 0 && store is not null)
            {
                return ReadStringProperty(store, PKEY_Device_InstanceId);
            }

            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            ReleaseCom(store);
            ReleaseCom(adapterDevice);
            ReleaseCom(connector);
            ReleaseCom(topology);
        }
    }

    private static bool IsBluetoothEndpoint(string? instanceId, string? friendlyName)
    {
        if (!string.IsNullOrWhiteSpace(instanceId))
        {
            if (instanceId.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase)
                || instanceId.Contains("BTHHFENUM", StringComparison.OrdinalIgnoreCase)
                || instanceId.Contains("BTHLE", StringComparison.OrdinalIgnoreCase)
                || instanceId.Contains("BLUETOOTH", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(friendlyName) &&
            friendlyName.Contains("Hands-Free AG Audio", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static string? ReadStringProperty(IPropertyStore store, PropertyKey key)
    {
        var propKey = key;
        if (store.GetValue(ref propKey, out var variant) < 0)
        {
            return null;
        }

        try
        {
            return variant.TryGetString();
        }
        finally
        {
            PropVariantClear(ref variant);
        }
    }

    private static Guid? ReadGuidProperty(IPropertyStore store, PropertyKey key)
    {
        var propKey = key;
        if (store.GetValue(ref propKey, out var variant) < 0)
        {
            return null;
        }

        try
        {
            return variant.TryGetGuid();
        }
        finally
        {
            PropVariantClear(ref variant);
        }
    }

    private void OnEndpointChangedFromCom(string endpointId)
    {
        if (_disposed)
        {
            return;
        }

        // Dispatch off the Core Audio RPC callback thread so we never deadlock COM
        _ = Task.Run(() =>
        {
            if (_disposed) return;

            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? mmDevice = null;
            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                if (enumerator.GetDevice(endpointId, out mmDevice) < 0 || mmDevice is null)
                {
                    return;
                }

                var info = ReadEndpointInfo(enumerator, mmDevice, isRender: true);
                if (info is not null && info.IsBluetoothAudioEndpoint)
                {
                    EndpointStateChanged?.Invoke(this, new AudioEndpointStateChangedEventArgs(info));
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Error processing audio endpoint state change for {EndpointId}.", endpointId);
            }
            finally
            {
                ReleaseCom(mmDevice);
                ReleaseCom(enumerator);
            }
        });
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try
            {
                Marshal.ReleaseComObject(obj);
            }
            catch
            {
                // Ignore release errors
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopMonitoring();
    }

    private sealed class NotificationClient(WindowsAudioEndpointService owner) : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState)
        {
            owner.OnEndpointChangedFromCom(pwstrDeviceId);
            return 0;
        }

        public int OnDeviceAdded(string pwstrDeviceId)
        {
            owner.OnEndpointChangedFromCom(pwstrDeviceId);
            return 0;
        }

        public int OnDeviceRemoved(string pwstrDeviceId) => 0;

        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? pwstrDefaultDeviceId) => 0;

        public int OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) => 0;
    }
}
