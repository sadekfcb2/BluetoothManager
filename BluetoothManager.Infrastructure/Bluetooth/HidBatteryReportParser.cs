using System.Globalization;
using System.Text.RegularExpressions;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Models;

namespace BluetoothManager.Infrastructure.Bluetooth;

/// <summary>
/// Pure, deterministic parser for standard Bluetooth HID gamepad battery reports
/// (Sony DualShock 4, Sony DualSense, and Nintendo Switch Pro Controller / Joy-Con).
/// Never fabricates values for unsupported report IDs or malformed buffers.
/// </summary>
public static partial class HidBatteryReportParser
{
    public const ushort SonyVendorId = 0x054C;
    public const ushort DualShock4V1Pid = 0x05C4;
    public const ushort DualShock4V2Pid = 0x09CC;
    public const ushort DualShock4DonglePid = 0x0BA0;
    public const ushort DualSensePid = 0x0CE6;
    public const ushort DualSenseEdgePid = 0x0DF2;

    public const ushort NintendoVendorId = 0x057E;
    public const ushort JoyConLPid = 0x2006;
    public const ushort JoyConRPid = 0x2007;
    public const ushort SwitchProPid = 0x2009;

    // Matches both Bluetooth PnP HID ("VID&0002054C_PID&09CC") and standard HID ("VID_054C&PID_09CC")
    [GeneratedRegex(@"VID(?:&[0-9A-Fa-f]{4}|_)(?<vid>[0-9A-Fa-f]{4})[_&]PID[&_](?<pid>[0-9A-Fa-f]{4})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VidPidRegex();

    public static bool TryExtractVidPid(string? deviceInstanceOrInterfaceId, out ushort vid, out ushort pid)
    {
        vid = 0;
        pid = 0;
        if (string.IsNullOrWhiteSpace(deviceInstanceOrInterfaceId))
        {
            return false;
        }

        var match = VidPidRegex().Match(deviceInstanceOrInterfaceId);
        if (!match.Success)
        {
            return false;
        }

        return ushort.TryParse(match.Groups["vid"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out vid)
               && ushort.TryParse(match.Groups["pid"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out pid);
    }

    public static bool IsSupportedGamepad(ushort vid, ushort pid) =>
        IsDualShock4(vid, pid) || IsDualSense(vid, pid) || IsNintendoSwitchController(vid, pid);

    public static bool IsDualShock4(ushort vid, ushort pid) =>
        vid == SonyVendorId && pid is DualShock4V1Pid or DualShock4V2Pid or DualShock4DonglePid;

    public static bool IsDualSense(ushort vid, ushort pid) =>
        vid == SonyVendorId && pid is DualSensePid or DualSenseEdgePid;

    public static bool IsNintendoSwitchController(ushort vid, ushort pid) =>
        vid == NintendoVendorId && pid is SwitchProPid or JoyConLPid or JoyConRPid;

    /// <summary>
    /// Attempts to parse a verified battery reading from a raw HID input report buffer.
    /// Returns null if the report does not contain a battery status field (e.g. DS4 short BT report 0x01 or Switch simple report 0x3F).
    /// </summary>
    public static BatteryReading? TryParseGamepadBattery(
        ushort vid,
        ushort pid,
        ReadOnlySpan<byte> report,
        DateTimeOffset measuredAt)
    {
        if (report.IsEmpty)
        {
            return null;
        }

        var reportId = report[0];

        if (IsDualShock4(vid, pid))
        {
            // Full Bluetooth DualShock 4 input report (0x11, typically 78 bytes): byte 32 holds battery nibble + cable flag.
            // USB DualShock 4 input report (0x01, 64 bytes): byte 30 holds battery nibble + cable flag.
            // Bluetooth short report (0x01, 10 bytes) has NO battery byte and is intentionally ignored.
            int statusIndex = reportId switch
            {
                0x11 when report.Length >= 33 => 32,
                0x01 when report.Length >= 31 => 30,
                _ => -1
            };

            if (statusIndex < 0)
            {
                return null;
            }

            var status = report[statusIndex];
            var cableConnected = (status & 0x10) != 0;
            var rawLevel = status & 0x0F;

            int percent;
            bool isCharging;
            if (cableConnected)
            {
                isCharging = rawLevel < 11;
                percent = rawLevel >= 11 ? 100 : Math.Clamp(rawLevel * 10, 0, 100);
            }
            else
            {
                isCharging = false;
                percent = rawLevel >= 10 ? 100 : Math.Clamp(rawLevel * 10 + 5, 5, 100);
            }

            return new BatteryReading
            {
                Percentage = percent,
                IsCharging = isCharging,
                Source = BatteryReadingSource.HidGamepadReport,
                MeasuredAt = measuredAt,
                Details = "DualShock 4 HID Report"
            };
        }

        if (IsDualSense(vid, pid))
        {
            // Bluetooth DualSense full input report (0x31, 78 bytes): byte 54 holds battery status.
            // USB DualSense input report (0x01, 64 bytes): byte 53 holds battery status.
            int statusIndex = reportId switch
            {
                0x31 when report.Length >= 55 => 54,
                0x01 when report.Length >= 54 => 53,
                _ => -1
            };

            if (statusIndex < 0)
            {
                return null;
            }

            var status = report[statusIndex];
            var rawLevel = status & 0x0F;
            var chargeState = (status >> 4) & 0x0F;

            // chargeState: 0 = discharging, 1 = charging, 2 = full
            if (chargeState > 2)
            {
                return null;
            }

            var isCharging = chargeState == 1;
            var percent = chargeState == 2
                ? 100
                : rawLevel >= 10 ? 100 : Math.Clamp(rawLevel * 10 + 5, 5, 100);

            return new BatteryReading
            {
                Percentage = percent,
                IsCharging = isCharging,
                Source = BatteryReadingSource.HidGamepadReport,
                MeasuredAt = measuredAt,
                Details = "DualSense HID Report"
            };
        }

        if (IsNintendoSwitchController(vid, pid))
        {
            // Standard full input report (0x30) and subcommand reply (0x21) expose battery in upper nibble of byte 2.
            // Simple HID report (0x3F) does NOT include battery telemetry and is intentionally ignored.
            if ((reportId == 0x30 || reportId == 0x21) && report.Length >= 3)
            {
                var batteryByte = report[2];
                var isCharging = (batteryByte & 0x10) != 0;
                var levelBits = (batteryByte >> 5) & 0x07;

                var percent = levelBits switch
                {
                    >= 4 => 100,
                    3 => 75,
                    2 => 50,
                    1 => 25,
                    _ => 5
                };

                return new BatteryReading
                {
                    Percentage = percent,
                    IsCharging = isCharging,
                    Source = BatteryReadingSource.HidGamepadReport,
                    MeasuredAt = measuredAt,
                    Details = "Switch Pro / Joy-Con HID Report"
                };
            }
        }

        return null;
    }
}
