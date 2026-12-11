using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace WatchiM.Converters;

/// <summary>
/// Converts a boolean value to Visibility, supporting "Invert" as ConverterParameter.
/// </summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (targetType != typeof(object) && targetType != typeof(Visibility) && targetType != typeof(Visibility?))
            return DependencyProperty.UnsetValue;

        if (value is not bool b)
            return DependencyProperty.UnsetValue;

        bool flag = b;
        if (parameter is string p && p.Equals("Invert", StringComparison.OrdinalIgnoreCase))
        {
            flag = !flag;
        }
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not Visibility v)
            return DependencyProperty.UnsetValue;

        bool visible = v == Visibility.Visible;
        if (parameter is string p && p.Equals("Invert", StringComparison.OrdinalIgnoreCase))
        {
            visible = !visible;
        }
        return visible;
    }
}
