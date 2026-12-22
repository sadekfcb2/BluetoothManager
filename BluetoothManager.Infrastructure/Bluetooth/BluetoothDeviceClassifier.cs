using System.Globalization;
using BluetoothManager.Core.Enums;
using Windows.Devices.Bluetooth;

namespace BluetoothManager.Infrastructure.Bluetooth;

/// <summary>
/// Maps Bluetooth Class of Device, BLE Appearance, Windows AEP categories,
/// and Core Audio metadata into strongly typed device categories and formatted addresses.
/// </summary>
public static class BluetoothDeviceClassifier
{
    public static string FormatBluetoothAddress(ulong address)
    {
        if (address == 0)
        {
            return string.Empty;
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:X2}:{1:X2}:{2:X2}:{3:X2}:{4:X2}:{5:X2}",
            (address >> 40) & 0xFF,
            (address >> 32) & 0xFF,
            (address >> 24) & 0xFF,
            (address >> 16) & 0xFF,
            (address >> 8) & 0xFF,
            address & 0xFF);
    }

    public static ulong ParseBluetoothAddress(string? addressText)
    {
        if (string.IsNullOrWhiteSpace(addressText))
        {
            return 0;
        }

        var cleaned = addressText
            .Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Trim();

        if (cleaned.Length == 12 &&
            ulong.TryParse(cleaned, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return 0;
    }

    public static BluetoothDeviceCategory ClassifyClassic(
        BluetoothClassOfDevice? classOfDevice,
        bool hasAudioEndpoint,
        string? aepCategory,
        string? deviceName)
    {
        if (classOfDevice is not null)
        {
            switch (classOfDevice.MajorClass)
            {
                case BluetoothMajorClass.AudioVideo:
                    return classOfDevice.MinorClass switch
                    {
                        BluetoothMinorClass.AudioVideoHeadphones => BluetoothDeviceCategory.Headphones,
                        BluetoothMinorClass.AudioVideoWearableHeadset or
                        BluetoothMinorClass.AudioVideoHandsFree => BluetoothDeviceCategory.Headset,
                        BluetoothMinorClass.AudioVideoLoudspeaker or
                        BluetoothMinorClass.AudioVideoPortableAudio or
                        BluetoothMinorClass.AudioVideoHifiAudioDevice or
                        BluetoothMinorClass.AudioVideoCarAudio => BluetoothDeviceCategory.Speaker,
                        _ => BluetoothDeviceCategory.AudioOther
                    };

                case BluetoothMajorClass.Peripheral:
                    var rawMinor = (uint)classOfDevice.MinorClass;
                    // Bluetooth SIG Peripheral Minor Class bits: 0x10 = Keyboard, 0x20 = Pointing device
                    if ((rawMinor & 0x20) != 0)
                    {
                        return BluetoothDeviceCategory.Mouse;
                    }
                    if ((rawMinor & 0x10) != 0)
                    {
                        return BluetoothDeviceCategory.Keyboard;
                    }
                    if (classOfDevice.MinorClass is BluetoothMinorClass.PeripheralGamepad
                        or BluetoothMinorClass.PeripheralJoystick)
                    {
                        return BluetoothDeviceCategory.Gamepad;
                    }
                    return BluetoothDeviceCategory.Peripheral;

                case BluetoothMajorClass.Phone:
                    return BluetoothDeviceCategory.Phone;

                case BluetoothMajorClass.Computer:
                    return BluetoothDeviceCategory.Computer;

                case BluetoothMajorClass.Wearable:
                    return BluetoothDeviceCategory.Wearable;

                case BluetoothMajorClass.Health:
                    return BluetoothDeviceCategory.HealthSensor;
            }

            if (classOfDevice.ServiceCapabilities.HasFlag(BluetoothServiceCapabilities.AudioService)
                || classOfDevice.ServiceCapabilities.HasFlag(BluetoothServiceCapabilities.RenderingService))
            {
                return InferAudioSubcategoryFromName(deviceName);
            }
        }

        if (hasAudioEndpoint)
        {
            return InferAudioSubcategoryFromName(deviceName);
        }

        return ClassifyFromMetadataAndName(aepCategory, deviceName);
    }

    public static BluetoothDeviceCategory ClassifyLowEnergy(
        BluetoothLEAppearance? appearance,
        bool hasAudioEndpoint,
        string? aepCategory,
        string? deviceName)
    {
        if (appearance is not null)
        {
            var category = appearance.Category;
            if (category == BluetoothLEAppearanceCategories.HumanInterfaceDevice)
            {
                var sub = appearance.SubCategory;
                if (sub == BluetoothLEAppearanceSubcategories.Keyboard)
                    return BluetoothDeviceCategory.Keyboard;
                if (sub == BluetoothLEAppearanceSubcategories.Mouse)
                    return BluetoothDeviceCategory.Mouse;
                if (sub == BluetoothLEAppearanceSubcategories.Gamepad || sub == BluetoothLEAppearanceSubcategories.Joystick)
                    return BluetoothDeviceCategory.Gamepad;
                return BluetoothDeviceCategory.Peripheral;
            }

            if (category == BluetoothLEAppearanceCategories.Phone)
                return BluetoothDeviceCategory.Phone;
            if (category == BluetoothLEAppearanceCategories.Computer)
                return BluetoothDeviceCategory.Computer;
            if (category == BluetoothLEAppearanceCategories.Watch
                || category == BluetoothLEAppearanceCategories.RunningWalking
                || category == BluetoothLEAppearanceCategories.Cycling)
                return BluetoothDeviceCategory.Wearable;
            if (category == BluetoothLEAppearanceCategories.HeartRate
                || category == BluetoothLEAppearanceCategories.BloodPressure
                || category == BluetoothLEAppearanceCategories.Thermometer
                || category == BluetoothLEAppearanceCategories.GlucoseMeter
                || category == BluetoothLEAppearanceCategories.PulseOximeter
                || category == BluetoothLEAppearanceCategories.WeightScale)
                return BluetoothDeviceCategory.HealthSensor;
        }

        if (hasAudioEndpoint)
        {
            return InferAudioSubcategoryFromName(deviceName);
        }

        return ClassifyFromMetadataAndName(aepCategory, deviceName);
    }

    private static BluetoothDeviceCategory InferAudioSubcategoryFromName(string? name)
    {
        var lower = (name ?? string.Empty).ToLowerInvariant();
        if (lower.Contains("speaker") || lower.Contains("soundbar") || lower.Contains("boom")
            || lower.Contains("jbl") || lower.Contains("bose sound") || lower.Contains("marshall"))
        {
            return BluetoothDeviceCategory.Speaker;
        }

        if (lower.Contains("headset") || lower.Contains("hands-free") || lower.Contains("jabra")
            || lower.Contains("plantronics") || lower.Contains("poly"))
        {
            return BluetoothDeviceCategory.Headset;
        }

        return BluetoothDeviceCategory.Headphones;
    }

    private static BluetoothDeviceCategory ClassifyFromMetadataAndName(string? aepCategory, string? name)
    {
        var meta = (aepCategory ?? string.Empty).ToLowerInvariant();
        var lower = (name ?? string.Empty).ToLowerInvariant();

        if (meta.Contains("audio.headphone") || lower.Contains("airpods") || lower.Contains("buds")
            || lower.Contains("wh-1000") || lower.Contains("wf-1000") || lower.Contains("headphone")
            || lower.Contains("earbud") || lower.Contains("earphone") || lower.Contains("quietcomfort")
            || lower.Contains("beats") || lower.Contains("thinkplus") || lower.Contains("tws"))
        {
            return BluetoothDeviceCategory.Headphones;
        }

        if (meta.Contains("audio.headset") || lower.Contains("headset"))
        {
            return BluetoothDeviceCategory.Headset;
        }

        if (meta.Contains("audio.speaker") || lower.Contains("speaker") || lower.Contains("soundbar"))
        {
            return BluetoothDeviceCategory.Speaker;
        }

        if (meta.Contains("audio"))
        {
            return BluetoothDeviceCategory.AudioOther;
        }

        if (meta.Contains("input.mouse") || lower.Contains("mouse") || lower.Contains("mx master")
            || lower.Contains("mx anywhere") || lower.Contains("trackpad"))
        {
            return BluetoothDeviceCategory.Mouse;
        }

        if (meta.Contains("input.keyboard") || lower.Contains("keyboard") || lower.Contains("mx keys")
            || lower.Contains("keychron"))
        {
            return BluetoothDeviceCategory.Keyboard;
        }

        if (meta.Contains("gaming") || lower.Contains("controller") || lower.Contains("gamepad")
            || lower.Contains("dualsense") || lower.Contains("dualshock") || lower.Contains("xbox"))
        {
            return BluetoothDeviceCategory.Gamepad;
        }

        if (meta.Contains("phone") || lower.Contains("iphone") || lower.Contains("pixel")
            || lower.Contains("galaxy s") || lower.Contains("phone"))
        {
            return BluetoothDeviceCategory.Phone;
        }

        if (meta.Contains("computer") || lower.Contains("laptop") || lower.Contains("desktop")
            || lower.Contains("macbook"))
        {
            return BluetoothDeviceCategory.Computer;
        }

        if (lower.Contains("watch") || lower.Contains("band") || lower.Contains("fitbit")
            || lower.Contains("garmin"))
        {
            return BluetoothDeviceCategory.Wearable;
        }

        if (lower.Contains("com") || lower.Contains("serial") || lower.Contains("spp") || lower.Contains("hc-05") || lower.Contains("hc-06"))
        {
            return BluetoothDeviceCategory.SerialPort;
        }

        return BluetoothDeviceCategory.Unknown;
    }
}
