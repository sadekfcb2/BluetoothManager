using BluetoothManager.Core.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace BluetoothManager.Infrastructure.Bluetooth;

/// <summary>
/// Manages standard per-user Windows login startup registration under HKCU Run.
/// Does not touch system-wide or Bluetooth registry keys.
/// </summary>
public sealed class WindowsStartupRegistrationService(ILogger<WindowsStartupRegistrationService> logger)
    : IStartupRegistrationService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "BluetoothManager";

    public bool IsRegisteredForStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var existing = key?.GetValue(ValueName) as string;
            return !string.IsNullOrWhiteSpace(existing);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to query Windows startup registration.");
            return false;
        }
    }

    public bool SetStartWithWindows(bool enabled, string? executablePath = null)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);

            if (key is null)
            {
                return false;
            }

            if (enabled)
            {
                var exe = executablePath ?? Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exe))
                {
                    logger.LogWarning("Cannot register startup because executable path could not be resolved.");
                    return false;
                }

                key.SetValue(ValueName, $"\"{exe}\" --minimized", RegistryValueKind.String);
                logger.LogInformation("Registered application for Windows startup: {Executable}", exe);
            }
            else
            {
                if (key.GetValue(ValueName) is not null)
                {
                    key.DeleteValue(ValueName, throwOnMissingValue: false);
                    logger.LogInformation("Removed application from Windows startup.");
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to update Windows startup registration (Enabled={Enabled}).", enabled);
            return false;
        }
    }
}
