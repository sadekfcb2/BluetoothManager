using System.ComponentModel;
using System.Windows;
using BluetoothManager.App.Services;
using BluetoothManager.App.ViewModels;
using BluetoothManager.Core.Interfaces;

namespace BluetoothManager.App.Views;

public partial class MainWindow : Window
{
    private readonly ThemeService _themeService;
    private readonly IAppSettingsService _settingsService;
    private readonly Func<bool> _isExplicitExit;

    public MainWindow(
        MainWindowViewModel viewModel,
        ThemeService themeService,
        IAppSettingsService settingsService,
        Func<bool> isExplicitExit)
    {
        InitializeComponent();
        DataContext = viewModel;
        _themeService = themeService;
        _settingsService = settingsService;
        _isExplicitExit = isExplicitExit;

        SourceInitialized += (_, _) => _themeService.ApplyWindowTitleBarTheme(this);
        StateChanged += OnWindowStateChanged;
        Closing += OnWindowClosing;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && _settingsService.Current.MinimizeToTray)
        {
            Hide();
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_isExplicitExit())
        {
            return;
        }

        if (_settingsService.Current.RunInBackground)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        // User disabled RunInBackground -> perform clean shutdown
        e.Cancel = true;
        if (System.Windows.Application.Current is App app)
        {
            _ = app.ExitApplicationAsync();
        }
    }
}
