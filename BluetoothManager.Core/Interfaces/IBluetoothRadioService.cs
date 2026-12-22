using BluetoothManager.Core.Events;
using BluetoothManager.Core.Models;

namespace BluetoothManager.Core.Interfaces;

/// <summary>
/// Low-level abstraction over Windows.Devices.Radios and BluetoothAdapter.
/// </summary>
public interface IBluetoothRadioController : IAsyncDisposable
{
    event EventHandler<RadioStateChangedEventArgs>? RadioStateChanged;

    Task<RadioStatusInfo> InitializeAsync(CancellationToken cancellationToken = default);
    Task<RadioStatusInfo> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<(bool Success, RadioStatusInfo Status, string Message)> SetRadioEnabledAsync(
        bool enabled,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Application service managing Bluetooth adapter monitoring and external state changes.
/// </summary>
public interface IBluetoothRadioService : IAsyncDisposable
{
    event EventHandler<RadioStateChangedEventArgs>? RadioStateChanged;

    RadioStatusInfo CurrentStatus { get; }

    Task<RadioStatusInfo> StartAsync(CancellationToken cancellationToken = default);
    Task<RadioStatusInfo> RefreshAsync(CancellationToken cancellationToken = default);
    Task<(bool Success, string Message)> SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default);
}
