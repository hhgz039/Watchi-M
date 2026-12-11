using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace WatchiM.Converters;

/// <summary>
/// Negates a non-null boolean value for two-way bindings (e.g. radio buttons).
/// Returns UnsetValue for null or non-boolean inputs so nullable values are not coerced silently.
/// </summary>
public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b ? !b : DependencyProperty.UnsetValue;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b ? !b : DependencyProperty.UnsetValue;
}
