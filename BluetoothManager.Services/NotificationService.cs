using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using Microsoft.Extensions.Logging;

namespace BluetoothManager.Services;

/// <summary>
/// Filters and dispatches user desktop notifications according to application preferences.
/// </summary>
public sealed class NotificationService(
    IAppSettingsService settingsService,
    INotificationPresenter presenter,
    ILogger<NotificationService> logger) : INotificationService
{
    public void NotifyConnected(BluetoothDeviceInfo device)
    {
        var s = settingsService.Current;
        if (!s.EnableNotifications || !s.NotifyOnConnected)
        {
            return;
        }

        TryShow("Bluetooth Connected", $"{device.EffectiveDisplayName} is now connected.", isError: false);
    }

    public void NotifyDisconnected(BluetoothDeviceInfo device, bool unexpected)
    {
        var s = settingsService.Current;
        if (!s.EnableNotifications || !s.NotifyOnDisconnected)
        {
            return;
        }

        var message = unexpected
            ? $"{device.EffectiveDisplayName} disconnected unexpectedly."
            : $"{device.EffectiveDisplayName} was disconnected.";

        TryShow("Bluetooth Disconnected", message, isError: false);
    }

    public void NotifyConnectionFailed(BluetoothDeviceInfo device, string reason)
    {
        var s = settingsService.Current;
        if (!s.EnableNotifications || !s.NotifyOnFailed)
        {
            return;
        }

        TryShow("Reconnection Failed", $"{device.EffectiveDisplayName}: {reason}", isError: true);
    }

    public void NotifyInfo(string title, string message)
    {
        if (!settingsService.Current.EnableNotifications)
        {
            return;
        }

        TryShow(title, message, isError: false);
    }

    private void TryShow(string title, string message, bool isError)
    {
        try
        {
            presenter.ShowNotification(title, message, isError);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Notification presenter error.");
        }
    }
}
