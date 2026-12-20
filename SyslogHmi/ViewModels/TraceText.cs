using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SyslogHmi.Models;

namespace SyslogHmi.ViewModels
{
    /// <summary>The traces as text, for the clipboard.</summary>
    public static class TraceText
    {
        public static string Messages(IEnumerable<SyslogMessage> traces) => string.Join(Environment.NewLine, traces.Select(t => t.Message));

        public static string Originals(IEnumerable<SyslogMessage> traces) =>
            string.Join(Environment.NewLine, traces.Select(t => string.IsNullOrEmpty(t.FullMessage) ? t.Message : t.FullMessage));

        /// <summary>A table separated by tabs, with the names of the columns in its first line.</summary>
        /// <param name="columns">Name shown and property of each column.</param>
        public static string Table(IEnumerable<SyslogMessage> traces, IReadOnlyList<(string Name, string Property)> columns) =>
            string.Join(Environment.NewLine, traces.Select(t => columns.Select(c => Cell(t, c.Property))).Prepend(columns.Select(c => c.Name)).Select(line => string.Join("\t", line)));

        private static string Cell(SyslogMessage t, string property) => property switch
        {
            nameof(SyslogMessage.Timestamp) => Local(t.Timestamp),
            nameof(SyslogMessage.ReceivedTime) => Local(t.ReceivedTime),
            nameof(SyslogMessage.Hostname) => Text(t.Hostname),
            nameof(SyslogMessage.AppName) => Text(t.AppName),
            nameof(SyslogMessage.ProcessId) => t.ProcessId.ToString(CultureInfo.InvariantCulture),
            nameof(SyslogMessage.Severity) => t.SeverityName,
            nameof(SyslogMessage.Facility) => t.FacilityName,
            nameof(SyslogMessage.Source) => Text(t.Source),
            _ => Text(t.Message)
        };

        private static string Local(DateTime utc) =>
            DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

        /// <summary>
        /// In one cell: without tabs or line ends. Anyone can send a trace, so what a spreadsheet would run as a formula
        /// gets an apostrophe, as in the export.
        /// </summary>
        private static string Text(string value)
        {
            value = (value ?? string.Empty).Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ');
            return value.Length > 0 && value[0] is '=' or '+' or '-' or '@' ? "'" + value : value;
        }
    }
}
