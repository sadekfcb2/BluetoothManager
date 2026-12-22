using System.Globalization;
using System.Windows;
using System.Windows.Data;
using BluetoothManager.Core.Enums;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;

namespace BluetoothManager.App.Converters;

public sealed class StringEqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.Equals(value as string, parameter as string, StringComparison.OrdinalIgnoreCase);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        System.Windows.Data.Binding.DoNothing;
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is bool b ? !b : true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is bool b ? !b : false;
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (Invert) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Visibility v && (Invert ? v != Visibility.Visible : v == Visibility.Visible);
}

public sealed class StringNotEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var hasValue = value is not null;
        if (Invert) hasValue = !hasValue;
        return hasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class DeviceCategoryToGlyphConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not BluetoothDeviceCategory cat)
        {
            return "\uE702"; // Bluetooth glyph
        }

        return cat switch
        {
            BluetoothDeviceCategory.Headphones => "\uE7F6",
            BluetoothDeviceCategory.Headset => "\uE95B",
            BluetoothDeviceCategory.Speaker => "\uE7F5",
            BluetoothDeviceCategory.AudioOther => "\uE8D6",
            BluetoothDeviceCategory.Mouse => "\uE962",
            BluetoothDeviceCategory.Keyboard => "\uE765",
            BluetoothDeviceCategory.Gamepad => "\uE7FC",
            BluetoothDeviceCategory.Phone => "\uE8EA",
            BluetoothDeviceCategory.Computer => "\uE7F8",
            BluetoothDeviceCategory.Wearable => "\uE916",
            BluetoothDeviceCategory.HealthSensor => "\uE95E",
            BluetoothDeviceCategory.SerialPort => "\uE8CE",
            _ => "\uE702"
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ConnectionStateToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var app = System.Windows.Application.Current;
        var key = value is ConnectionState state
            ? state switch
            {
                ConnectionState.Connected => "SuccessBrush",
                ConnectionState.Connecting => "WarningBrush",
                ConnectionState.Disconnecting => "WarningBrush",
                ConnectionState.Unavailable => "TextMutedBrush",
                _ => "TextSecondaryBrush"
            }
            : "TextSecondaryBrush";

        return app?.TryFindResource(key) as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ConnectionStateToBackgroundConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var app = System.Windows.Application.Current;
        var key = value is ConnectionState state
            ? state switch
            {
                ConnectionState.Connected => "SuccessSubtleBrush",
                ConnectionState.Connecting => "WarningSubtleBrush",
                ConnectionState.Disconnecting => "WarningSubtleBrush",
                _ => "ElevatedSurfaceBrush"
            }
            : "ElevatedSurfaceBrush";

        return app?.TryFindResource(key) as Brush ?? Brushes.Transparent;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class RelativeTimeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not DateTimeOffset dto || dto == default)
        {
            return "Never";
        }

        var local = dto.ToLocalTime();
        var diff = DateTimeOffset.Now - local;
        if (diff.TotalSeconds < 15) return "Just now";
        if (diff.TotalMinutes < 1) return $"{(int)diff.TotalSeconds}s ago";
        if (diff.TotalHours < 1) return $"{(int)diff.TotalMinutes}m ago";
        if (diff.TotalDays < 1) return $"{(int)diff.TotalHours}h ago";
        if (diff.TotalDays < 7) return $"{(int)diff.TotalDays}d ago";
        return local.ToString("MMM dd, HH:mm", culture);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class EventTypeToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var app = System.Windows.Application.Current;
        var key = value is ConnectionEventType type
            ? type switch
            {
                ConnectionEventType.Connected or ConnectionEventType.DeviceAvailable => "SuccessBrush",
                ConnectionEventType.RetryAttempt or ConnectionEventType.AutoReconnectScheduled or ConnectionEventType.UnsupportedMechanism => "WarningBrush",
                ConnectionEventType.RetryExhausted or ConnectionEventType.UnexpectedDisconnection => "DangerBrush",
                _ => "InfoBrush"
            }
            : "TextSecondaryBrush";

        return app?.TryFindResource(key) as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BatteryLevelToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var app = System.Windows.Application.Current;
        var key = value is int pct
            ? pct switch
            {
                <= 20 => "DangerBrush",
                <= 49 => "WarningBrush",
                _ => "SuccessBrush"
            }
            : "TextMutedBrush";

        return app?.TryFindResource(key) as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BatteryLevelToBackgroundConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var app = System.Windows.Application.Current;
        var key = value is int pct
            ? pct switch
            {
                <= 20 => "DangerSubtleBrush",
                <= 49 => "WarningSubtleBrush",
                _ => "SuccessSubtleBrush"
            }
            : "ElevatedSurfaceBrush";

        return app?.TryFindResource(key) as Brush ?? Brushes.Transparent;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BatteryLevelToGlyphConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not int pct) return "\uE83F";
        return pct switch
        {
            <= 9 => "\uE850",
            <= 19 => "\uE851",
            <= 29 => "\uE852",
            <= 39 => "\uE853",
            <= 49 => "\uE854",
            <= 59 => "\uE855",
            <= 69 => "\uE856",
            <= 79 => "\uE857",
            <= 89 => "\uE858",
            <= 99 => "\uE859",
            _ => "\uE83F"
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
