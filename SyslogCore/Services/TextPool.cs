using System;

namespace SyslogHmi.Services
{
    /// <summary>
    /// Gives the same object for equal short texts. A million traces have a few host and application names, and
    /// each one would take memory a million times.
    /// </summary>
    internal static class TextPool
    {
        private const int MaxLength = 64;
        private static readonly string[] Texts = new string[8_192];

        /// <summary>The text, or an equal one that is already in memory. It can be called from several threads.</summary>
        public static string Share(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            if (text.Length > MaxLength) return text;
            ref var place = ref Texts[text.GetHashCode() & (Texts.Length - 1)];
            var known = place;
            if (string.Equals(known, text, StringComparison.Ordinal)) return known;
            place = text;
            return text;
        }
    }
}
