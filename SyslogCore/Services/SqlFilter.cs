using System;

namespace SyslogHmi.Services
{
    /// <summary>Pieces of SQL built from text of the user, with the text escaped.</summary>
    public static class SqlFilter
    {
        /// <summary>A SQL text literal.</summary>
        public static string Literal(string value) => "'" + value.Replace("'", "''").Replace("\0", "") + "'";

        /// <summary>Condition: the column contains the text, with % and _ taken literally.</summary>
        public static string Contains(string column, string value)
        {
            var escaped = value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            var condition = $"{column} LIKE {Literal("%" + escaped + "%")}";
            return escaped == value ? condition : condition + " ESCAPE '\\'";
        }

        /// <summary>Literal of a UTC date written as it is stored, so it can be compared as text.</summary>
        public static string Date(DateTime utc) => Literal(DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("o"));
    }
}
