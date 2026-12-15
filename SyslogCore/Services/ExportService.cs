using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using SyslogHmi.Models;

namespace SyslogHmi.Services
{
    /// <summary>Formats a set of traces can be exported to.</summary>
    public enum ExportFormat
    {
        /// <summary>Comma separated.</summary>
        Csv,
        /// <summary>With the list separator of Windows, the one Excel expects.</summary>
        CsvExcel,
        /// <summary>One JSON object per line.</summary>
        JsonLines,
        /// <summary>The messages as they were received.</summary>
        Text
    }

    /// <summary>Writes traces and query results to a file.</summary>
    public static class ExportService
    {
        /// <summary>Filter of the save dialog, in the order of <see cref="ExportFormat"/>.</summary>
        public const string MessageFilter = "CSV (*.csv)|*.csv|CSV for Excel (*.csv)|*.csv|JSON lines (*.jsonl)|*.jsonl|Original syslog text (*.log)|*.log";

        /// <summary>Filter of the save dialog for results that are not traces.</summary>
        public const string TableFilter = "CSV (*.csv)|*.csv|CSV for Excel (*.csv)|*.csv|JSON lines (*.jsonl)|*.jsonl";

        private static readonly string[] Headers =
        [
            "Id", "Timestamp", "Hostname", "AppName", "ProcessId", "MessageId", "Severity", "Facility",
            "SeverityName", "FacilityName", "Message", "FullMessage", "ReceivedTime", "Source"
        ];

        private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        public static void Export(IEnumerable<SyslogMessage> messages, string path, ExportFormat format) =>
            WriteFile(path, writer => Write(messages, writer, format));

        public static void Export(QueryResult result, string path, ExportFormat format) =>
            WriteFile(path, writer => WriteRows(writer, result.Columns, result.Rows, format));

        public static void Write(IEnumerable<SyslogMessage> messages, TextWriter writer, ExportFormat format)
        {
            if (format == ExportFormat.Text)
                foreach (var message in messages)
                    writer.WriteLine(string.IsNullOrEmpty(message.FullMessage) ? message.Message : message.FullMessage);
            else WriteRows(writer, Headers, messages.Select(Values), format);
        }

        /// <summary>One trace in a file that is being written: the header of a CSV only goes in a new file.</summary>
        internal static void WriteOne(TextWriter writer, SyslogMessage message, ExportFormat format, bool header)
        {
            if (format == ExportFormat.Csv && header) writer.WriteLine(string.Join(",", Headers.Select(c => Field(c, ","))));
            if (format == ExportFormat.Csv) writer.WriteLine(string.Join(",", Values(message).Select(v => Field(v, ","))));
            else Write([message], writer, format);
        }

        /// <summary>Writes to a temporary file first: a failed export never replaces a good file with half of one.</summary>
        private static void WriteFile(string path, Action<TextWriter> write)
        {
            var temporary = path + ".tmp";
            try
            {
                using (var writer = new StreamWriter(temporary, false, new UTF8Encoding(true))) write(writer);
                File.Move(temporary, path, true);
            }
            catch
            {
                File.Delete(temporary);
                throw;
            }
        }

        private static object[] Values(SyslogMessage m) =>
        [
            m.Id, m.Timestamp.ToString("o"), m.Hostname, m.AppName, m.ProcessId, m.MessageId, (int)m.Severity, (int)m.Facility,
            m.SeverityName, m.FacilityName, m.Message, m.FullMessage, m.ReceivedTime.ToString("o"), m.Source
        ];

        private static void WriteRows(TextWriter writer, IReadOnlyList<string> columns, IEnumerable<object[]> rows, ExportFormat format)
        {
            if (format == ExportFormat.JsonLines)
            {
                foreach (var row in rows)
                {
                    var item = new Dictionary<string, object>();
                    for (var i = 0; i < columns.Count; i++) item[columns[i]] = row[i] is DBNull ? null : row[i];
                    writer.WriteLine(JsonSerializer.Serialize(item, Json));
                }

                return;
            }

            var separator = format == ExportFormat.CsvExcel ? CultureInfo.CurrentCulture.TextInfo.ListSeparator : ",";
            writer.WriteLine(string.Join(separator, columns.Select(c => Field(c, separator))));
            foreach (var row in rows) writer.WriteLine(string.Join(separator, row.Select(v => Field(v, separator))));
        }

        /// <summary>
        /// One CSV field. A text that starts like a formula gets an apostrophe: anyone who can send a trace could
        /// otherwise run a formula on the computer that opens the file in Excel.
        /// </summary>
        internal static string Field(object value, string separator)
        {
            if (value is not string text) return Convert.ToString(value is DBNull ? null : value, CultureInfo.InvariantCulture) ?? string.Empty;
            if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r') text = "'" + text;
            return text.Contains(separator) || text.AsSpan().IndexOfAny("\"\r\n") >= 0 ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
        }
    }
}
