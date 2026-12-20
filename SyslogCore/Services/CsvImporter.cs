using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using SyslogHmi.Extensions;
using SyslogHmi.Models;

namespace SyslogHmi.Services
{
    /// <summary>What an import did.</summary>
    /// <param name="Traces">Traces stored.</param>
    /// <param name="WithoutDate">Traces whose date could not be read; they have the date of the import.</param>
    public sealed record ImportResult(int Traces, int WithoutDate)
    {
        public override string ToString() => $"{Traces:N0} traces imported" +
            (WithoutDate > 0 ? $"; {WithoutDate:N0} had no date that could be read and have the date of the import" : "");
    }

    /// <summary>
    /// Stores the traces of a CSV file captured somewhere else. The columns are found by their name, with the names
    /// this application and other syslog programs use.
    /// </summary>
    public sealed class CsvImporter(DatabaseService database)
    {
        private const int BatchSize = 10_000;

        /// <summary>Names of each column, without spaces or symbols. The first ones are preferred.</summary>
        private static readonly Dictionary<string, string[]> Names = new()
        {
            ["Timestamp"] = ["timestamp", "datetime", "eventtime", "devicetime", "reportedtime", "devicereportedtime", "timegenerated", "fecha", "fechahora", "date", "receivedtime", "receivedat", "received", "time"],
            ["Time"] = ["time", "hora"],
            ["Hostname"] = ["hostname", "host", "fromhost", "source", "sourcename", "device", "computer", "computername", "machine", "sourceip", "ip", "ipaddress", "equipo"],
            ["AppName"] = ["appname", "app", "application", "program", "programname", "processname", "process", "syslogtag", "tag", "service", "aplicacion"],
            ["ProcessId"] = ["processid", "procid", "pid"],
            ["MessageId"] = ["messageid", "msgid", "eventid"],
            ["Severity"] = ["severity", "severityname", "level", "loglevel", "sev", "priority", "pri", "severidad", "nivel"],
            ["Facility"] = ["facility", "facilityname", "syslogfacility"],
            ["Message"] = ["message", "msg", "text", "messagetext", "description", "content", "body", "mensaje", "texto"],
            ["FullMessage"] = ["fullmessage", "rawmessage", "raw", "original", "originalmessage"]
        };

        private static readonly Dictionary<string, SyslogSeverity> Severities = new(StringComparer.OrdinalIgnoreCase)
        {
            ["emerg"] = SyslogSeverity.Emergency, ["panic"] = SyslogSeverity.Emergency, ["crit"] = SyslogSeverity.Critical, ["fatal"] = SyslogSeverity.Critical,
            ["err"] = SyslogSeverity.Error, ["warn"] = SyslogSeverity.Warning, ["information"] = SyslogSeverity.Info,
            ["informational"] = SyslogSeverity.Info, ["trace"] = SyslogSeverity.Debug, ["verbose"] = SyslogSeverity.Debug
        };

        private static readonly Dictionary<string, SyslogFacility> Facilities = new(StringComparer.OrdinalIgnoreCase)
        {
            ["kern"] = SyslogFacility.Kernel, ["system"] = SyslogFacility.Daemon, ["security"] = SyslogFacility.Auth
        };

        private readonly SyslogParser _parser = new();

        /// <summary>Imports the whole file or nothing.</summary>
        /// <param name="source">Name kept with the traces, to find or delete them later.</param>
        /// <exception cref="InvalidDataException">The file has no column with the message.</exception>
        public ImportResult Import(string path, string source, CancellationToken cancellationToken = default)
        {
            // The date of arrival is the one of the import: the retention counts from it, so old traces are not deleted at once
            var now = DateTime.UtcNow;
            int traces = 0, withoutDate = 0;
            try
            {
                using var reader = CsvReader.Open(path);
                Dictionary<string, int> columns = null;
                var batch = new List<SyslogMessage>();
                foreach (var row in CsvReader.Read(reader))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (columns == null)
                    {
                        columns = FindColumns(row);
                        continue;
                    }

                    var message = ToMessage(row, columns, now, out var hasDate);
                    if (message == null) continue;
                    message.Source = source;
                    if (!hasDate) withoutDate++;
                    batch.Add(message);
                    if (batch.Count < BatchSize) continue;
                    database.SaveMessagesBulk(batch);
                    traces += batch.Count;
                    batch.Clear();
                }

                if (columns == null) throw new InvalidDataException("The file is empty.");
                database.SaveMessagesBulk(batch);
                return new ImportResult(traces + batch.Count, withoutDate);
            }
            catch when (traces > 0)
            {
                database.DeleteImported(source, now);
                throw;
            }
        }

        internal static Dictionary<string, int> FindColumns(List<string> headers)
        {
            var names = headers.Select(h => string.Concat(h.Where(char.IsLetterOrDigit)).ToLowerInvariant().Replace('ó', 'o')).ToList();
            var columns = new Dictionary<string, int>();
            foreach (var (column, accepted) in Names)
            {
                var index = accepted.Select(name => names.IndexOf(name)).FirstOrDefault(i => i >= 0, -1);
                if (index >= 0) columns[column] = index;
            }

            // Date and time in two columns
            if (columns.TryGetValue("Time", out var time) && (columns["Timestamp"] == time || names[columns["Timestamp"]] is not ("date" or "fecha"))) columns.Remove("Time");

            if (columns.ContainsKey("Message") || columns.ContainsKey("FullMessage")) return columns;
            var found = string.Join(", ", headers.Take(12).Select(h => h.Length > 30 ? h[..30] + "…" : h));
            throw new InvalidDataException($"There is no column called Message. The first line has to be the names of the columns, for example: Timestamp, Hostname, AppName, Severity, Facility, Message. It has: {found}");
        }

        private SyslogMessage ToMessage(List<string> row, Dictionary<string, int> columns, DateTime now, out bool hasDate)
        {
            string Get(string column) => columns.TryGetValue(column, out var i) && i < row.Count ? Clean(row[i]) : string.Empty;

            var text = Get("Message");
            var full = Get("FullMessage");
            hasDate = true;
            if (text.Length == 0 && full.Length == 0) return null;

            // With only the original text, the rest is taken from its header
            var message = columns.ContainsKey("Message") ? null : SyslogListener.ToMessage(_parser, full, null);
            var parsed = message != null;
            message ??= new SyslogMessage { Message = text, FullMessage = full.Length > 0 ? full : text, Severity = SyslogSeverity.Notice, Facility = SyslogFacility.Unknown };
            message.ReceivedTime = now;

            if (Get("Hostname") is { Length: > 0 } host) message.Hostname = host;
            if (Get("AppName") is { Length: > 0 } app) message.AppName = app;
            if (Get("MessageId") is { Length: > 0 } id) message.MessageId = id;
            if (int.TryParse(Get("ProcessId"), out var pid)) message.ProcessId = pid;

            var severity = Get("Severity");
            var facility = Get("Facility");
            if (severity.Split('.') is [var first, var second] && first.Length > 0) // "Local7.Warning", as some programs write the priority
            {
                severity = second;
                if (facility.Length == 0) facility = first;
            }

            if (severity.Length > 0) message.Severity = ToSeverity(severity);
            if (facility.Length > 0) message.Facility = ToFacility(facility);

            var date = (Get("Timestamp") + " " + Get("Time")).Trim();
            if (ToUtc(date) is { } utc) message.Timestamp = utc;
            else if (!parsed)
            {
                message.Timestamp = now;
                hasDate = false;
            }

            return message;
        }

        /// <summary>Without the apostrophe the export puts before what looks like a formula.</summary>
        private static string Clean(string value) =>
            value.Length > 1 && value[0] == '\'' && value[1] is '=' or '+' or '-' or '@' or '\t' or '\r' ? value[1..] : value.Trim();

        internal static SyslogSeverity ToSeverity(string text) =>
            int.TryParse(text, out var number) ? number.ToSyslogSeverity()
            : Severities.TryGetValue(text, out var known) ? known
            : Enum.TryParse<SyslogSeverity>(text, true, out var severity) ? severity : SyslogSeverity.Notice; // Every syslog severity is one of eight: this is the one of a trace that does not say it

        internal static SyslogFacility ToFacility(string text) =>
            int.TryParse(text, out var number) ? number.ToSyslogFacility()
            : Facilities.TryGetValue(text, out var known) ? known
            : Enum.TryParse<SyslogFacility>(text, true, out var facility) ? facility : SyslogFacility.Unknown;

        /// <summary>The date in UTC. Without a time zone it is taken as local time; 05/06/2026 is read as this Windows writes dates.</summary>
        internal static DateTime? ToUtc(string text)
        {
            if (text.Length == 0) return null;
            if (text.All(c => char.IsDigit(c) || c == '.') && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var unix))
            {
                // Seconds or milliseconds since 1970
                if (unix > 100_000_000_000) unix /= 1000;
                return unix is > 0 and < 100_000_000_000 ? DateTime.UnixEpoch.AddSeconds(unix) : null;
            }

            const DateTimeStyles style = DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal | DateTimeStyles.AllowWhiteSpaces;
            var yearFirst = text.Length > 4 && text[..4].All(char.IsDigit);
            foreach (var culture in yearFirst ? [CultureInfo.InvariantCulture] : new[] { CultureInfo.CurrentCulture, CultureInfo.InvariantCulture })
                if (DateTime.TryParse(text.Replace(',', '.'), culture, style, out var date)) return date;
            return null;
        }
    }
}
