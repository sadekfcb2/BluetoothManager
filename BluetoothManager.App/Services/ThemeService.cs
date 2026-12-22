using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using BluetoothManager.Core.Enums;

namespace BluetoothManager.App.Services;

public sealed class ThemeService
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public AppTheme CurrentTheme { get; private set; } = AppTheme.Dark;

    public void ApplyTheme(AppTheme theme)
    {
        CurrentTheme = theme;
        var app = System.Windows.Application.Current;
        if (app is null)
        {
            return;
        }

        var targetUri = theme == AppTheme.Light
            ? new Uri("Resources/Themes/LightTheme.xaml", UriKind.Relative)
            : new Uri("Resources/Themes/DarkTheme.xaml", UriKind.Relative);

        var dictionaries = app.Resources.MergedDictionaries;
        var existingTheme = dictionaries.FirstOrDefault(d =>
            d.Source is not null && d.Source.OriginalString.Contains("Resources/Themes/", StringComparison.OrdinalIgnoreCase));

        var newDict = new ResourceDictionary { Source = targetUri };
        if (existingTheme is not null)
        {
            var idx = dictionaries.IndexOf(existingTheme);
            dictionaries[idx] = newDict;
        }
        else
        {
            dictionaries.Insert(0, newDict);
        }

        foreach (Window win in app.Windows)
        {
            ApplyWindowTitleBarTheme(win, theme);
        }
    }

    public void ApplyWindowTitleBarTheme(Window window, AppTheme? themeOverride = null)
    {
        try
        {
            var helper = new WindowInteropHelper(window);
            if (helper.Handle == IntPtr.Zero)
            {
                return;
            }

            var useDark = (themeOverride ?? CurrentTheme) == AppTheme.Dark ? 1 : 0;
            _ = DwmSetWindowAttribute(helper.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int));
        }
        catch
        {
            // Older Windows 10 builds may not support DWMWA_USE_IMMERSIVE_DARK_MODE
        }
    }
}
