using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Events;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using Microsoft.Extensions.Logging;

namespace BluetoothManager.Services;

/// <summary>
/// Manages local Bluetooth adapter monitoring, external state change tracking, and radio toggle requests.
/// </summary>
public sealed class BluetoothRadioService : IBluetoothRadioService
{
    private readonly IBluetoothRadioController _controller;
    private readonly IConnectionHistoryRepository _historyRepository;
    private readonly IClock _clock;
    private readonly ILogger<BluetoothRadioService> _logger;
    private bool _started;
    private bool _disposed;

    public event EventHandler<RadioStateChangedEventArgs>? RadioStateChanged;

    public RadioStatusInfo CurrentStatus { get; private set; } = new()
    {
        State = BluetoothRadioState.Unknown,
        AdapterName = "Initializing..."
    };

    public BluetoothRadioService(
        IBluetoothRadioController controller,
        IConnectionHistoryRepository historyRepository,
        IClock clock,
        ILogger<BluetoothRadioService> logger)
    {
        _controller = controller;
        _historyRepository = historyRepository;
        _clock = clock;
        _logger = logger;
    }

    public async Task<RadioStatusInfo> StartAsync(CancellationToken cancellationToken = default)
    {
        if (!_started)
        {
            _controller.RadioStateChanged += OnControllerRadioStateChanged;
            _started = true;
        }

        CurrentStatus = await _controller.InitializeAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation(
            "Bluetooth radio initialized: Adapter='{Adapter}', State={State}, Available={Available}.",
            CurrentStatus.AdapterName,
            CurrentStatus.State,
            CurrentStatus.IsAdapterAvailable);
        return CurrentStatus;
    }

    public async Task<RadioStatusInfo> RefreshAsync(CancellationToken cancellationToken = default)
    {
        CurrentStatus = await _controller.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        return CurrentStatus;
    }

    public async Task<(bool Success, string Message)> SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        var (success, status, message) = await _controller.SetRadioEnabledAsync(enabled, cancellationToken).ConfigureAwait(false);
        CurrentStatus = status;
        return (success, message);
    }

    private void OnControllerRadioStateChanged(object? sender, RadioStateChangedEventArgs e)
    {
        CurrentStatus = e.CurrentStatus;
        RadioStateChanged?.Invoke(this, e);

        _ = Task.Run(async () =>
        {
            try
            {
                await _historyRepository.AddAsync(new ConnectionHistoryEntry
                {
                    DeviceId = "SYSTEM_RADIO",
                    DeviceDisplayName = e.CurrentStatus.AdapterName,
                    Timestamp = _clock.UtcNow,
                    EventType = ConnectionEventType.RadioStateChanged,
                    Result = e.CurrentStatus.State.ToString(),
                    ErrorMessage = e.CurrentStatus.StatusMessage
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to persist radio state change history.");
            }
        });
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        if (_started)
        {
            _controller.RadioStateChanged -= OnControllerRadioStateChanged;
            _started = false;
        }

        return ValueTask.CompletedTask;
    }
}
