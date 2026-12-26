using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using HostAgent.DeviceControlCenter.Localization;
using HostAgent.DeviceControlCenter.Models;

namespace DeviceControlCenter.Demo;

public sealed class StatusToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var status = value is DeviceStatus deviceStatus ? deviceStatus : DeviceStatus.Partial;
        return status switch
        {
            DeviceStatus.Available => Brush("GreenBrush"),
            DeviceStatus.Partial => Brush("WarningBrush"),
            DeviceStatus.Unavailable => Brush("MutedBrush"),
            DeviceStatus.NotSupported => Brush("MutedBrush"),
            DeviceStatus.Stale => Brush("WarningBrush"),
            DeviceStatus.Error => Brush("ErrorBrush"),
            _ => Brush("MutedBrush"),
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;

    private static Brush Brush(string key) =>
        Application.Current.TryFindResource(key) as Brush ?? Brushes.Gray;
}

public sealed class StatusToTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not DeviceStatus status)
        {
            return string.Empty;
        }

        var key = status switch
        {
            DeviceStatus.Available => "StatusAvailable",
            DeviceStatus.Partial => "StatusPartial",
            DeviceStatus.NotSupported => "StatusNotSupported",
            DeviceStatus.Unavailable => "StatusUnavailable",
            DeviceStatus.Stale => "StatusStale",
            DeviceStatus.Error => "StatusError",
            _ => "StatusUnavailable",
        };
        return DeviceCenterLocalization.Text(CultureInfo.GetCultureInfo(LanguageHolder.Current.LanguageCode), key);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is true;
        if (parameter is string text && text.Equals("invert", StringComparison.OrdinalIgnoreCase))
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class LocalizedTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string key || string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }

        return DeviceCenterLocalization.HasKey(key)
            ? DeviceCenterLocalization.Text(CultureInfo.GetCultureInfo(LanguageHolder.Current.LanguageCode), key)
            : key;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public static class LanguageHolder
{
    public static DeviceCenterLocalization Current { get; set; } = DeviceCenterLocalization.ForCurrentUser();
}
