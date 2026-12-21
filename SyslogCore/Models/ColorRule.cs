using System;
using System.Collections.ObjectModel;
using System.Linq;

namespace SyslogHmi.Models
{
    /// <summary>
    /// Represents a color rule composed of multiple conditions and a resulting visual format.
    /// </summary>
    public class ColorRule
    {
        /// <summary>
        /// Database identifier for the rule.
        /// </summary>
        public int Id { get; set; }

        /// <summary>
        /// Friendly name for the rule.
        /// </summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>
        /// The conditions for this rule to apply. See <see cref="Match"/>.
        /// </summary>
        public ObservableCollection<ColorCondition> Conditions { get; set; } = [];

        /// <summary>All the conditions are needed, or one is enough.</summary>
        public ConditionMatch Match { get; set; }

        /// <summary>
        /// Formatting to apply when the rule matches (colors, font style).
        /// </summary>
        public ColorFormat Format { get; set; } = new();

        /// <summary>
        /// Whether this rule is currently active.
        /// </summary>
        public bool IsActive { get; set; } = true;

        /// <summary>
        /// Priority determines ordering when multiple rules match.
        /// Lower numbers typically have higher priority depending on usage.
        /// </summary>
        public int Priority { get; set; } = 0;

        /// <summary>The conditions in words, for the list of rules.</summary>
        public string Summary => Conditions.Count == 0 ? "No conditions" : string.Join(Match == ConditionMatch.Any ? " or " : " and ", Conditions.Select(Describe));

        /// <summary>One condition in words.</summary>
        internal static string Describe(ColorCondition condition)
        {
            if (condition.ComparisonType == ComparisonType.Between) return $"{RuleField.NameOf(condition.PropertyName)} {condition.Range?.Describe() ?? "is not valid"}";
            var values = condition.AlternativeValues.Prepend(condition.ComparisonValue).Select(value => condition.PropertyName switch
            {
                nameof(SyslogMessage.Severity) when Enum.TryParse<SyslogSeverity>(value, out var severity) => severity.ToString(),
                nameof(SyslogMessage.Facility) when Enum.TryParse<SyslogFacility>(value, out var facility) => facility.ToString(),
                _ => $"\"{value}\""
            });
            var comparison = condition.ComparisonType switch
            {
                ComparisonType.Equals => "is",
                ComparisonType.NotEquals => "is not",
                ComparisonType.Contains => "contains",
                ComparisonType.NotContains => "does not contain",
                ComparisonType.StartsWith => "starts with",
                ComparisonType.EndsWith => "ends with",
                ComparisonType.GreaterThan => "is over",
                ComparisonType.LessThan => "is under",
                _ => "matches"
            };
            return $"{RuleField.NameOf(condition.PropertyName)} {comparison} {string.Join(" or ", values)}";
        }

        /// <summary>
        /// Determines whether this rule matches the provided SyslogMessage.
        /// The rule must be active.
        /// </summary>
        public bool Matches(SyslogMessage message)
        {
            if (!IsActive) return false;
            if (Conditions.Count == 0) return false;

            return Match.Test(Conditions, message);
        }
    }
}
