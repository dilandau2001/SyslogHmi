using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace SyslogHmi.Converters
{
    /// <summary>Visible when there is a value; hidden for null, an empty text and 0.</summary>
    public class HasValueToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is null or "" or 0 ? Visibility.Collapsed : Visibility.Visible;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
