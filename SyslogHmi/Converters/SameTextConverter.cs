using System;
using System.Globalization;
using System.Windows.Data;

namespace SyslogHmi.Converters
{
    /// <summary>True when the two values are the same text, without regard to case.</summary>
    public class SameTextConverter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
            values is [string one, string other] && one.Equals(other, StringComparison.OrdinalIgnoreCase);

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
