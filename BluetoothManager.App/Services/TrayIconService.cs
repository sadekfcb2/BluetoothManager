using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Forms;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using Microsoft.Extensions.Logging;

namespace BluetoothManager.App.Services;

/// <summary>
/// Full Windows System Tray integration (NotifyIcon) with dynamic context menu and balloon notifications.
/// </summary>
public sealed class TrayIconService : INotificationPresenter, IDisposable
{
    private readonly ILogger<TrayIconService> _logger;
    private NotifyIcon? _notifyIcon;
    private ToolStripMenuItem? _btStatusItem;
    private ToolStripMenuItem? _autoReconnectItem;
    private ToolStripMenuItem? _connectedDevicesMenu;
    private Icon? _loadedIcon;
    private bool _disposed;

    public event Action? OpenRequested;
    public event Action? ToggleAutoReconnectRequested;
    public event Action? ReconnectNowRequested;
    public event Action? ExitRequested;

    public TrayIconService(ILogger<TrayIconService> logger)
    {
        _logger = logger;
    }

    public void Initialize()
    {
        if (_notifyIcon is not null)
        {
            return;
        }

        _loadedIcon = LoadAppIcon();

        var menu = new ContextMenuStrip();

        var openItem = new ToolStripMenuItem("Open Bluetooth Manager")
        {
            Font = new Font(menu.Font, System.Drawing.FontStyle.Bold)
        };
        openItem.Click += (_, _) => OpenRequested?.Invoke();
        menu.Items.Add(openItem);

        menu.Items.Add(new ToolStripSeparator());

        _btStatusItem = new ToolStripMenuItem("Bluetooth: Checking...") { Enabled = false };
        menu.Items.Add(_btStatusItem);

        _autoReconnectItem = new ToolStripMenuItem("Auto-Reconnect: Enabled");
        _autoReconnectItem.Click += (_, _) => ToggleAutoReconnectRequested?.Invoke();
        menu.Items.Add(_autoReconnectItem);

        var reconnectNowItem = new ToolStripMenuItem("Check & Reconnect Now");
        reconnectNowItem.Click += (_, _) => ReconnectNowRequested?.Invoke();
        menu.Items.Add(reconnectNowItem);

        menu.Items.Add(new ToolStripSeparator());

        _connectedDevicesMenu = new ToolStripMenuItem("Connected Devices (0)");
        _connectedDevicesMenu.DropDownItems.Add(new ToolStripMenuItem("No devices connected") { Enabled = false });
        menu.Items.Add(_connectedDevicesMenu);

        menu.Items.Add(new ToolStripSeparator());

        var exitItem = new ToolStripMenuItem("Exit Bluetooth Manager");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();
        menu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _loadedIcon ?? SystemIcons.Application,
            Text = "Bluetooth Manager",
            Visible = true,
            ContextMenuStrip = menu
        };

        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke();
        _logger.LogDebug("System tray icon initialized.");
    }

    public void UpdateStatus(RadioStatusInfo radioStatus, bool autoReconnectEnabled, IReadOnlyList<BluetoothDeviceInfo> devices)
    {
        var app = System.Windows.Application.Current;
        if (app is null || _disposed || _notifyIcon is null)
        {
            return;
        }

        app.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed || _notifyIcon is null) return;

            var connected = devices.Where(d => d.ConnectionState == ConnectionState.Connected).ToList();

            var radioText = radioStatus.State switch
            {
                BluetoothRadioState.On => "On",
                BluetoothRadioState.Off => "Off",
                BluetoothRadioState.Disabled => "Disabled",
                BluetoothRadioState.NotPresent => "No Adapter",
                _ => "Unknown"
            };

            if (_btStatusItem is not null)
            {
                _btStatusItem.Text = $"Bluetooth: {radioText}";
            }

            if (_autoReconnectItem is not null)
            {
                _autoReconnectItem.Text = autoReconnectEnabled
                    ? "Auto-Reconnect: Enabled (Click to Pause)"
                    : "Auto-Reconnect: Paused (Click to Enable)";
                _autoReconnectItem.Checked = autoReconnectEnabled;
            }

            if (_connectedDevicesMenu is not null)
            {
                _connectedDevicesMenu.Text = $"Connected Devices ({connected.Count})";
                _connectedDevicesMenu.DropDownItems.Clear();

                if (connected.Count == 0)
                {
                    _connectedDevicesMenu.DropDownItems.Add(new ToolStripMenuItem("No devices connected") { Enabled = false });
                }
                else
                {
                    foreach (var d in connected)
                    {
                        var label = $"{d.EffectiveDisplayName} ({d.Category})";
                        var item = new ToolStripMenuItem(label) { Enabled = false };
                        _connectedDevicesMenu.DropDownItems.Add(item);
                    }
                }
            }

            var tooltip = $"Bluetooth Manager — BT {radioText} | {connected.Count} connected";
            _notifyIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
        });
    }

    public void ShowNotification(string title, string message, bool isError = false)
    {
        var app = System.Windows.Application.Current;
        if (app is null || _disposed || _notifyIcon is null)
        {
            return;
        }

        app.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed || _notifyIcon is null) return;
            try
            {
                _notifyIcon.ShowBalloonTip(
                    3500,
                    title,
                    message,
                    isError ? ToolTipIcon.Warning : ToolTipIcon.Info);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Tray notification display error.");
            }
        });
    }

    private static Icon? LoadAppIcon()
    {
        try
        {
            var resourceInfo = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app-icon.ico"));
            if (resourceInfo?.Stream is not null)
            {
                using var stream = resourceInfo.Stream;
                return new Icon(stream);
            }
        }
        catch
        {
            // Fallback to file next to exe
        }

        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "app-icon.ico");
            if (File.Exists(path))
            {
                return new Icon(path);
            }
        }
        catch
        {
            // Fallback to default icon
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_notifyIcon is not null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }

        _loadedIcon?.Dispose();
        _loadedIcon = null;
    }
}
