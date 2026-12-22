using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace BluetoothManager.Infrastructure.Bluetooth;

/// <summary>
/// Disconnects Bluetooth Classic devices using the documented Windows Bluetooth stack IOCTL
/// IOCTL_BTH_DISCONNECT_DEVICE (Windows SDK shared/bthioctl.h) via BluetoothFindFirstRadio (um/bluetoothapis.h).
/// Never modifies pairing records or Windows registry keys.
/// </summary>
public static class Win32BluetoothDisconnectHelper
{
    // Verified from Windows SDK 10.0.26100.0:
    // FILE_DEVICE_BLUETOOTH = 0x41, BTH_IOCTL_BASE = 0, Function = 0x03, METHOD_BUFFERED = 0, FILE_ANY_ACCESS = 0
    // CTL_CODE(0x41, 0x03, 0, 0) = (0x41 << 16) | (0x03 << 2) = 0x0041000C
    private const uint IOCTL_BTH_DISCONNECT_DEVICE = 0x0041000C;

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_FIND_RADIO_PARAMS
    {
        public uint dwSize;
    }

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstRadio(
        ref BLUETOOTH_FIND_RADIO_PARAMS pbtfrp,
        out IntPtr phRadio);

    [DllImport("bthprops.cpl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindNextRadio(
        IntPtr hFind,
        out IntPtr phRadio);

    [DllImport("bthprops.cpl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindRadioClose(IntPtr hFind);

    // Verified from Windows SDK 10.0.26100.0 um/bluetoothapis.h:592
    // DWORD WINAPI BluetoothRemoveDevice(_In_ const BLUETOOTH_ADDRESS * pAddress);
    [DllImport("bthprops.cpl")]
    private static extern uint BluetoothRemoveDevice(ref ulong pAddress);

    private const uint ERROR_SUCCESS = 0;
    private const uint ERROR_NOT_FOUND = 1168;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        IntPtr hDevice,
        uint dwIoControlCode,
        ref ulong lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>
    /// Issues documented IOCTL_BTH_DISCONNECT_DEVICE to active local Bluetooth radio(s) for the given 48-bit address.
    /// Callers MUST independently verify that the device transitions to Disconnected.
    /// </summary>
    public static (bool CommandAccepted, string DiagnosticMessage) TryDisconnectClassicDevice(
        ulong bluetoothAddress,
        ILogger? logger = null)
    {
        if (bluetoothAddress == 0)
        {
            return (false, "Device Bluetooth address is unavailable.");
        }

        var findParams = new BLUETOOTH_FIND_RADIO_PARAMS
        {
            dwSize = (uint)Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>()
        };

        var hFind = BluetoothFindFirstRadio(ref findParams, out var hRadio);
        if (hFind == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            return (false, $"No active local Bluetooth radio handle found (Win32 error {err}).");
        }

        bool anySucceeded = false;
        int lastError = 0;

        try
        {
            while (hRadio != IntPtr.Zero)
            {
                try
                {
                    ulong addr = bluetoothAddress;
                    var ok = DeviceIoControl(
                        hRadio,
                        IOCTL_BTH_DISCONNECT_DEVICE,
                        ref addr,
                        sizeof(ulong),
                        IntPtr.Zero,
                        0,
                        out _,
                        IntPtr.Zero);

                    if (ok)
                    {
                        anySucceeded = true;
                        logger?.LogInformation(
                            "IOCTL_BTH_DISCONNECT_DEVICE succeeded for {Address}.",
                            BluetoothDeviceClassifier.FormatBluetoothAddress(bluetoothAddress));
                        break;
                    }

                    lastError = Marshal.GetLastWin32Error();
                }
                finally
                {
                    CloseHandle(hRadio);
                }

                if (!BluetoothFindNextRadio(hFind, out hRadio))
                {
                    hRadio = IntPtr.Zero;
                }
            }
        }
        finally
        {
            BluetoothFindRadioClose(hFind);
        }

        if (anySucceeded)
        {
            return (true, "IOCTL_BTH_DISCONNECT_DEVICE accepted by Windows Bluetooth radio driver.");
        }

        return (false, $"IOCTL_BTH_DISCONNECT_DEVICE did not succeed (Win32 error {lastError}).");
    }

    /// <summary>
    /// Explicitly removes a paired Bluetooth Classic device using documented Win32 BluetoothRemoveDevice (bluetoothapis.h).
    /// Only invoked after explicit user confirmation.
    /// </summary>
    public static (bool RemovedOrNotFound, bool WasRemovedFromWindows, string DiagnosticMessage) TryRemoveClassicPairing(
        ulong bluetoothAddress,
        ILogger? logger = null)
    {
        if (bluetoothAddress == 0)
        {
            return (false, false, "Device Bluetooth address is unavailable.");
        }

        ulong addr = bluetoothAddress;
        var result = BluetoothRemoveDevice(ref addr);
        if (result == ERROR_SUCCESS)
        {
            logger?.LogInformation(
                "BluetoothRemoveDevice removed Windows pairing for {Address}.",
                BluetoothDeviceClassifier.FormatBluetoothAddress(bluetoothAddress));
            return (true, true, "Device unpaired from Windows via BluetoothRemoveDevice.");
        }

        if (result == ERROR_NOT_FOUND)
        {
            return (true, false, "Device pairing was already absent from Windows Bluetooth stack.");
        }

        return (false, false, $"BluetoothRemoveDevice failed (Win32 error {result}).");
    }
}
