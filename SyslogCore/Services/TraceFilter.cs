using System;
using System.Collections.Generic;
using System.Linq;

namespace SyslogHmi.Services
{
    /// <summary>Filters on the stored traces. What is left empty does not filter.</summary>
    public sealed class TraceFilter
    {
        /// <summary>Texts to look for in the hostname; one is enough.</summary>
        public IReadOnlyList<string> Hosts { get; init; } = [];
        public IReadOnlyList<string> Apps { get; init; } = [];
        public IReadOnlyList<string> Messages { get; init; } = [];
        public IReadOnlyList<int> HiddenSeverities { get; init; } = [];
        public IReadOnlyList<int> Facilities { get; init; } = [];
        public DateTime? FromUtc { get; init; }

        /// <summary>First instant that is left out.</summary>
        public DateTime? ToUtc { get; init; }

        /// <summary>Only the traces stored after this one.</summary>
        public long? AfterId { get; init; }

        /// <summary>Only the traces stored before this one.</summary>
        public long? BeforeId { get; init; }

        /// <summary>The query, newest traces first.</summary>
        public string ToSql(int limit)
        {
            var where = new List<string>();
            AddText(where, "Hostname", Hosts);
            AddText(where, "AppName", Apps);
            AddText(where, "Message", Messages);
            if (HiddenSeverities.Count > 0) where.Add($"Severity NOT IN ({string.Join(", ", HiddenSeverities)})");
            if (Facilities.Count > 0) where.Add($"Facility IN ({string.Join(", ", Facilities)})");
            if (FromUtc is { } from) where.Add($"Timestamp >= {SqlFilter.Date(from)}");
            if (ToUtc is { } to) where.Add($"Timestamp < {SqlFilter.Date(to)}");
            if (AfterId is { } after) where.Add($"Id > {after}");
            if (BeforeId is { } before) where.Add($"Id < {before}");

            return "SELECT * FROM SyslogMessages" +
                   (where.Count > 0 ? Environment.NewLine + "WHERE " + string.Join(Environment.NewLine + "  AND ", where) : "") +
                   Environment.NewLine + $"ORDER BY Id DESC LIMIT {limit}";
        }

        private static void AddText(List<string> where, string column, IReadOnlyList<string> texts)
        {
            if (texts.Count == 0) return;
            var conditions = string.Join(" OR ", texts.Select(text => SqlFilter.Contains(column, text)));
            where.Add(texts.Count > 1 ? $"({conditions})" : conditions);
        }
    }
}
