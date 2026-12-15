using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using SyslogHmi.Services;

namespace SyslogHmi.Ai
{
    /// <summary>
    /// What the model can do: read the stored traces. Every tool runs on a read-only connection, so nothing it
    /// asks for, on its own or because a trace told it to, can change the data.
    /// </summary>
    public sealed class TraceTools(ITraceStore database)
    {
        private const int MaxRows = 200;
        private const int MaxCell = 600;

        /// <summary>The source is SQLite, with all the tools; another database only has query_traces, in its own SQL.</summary>
        public bool IsSqlite => (database as QuerySource)?.IsSqlite ?? true;

        public string Dialect => (database as QuerySource)?.Dialect ?? "SQLite";
        public string Table => (database as QuerySource)?.Table ?? "SyslogMessages";

        /// <summary>The tools for the source in use, in the format of the API.</summary>
        public JsonArray Definitions() => IsSqlite ? Definitions(null) :
        [
            Tool("query_traces", $"Runs one read-only {Dialect} SELECT on the table {Table}. Use it to count, group, compare and find traces. At most {MaxRows} rows come back, so aggregate instead of listing.", "sql",
                ("sql", "string", "The SELECT statement"))
        ];

        /// <summary>All the tools, for the SQLite databases.</summary>
        public static JsonArray Definitions(object _ = null) =>
        [
            Tool("trace_overview", "Summary of the stored traces: how many, first and last date, count by severity, and the hosts and applications with most traces. Start here when the question is general.", null),
            Tool("search_traces", "Finds traces, newest first. Use it for simple searches; every filter is optional.", null,
                ("text", "string", "Text contained in the message"),
                ("host", "string", "Text contained in the hostname"),
                ("app", "string", "Text contained in the application name"),
                ("max_severity", "integer", "0 emergency, 1 alert, 2 critical, 3 error, 4 warning, 5 notice, 6 info, 7 debug. 3 gives errors and worse"),
                ("last_hours", "number", "Only traces received in the last N hours"),
                ("limit", "integer", $"Rows, at most {MaxRows} (default 50)")),
            Tool("query_traces", $"Runs one read-only SQLite SELECT on the table SyslogMessages. Use it to count, group and compare. At most {MaxRows} rows come back, so aggregate instead of listing.", "sql",
                ("sql", "string", "The SELECT statement")),
            Tool("read_trace", "Reads one trace complete, with its original text, and the traces received just before and after it.", "id",
                ("id", "integer", "Id of the trace"),
                ("context", "integer", "Traces before and after, 0 to 50 (default 5)"))
        ];

        /// <summary>Runs a tool. Errors come back as text, so the model can correct itself.</summary>
        /// <returns>The text for the model, and the SQL that ran, for the user.</returns>
        public (string Result, string Sql) Run(string name, string arguments, int maxChars, CancellationToken cancellationToken)
        {
            string sql = null;
            try
            {
                var input = string.IsNullOrWhiteSpace(arguments) ? new JsonObject() : JsonNode.Parse(arguments) as JsonObject;
                if (input == null) return ("Error: the arguments must be a JSON object.", null);
                var maxCell = MaxCell;
                if (!IsSqlite && name != "query_traces") return ($"Error: with {Dialect} only query_traces can be used.", null);
                switch (name)
                {
                    case "trace_overview":
                        return (Overview(maxChars, cancellationToken), null);
                    case "search_traces":
                        sql = SearchSql(input);
                        break;
                    case "query_traces":
                        sql = Text(input, "sql");
                        break;
                    case "read_trace":
                        var id = (long)Math.Clamp(Number(input, "id") ?? throw new InvalidOperationException("id is required."), 0, int.MaxValue);
                        var context = (long)Math.Clamp(Number(input, "context") ?? 5, 0, 50);
                        sql = $"SELECT Id, ReceivedTime, Timestamp, Hostname, AppName, ProcessId, SeverityName, FacilityName, " +
                              $"CASE WHEN Id = {id} THEN FullMessage ELSE substr(Message, 1, 300) END AS Text " +
                              $"FROM SyslogMessages WHERE Id BETWEEN {id - context} AND {id + context} ORDER BY Id";
                        maxCell = 8_000;
                        break;
                    default:
                        return ($"Error: there is no tool called {name}. The tools are trace_overview, search_traces, query_traces and read_trace.", null);
                }

                var rows = database.ExecuteQuery(sql, MaxRows, cancellationToken, TimeSpan.FromSeconds(30));
                return (Format(rows, maxChars, maxCell), sql);
            }
            catch (JsonException)
            {
                return ("Error: the arguments are not valid JSON. Call the tool again with a valid JSON object.", null);
            }
            catch (InvalidOperationException ex)
            {
                return ("Error: " + ex.Message, sql);
            }
        }

        private static string SearchSql(JsonObject input)
        {
            var where = new List<string>();
            foreach (var (argument, column) in new[] { ("text", "Message"), ("host", "Hostname"), ("app", "AppName") })
                if (Text(input, argument) is { Length: > 0 } value) where.Add(SqlFilter.Contains(column, value));
            if (Number(input, "max_severity") is { } severity) where.Add($"Severity BETWEEN 0 AND {(int)Math.Clamp(severity, 0, 7)}");
            if (Number(input, "last_hours") is { } hours and > 0)
                where.Add($"ReceivedTime >= {SqlFilter.Date(DateTime.UtcNow.AddHours(-Math.Min(hours, 1_000_000)))}");
            var limit = (int)Math.Clamp(Number(input, "limit") ?? 50, 1, MaxRows);
            return "SELECT Id, ReceivedTime, Hostname, AppName, SeverityName, Message FROM SyslogMessages" +
                   (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "") + $" ORDER BY Id DESC LIMIT {limit}";
        }

        private string Overview(int maxChars, CancellationToken cancellationToken)
        {
            var text = new StringBuilder();
            foreach (var (title, sql) in new[]
                     {
                         ("Total (dates in UTC)", "SELECT COUNT(*) AS Traces, MIN(ReceivedTime) AS First, MAX(ReceivedTime) AS Last FROM SyslogMessages"),
                         ("By severity", "SELECT Severity, SeverityName, COUNT(*) AS Traces FROM SyslogMessages GROUP BY Severity ORDER BY Severity"),
                         ("Top hosts", "SELECT Hostname, COUNT(*) AS Traces, SUM(Severity BETWEEN 0 AND 3) AS Errors FROM SyslogMessages GROUP BY Hostname ORDER BY Traces DESC LIMIT 15"),
                         ("Top applications", "SELECT AppName, COUNT(*) AS Traces, SUM(Severity BETWEEN 0 AND 3) AS Errors FROM SyslogMessages GROUP BY AppName ORDER BY Traces DESC LIMIT 15")
                     })
                text.AppendLine(title + ":").AppendLine(Format(database.ExecuteQuery(sql, MaxRows, cancellationToken), maxChars / 4, MaxCell));
            return text.ToString();
        }

        /// <summary>The rows as text with one line each, cut to what fits in the model.</summary>
        internal static string Format(QueryResult result, int maxChars, int maxCell)
        {
            if (result.Rows.Count == 0) return "No rows.";
            var text = new StringBuilder(string.Join(" | ", result.Columns)).AppendLine();
            for (var i = 0; i < result.Rows.Count; i++)
            {
                var line = string.Join(" | ", result.Rows[i].Select(v => Cell(v, maxCell)));
                if (text.Length + line.Length > maxChars && i > 0)
                    return text.Append($"[Cut: {i} of {result.Rows.Count}{(result.Truncated ? "+" : "")} rows shown. Filter or aggregate to see the rest.]").ToString();
                text.AppendLine(line.Length > maxChars ? line[..maxChars] + "…" : line);
            }

            if (result.Truncated) text.Append($"[There are more rows; only the first {result.Rows.Count} are shown.]");
            return text.ToString();
        }

        private static string Cell(object value, int max)
        {
            var text = (value is DBNull ? "" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "").Replace("\r", "").Replace('\n', '↵');
            return text.Length > max ? text[..max] + "…" : text;
        }

        private static JsonNode Tool(string name, string description, string required, params (string Name, string Type, string Description)[] parameters)
        {
            var properties = new JsonObject();
            foreach (var p in parameters) properties[p.Name] = new JsonObject { ["type"] = p.Type, ["description"] = p.Description };
            var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
            if (required != null) schema["required"] = new JsonArray(JsonValue.Create(required));
            return new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = name, ["description"] = description, ["parameters"] = schema }
            };
        }

        private static string Text(JsonObject input, string name) => ChatClient.Text(input[name]).Trim();

        /// <summary>A number, also when the model wrote it in quotes.</summary>
        private static double? Number(JsonObject input, string name) =>
            input[name] is JsonValue value &&
            double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
            double.IsFinite(number) ? number : null;
    }
}
