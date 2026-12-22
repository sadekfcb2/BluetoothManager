using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Events;
using BluetoothManager.Core.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace BluetoothManager.Infrastructure.Bluetooth;

/// <summary>
/// Monitors Windows sleep, resume, and shutdown power events.
/// Properly unsubscribes from static SystemEvents on disposal to prevent memory leaks.
/// </summary>
public sealed class WindowsSystemPowerMonitor(ILogger<WindowsSystemPowerMonitor> logger) : ISystemPowerMonitor
{
    private int _started;
    private int _disposed;

    public event EventHandler<SystemPowerEventArgs>? PowerModeChanged;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;
        SystemEvents.SessionEnding += OnSessionEnding;
        logger.LogDebug("Windows system power monitoring started.");
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _started, 0) == 0)
        {
            return;
        }

        SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged;
        SystemEvents.SessionEnding -= OnSessionEnding;
        logger.LogDebug("Windows system power monitoring stopped.");
    }

    private void OnSystemPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        switch (e.Mode)
        {
            case PowerModes.Suspend:
                logger.LogInformation("Windows entering sleep/suspend mode.");
                PowerModeChanged?.Invoke(this, new SystemPowerEventArgs(SystemPowerMode.Suspend));
                break;

            case PowerModes.Resume:
                logger.LogInformation("Windows resumed from sleep/suspend.");
                PowerModeChanged?.Invoke(this, new SystemPowerEventArgs(SystemPowerMode.Resume));
                break;
        }
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        logger.LogInformation("Windows session ending ({Reason}).", e.Reason);
        PowerModeChanged?.Invoke(this, new SystemPowerEventArgs(SystemPowerMode.Shutdown));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
    }
}
