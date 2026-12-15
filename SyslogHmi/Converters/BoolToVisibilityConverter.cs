using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace SyslogHmi.Converters
{
    /// <summary>
    /// Converts a boolean value to Visibility.
    /// True = Visible, False = Collapsed
    /// </summary>
    public class BoolToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            // With "Invert", it shows what is false
            var visible = value is true;
            if (parameter is "Invert") visible = !visible;
            return visible ? Visibility.Visible : Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is Visibility visibility)
            {
                return visibility == Visibility.Visible;
            }
            return false;
        }
    }
}
namespace SyslogHmi.Converters
{
    /// <summary>Visible when the value, as text, is the parameter: shows the part of the window of a tab.</summary>
    public class IsToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            string.Equals(value?.ToString(), parameter as string, StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
