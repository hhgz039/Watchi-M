using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace WatchiM.Converters;

/// <summary>
/// Formats TimeSpan values consistently as mm:ss or hh:mm:ss.
/// </summary>
public sealed class TimeSpanToStringConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not TimeSpan ts)
            return DependencyProperty.UnsetValue;

        if (ts < TimeSpan.Zero)
            return "00:00";

        return ts.TotalHours >= 1
            ? ts.ToString(@"hh\:mm\:ss")
            : ts.ToString(@"mm\:ss");
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => System.Windows.Data.Binding.DoNothing;
}
