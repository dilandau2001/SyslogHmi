using System.Collections.Generic;
using System.Linq;
using SyslogHmi.Models;

namespace SyslogHmi.Services
{
    /// <summary>Applies the color rules to the traces.</summary>
    public static class RulePainter
    {
        /// <summary>The first rule that matches the trace, or null.</summary>
        public static ColorRule Find(IEnumerable<ColorRule> rules, SyslogMessage message) => rules.FirstOrDefault(r => r.Matches(message));

        /// <summary>Gives each trace the colors of its rule.</summary>
        public static void Paint(IReadOnlyCollection<ColorRule> rules, IEnumerable<SyslogMessage> messages)
        {
            foreach (var message in messages)
            {
                var format = Find(rules, message)?.Format;
                message.BackgroundColor = string.IsNullOrEmpty(format?.BackgroundColor) ? "Transparent" : format.BackgroundColor;
                message.ForegroundColor = string.IsNullOrEmpty(format?.ForegroundColor) ? "Black" : format.ForegroundColor;
                message.IsBold = format?.IsBold ?? false;
                message.IsItalic = format?.IsItalic ?? false;
            }
        }
    }
}
