using System;

namespace SyslogHmi.Services
{
    /// <summary>Checks on the text of a query before it runs.</summary>
    public static class SqlText
    {
        /// <summary>
        /// The query without its final semicolon. Rejects an empty text, anything that is not a SELECT and a second
        /// statement. The connection is read-only anyway; this gives a clear message.
        /// </summary>
        public static string SingleSelect(string sql)
        {
            var text = sql ?? string.Empty;
            var start = SkipBlank(text, 0);
            if (start >= text.Length) throw new InvalidOperationException("The query is empty.");
            if (!StartsWithWord(text, start, "SELECT") && !StartsWithWord(text, start, "WITH"))
                throw new InvalidOperationException("Only SELECT queries are allowed: the stored traces cannot be changed from here.");

            for (var i = start; i < text.Length; i++)
            {
                switch (text[i])
                {
                    case '\'' or '"' or '`':
                        i = SkipQuoted(text, i, text[i]);
                        break;
                    case '[':
                        i = SkipQuoted(text, i, ']');
                        break;
                    case '-' or '/':
                        var next = SkipComment(text, i);
                        if (next > i) i = next - 1;
                        break;
                    case ';':
                        if (SkipBlank(text, i + 1) < text.Length)
                            throw new InvalidOperationException("Write only one query at a time.");
                        return text[start..i];
                }
            }

            return text[start..];
        }

        private static bool StartsWithWord(string text, int index, string word) =>
            string.Compare(text, index, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0 &&
            (index + word.Length == text.Length || !char.IsLetterOrDigit(text[index + word.Length]) && text[index + word.Length] != '_');

        private static int SkipQuoted(string text, int index, char close)
        {
            var end = text.IndexOf(close, index + 1);
            return end < 0 ? text.Length : end;
        }

        private static int SkipComment(string text, int index)
        {
            if (string.CompareOrdinal(text, index, "--", 0, 2) == 0)
            {
                var end = text.IndexOf('\n', index);
                return end < 0 ? text.Length : end + 1;
            }

            if (string.CompareOrdinal(text, index, "/*", 0, 2) == 0)
            {
                var end = text.IndexOf("*/", index + 2, StringComparison.Ordinal);
                return end < 0 ? text.Length : end + 2;
            }

            return index;
        }

        private static int SkipBlank(string text, int index)
        {
            while (index < text.Length)
            {
                if (char.IsWhiteSpace(text[index])) { index++; continue; }
                var next = SkipComment(text, index);
                if (next == index) break;
                index = next;
            }

            return index;
        }
    }
}
