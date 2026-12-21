using System;
using System.Globalization;

namespace SyslogHmi.Models
{
    /// <summary>
    /// From one minute to another, both included; without one of them it has no limit on that side. It is written as two
    /// UTC dates with a slash between them, as ISO 8601 does: 2026-12-01T08:00Z/2026-12-01T09:30Z.
    /// </summary>
    public sealed record DateRange(DateTime? FromUtc, DateTime? ToUtc)
    {
        private const string Format = "yyyy-MM-dd'T'HH:mm'Z'";

        public bool Contains(DateTime utc) => !(utc < FromUtc) && !(utc >= ToUtc?.AddMinutes(1));

        public override string ToString() => $"{Write(FromUtc)}/{Write(ToUtc)}";

        /// <summary>In words, in local time.</summary>
        public string Describe()
        {
            static string Local(DateTime? utc) => utc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            return FromUtc == null ? $"until {Local(ToUtc)}" : ToUtc == null ? $"from {Local(FromUtc)}" : $"from {Local(FromUtc)} to {Local(ToUtc)}";
        }

        /// <summary>The range of a text, or null if it is not one, has no date or ends before it starts.</summary>
        public static DateRange Parse(string text)
        {
            if (text?.Split('/') is not [var from, var to] || !Read(from, out var start) || !Read(to, out var end)) return null;
            return start == null && end == null || end < start ? null : new DateRange(start, end);
        }

        private static string Write(DateTime? utc) => utc?.ToString(Format, CultureInfo.InvariantCulture) ?? string.Empty;

        private static bool Read(string text, out DateTime? utc)
        {
            utc = null;
            if (text.Length == 0) return true;
            if (!DateTime.TryParseExact(text, Format, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)) return false;
            utc = date;
            return true;
        }
    }
}
