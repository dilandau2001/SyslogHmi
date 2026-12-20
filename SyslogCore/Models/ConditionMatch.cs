using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace SyslogHmi.Models
{
    /// <summary>How several conditions work together: all of them (and), or one is enough (or).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ConditionMatch { All, Any }

    public static class ConditionMatchExtensions
    {
        /// <summary>True if the trace meets the conditions. Without conditions, All is true and Any is false.</summary>
        public static bool Test(this ConditionMatch match, IReadOnlyList<ColorCondition> conditions, SyslogMessage message) =>
            match == ConditionMatch.Any ? conditions.Any(c => c.Evaluate(message)) : conditions.All(c => c.Evaluate(message));
    }
}
