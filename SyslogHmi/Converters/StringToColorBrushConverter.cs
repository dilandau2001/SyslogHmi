using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace SyslogHmi.Converters
{
    /// <summary>The brush of a color written as a name or like #1A2B3C; transparent if it is not one.</summary>
    public class StringToColorBrushConverter : IValueConverter
    {
        // The list asks for the same few colors all the time
        private static readonly ConcurrentDictionary<string, SolidColorBrush> Brushes = new();

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is not string text) return System.Windows.Media.Brushes.Transparent;
            if (Brushes.TryGetValue(text, out var known)) return known;

            Color color;
            try { color = ColorConverter.ConvertFromString(text) is Color parsed ? parsed : Colors.Transparent; }
            catch (Exception ex) when (ex is FormatException or NotSupportedException) { color = Colors.Transparent; }
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            if (Brushes.Count < 1_000) Brushes[text] = brush; // While a color is being chosen many pass through here
            return brush;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
    }
}
