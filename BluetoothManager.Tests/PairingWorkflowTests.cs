using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using Xunit;

namespace BluetoothManager.Tests;

public sealed class PairingWorkflowTests
{
    private sealed class MockBluetoothPairingService : IBluetoothPairingService
    {
        public event EventHandler<DiscoveredNearbyDevice>? NearbyDeviceDiscovered;
        public event EventHandler<DiscoveredNearbyDevice>? NearbyDeviceUpdated;
        public event EventHandler<string>? NearbyDeviceRemoved;
        public event EventHandler<bool>? ScanningStateChanged;

        public bool IsScanning { get; private set; }
        public PairingCeremonyKind CeremonyToSimulate { get; set; } = PairingCeremonyKind.ConfirmOnly;
        public string SimulatedPin { get; set; } = "482910";
        public string RequiredLegacyPin { get; set; } = "0000";
        public List<string> TriedPins { get; } = [];
        public int PromptCallCount { get; private set; }
        public string? LastSubmittedPin { get; private set; }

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

        public void EmitNearby(DiscoveredNearbyDevice device) =>
            NearbyDeviceDiscovered?.Invoke(this, device);

        public void EmitUpdated(DiscoveredNearbyDevice device) =>
            NearbyDeviceUpdated?.Invoke(this, device);

        public async Task<PairingOutcome> PairDeviceAsync(
            string deviceId,
            Func<PairingPromptRequest, Task<PairingPromptResponse>> promptCallback,
            PairingOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            await StopNearbyScanAsync(cancellationToken);
            var effective = options ?? new PairingOptions();

            if (CeremonyToSimulate == PairingCeremonyKind.ConfirmOnly)
            {
                NearbyDeviceRemoved?.Invoke(this, deviceId);
                return new PairingOutcome
                {
                    DeviceId = deviceId,
                    Status = PairingResultStatus.Paired,
                    Message = "Paired via ConfirmOnly."
                };
            }

            if (CeremonyToSimulate == PairingCeremonyKind.ProvidePin && effective.AutoTryDefaultPin0000)
            {
                TriedPins.Add(effective.DefaultPin);
                if (effective.DefaultPin == RequiredLegacyPin)
                {
                    NearbyDeviceRemoved?.Invoke(this, deviceId);
                    return new PairingOutcome
                    {
                        DeviceId = deviceId,
                        Status = PairingResultStatus.Paired,
                        Message = $"Paired with default PIN {effective.DefaultPin}."
                    };
                }
            }

            PromptCallCount++;
            var response = await promptCallback(new PairingPromptRequest
            {
                DeviceId = deviceId,
                DeviceName = "Test Device",
                CeremonyKind = CeremonyToSimulate,
                Pin = CeremonyToSimulate is PairingCeremonyKind.ConfirmPinMatch or PairingCeremonyKind.DisplayPin ? SimulatedPin : null,
                Message = "Interactive test ceremony"
            });

            if (!response.Accepted)
            {
                return new PairingOutcome
                {
                    DeviceId = deviceId,
                    Status = PairingResultStatus.RejectedByHandler,
                    Message = "Cancelled by user."
                };
            }

            if (CeremonyToSimulate == PairingCeremonyKind.ProvidePin)
            {
                LastSubmittedPin = response.EnteredPin;
                if (!string.IsNullOrEmpty(response.EnteredPin))
                {
                    TriedPins.Add(response.EnteredPin);
                }

                if (response.EnteredPin != RequiredLegacyPin)
                {
                    return new PairingOutcome
                    {
                        DeviceId = deviceId,
                        Status = PairingResultStatus.AuthenticationFailure,
                        Message = "Incorrect PIN."
                    };
                }
            }

            NearbyDeviceRemoved?.Invoke(this, deviceId);
            return new PairingOutcome
            {
                DeviceId = deviceId,
                Status = PairingResultStatus.Paired,
                Message = "Paired successfully."
            };
        }

        public Task<UnpairOutcome> UnpairDeviceAsync(
            string deviceId,
            ulong rawBluetoothAddress = 0,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new UnpairOutcome
            {
                DeviceId = deviceId,
                IsSuccess = true,
                WindowsUnpaired = true,
                Message = "Unpaired."
            });

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void DiscoveredNearbyDevice_DistinguishesNamedFromUnnamedBeacons()
    {
        var named = new DiscoveredNearbyDevice
        {
            DeviceId = "bt-1",
            Name = "Sony WH-1000XM5",
            BluetoothAddress = "AA:BB:CC:DD:EE:01"
        };
        var unnamedEmpty = new DiscoveredNearbyDevice
        {
            DeviceId = "ble-2",
            Name = "",
            BluetoothAddress = "AA:BB:CC:DD:EE:02"
        };
        var unnamedMac = new DiscoveredNearbyDevice
        {
            DeviceId = "ble-3",
            Name = "AA:BB:CC:DD:EE:03",
            BluetoothAddress = "AA:BB:CC:DD:EE:03"
        };

        Assert.True(named.HasFriendlyName);
        Assert.Equal("Sony WH-1000XM5", named.DisplayName);

        Assert.False(unnamedEmpty.HasFriendlyName);
        Assert.Equal("Unnamed Device (AA:BB:CC:DD:EE:02)", unnamedEmpty.DisplayName);

        Assert.False(unnamedMac.HasFriendlyName);
    }

    [Fact]
    public async Task NearbyScanAndPairing_ConfirmPinMatch_AcceptsAndRejectsProperly()
    {
        await using var svc = new MockBluetoothPairingService
        {
            CeremonyToSimulate = PairingCeremonyKind.ConfirmPinMatch,
            SimulatedPin = "739204"
        };

        var discovered = new List<DiscoveredNearbyDevice>();
        var removed = new List<string>();
        svc.NearbyDeviceDiscovered += (_, d) => discovered.Add(d);
        svc.NearbyDeviceRemoved += (_, id) => removed.Add(id);

        await svc.StartNearbyScanAsync();
        Assert.True(svc.IsScanning);

        svc.EmitNearby(new DiscoveredNearbyDevice
        {
            DeviceId = "bt-phone",
            Name = "Pixel Phone",
            DeviceType = BluetoothProtocolType.Classic,
            BluetoothAddress = "11:22:33:44:55:66"
        });
        Assert.Single(discovered);

        // User rejects mismatched PIN
        var rejected = await svc.PairDeviceAsync("bt-phone", req =>
        {
            Assert.Equal("739204", req.Pin);
            return Task.FromResult(new PairingPromptResponse(Accepted: false));
        });
        Assert.False(rejected.IsSuccess);
        Assert.Equal(PairingResultStatus.RejectedByHandler, rejected.Status);
        Assert.False(svc.IsScanning); // Scan stopped automatically during pairing

        // User confirms matching PIN
        var accepted = await svc.PairDeviceAsync("bt-phone", req =>
            Task.FromResult(new PairingPromptResponse(Accepted: true)));
        Assert.True(accepted.IsSuccess);
        Assert.Equal(PairingResultStatus.Paired, accepted.Status);
        Assert.Contains("bt-phone", removed);
    }

    [Fact]
    public async Task Pairing_ProvidePin_AutoTries0000First_AndFallsBackToPromptWhenRejected()
    {
        await using var svc = new MockBluetoothPairingService
        {
            CeremonyToSimulate = PairingCeremonyKind.ProvidePin,
            RequiredLegacyPin = "0000"
        };

        // 1. Auto-try 0000 succeeds without prompting user
        var autoResult = await svc.PairDeviceAsync(
            "bt-controller-0000",
            _ => throw new InvalidOperationException("Should not prompt when 0000 succeeds."),
            new PairingOptions { AutoTryDefaultPin0000 = true });

        Assert.True(autoResult.IsSuccess);
        Assert.Equal(0, svc.PromptCallCount);
        Assert.Equal(["0000"], svc.TriedPins);

        // 2. Controller expects 1234 -> tries 0000 first, then prompts user and succeeds with 1234
        svc.RequiredLegacyPin = "1234";
        svc.TriedPins.Clear();
        var fallbackResult = await svc.PairDeviceAsync(
            "bt-controller-1234",
            _ => Task.FromResult(new PairingPromptResponse(Accepted: true, EnteredPin: "1234")),
            new PairingOptions { AutoTryDefaultPin0000 = true });

        Assert.True(fallbackResult.IsSuccess);
        Assert.Equal(1, svc.PromptCallCount);
        Assert.Equal(["0000", "1234"], svc.TriedPins);

        // 3. Auto-try 0000 DISABLED -> prompts immediately without trying 0000
        svc.TriedPins.Clear();
        var manualResult = await svc.PairDeviceAsync(
            "bt-controller-manual",
            _ => Task.FromResult(new PairingPromptResponse(Accepted: true, EnteredPin: "1234")),
            new PairingOptions { AutoTryDefaultPin0000 = false });

        Assert.True(manualResult.IsSuccess);
        Assert.Equal(2, svc.PromptCallCount);
        Assert.Equal(["1234"], svc.TriedPins);
    }
}
