using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Input;
using SyslogHmi.Models;

namespace SyslogHmi.ViewModels
{
    /// <summary>A comparison with the text shown for it.</summary>
    public sealed record ComparisonChoice(ComparisonType Value, string Name);

    /// <summary>An entry of the "Add filter" menu.</summary>
    public sealed record FilterMenuItem(string Name, string Hint, ICommand Command);

    /// <summary>All the conditions or any of them, with the text shown for it.</summary>
    public sealed record MatchChoice(ConditionMatch Value, string Name);

    /// <summary>One filter of the rule in the editor: a list of values to check, a comparison with a text, or a range of dates.</summary>
    public sealed class RuleFilterViewModel : ViewModelBase
    {
        private readonly ColorCondition _fixed;

        /// <summary>An empty filter on a field.</summary>
        public RuleFilterViewModel(RuleField field)
        {
            Field = field;
            Options = field.Property switch
            {
                nameof(SyslogMessage.Severity) => SeverityOptionViewModel.Severities(false),
                nameof(SyslogMessage.Facility) => SeverityOptionViewModel.Facilities(false),
                _ => []
            };
            foreach (var option in Options) option.PropertyChanged += (_, _) => OnPropertyChanged(nameof(Options));
        }

        private RuleFilterViewModel(ColorCondition condition)
        {
            _fixed = condition;
            Field = new RuleField(condition.PropertyName, RuleField.NameOf(condition.PropertyName), string.Empty);
            Options = [];
        }

        public static IReadOnlyList<ComparisonChoice> Comparisons { get; } =
        [
            new(ComparisonType.Contains, "contains"),
            new(ComparisonType.NotContains, "does not contain"),
            new(ComparisonType.Equals, "is"),
            new(ComparisonType.NotEquals, "is not"),
            new(ComparisonType.StartsWith, "starts with"),
            new(ComparisonType.EndsWith, "ends with"),
            new(ComparisonType.RegexMatch, "matches regex")
        ];

        public static IReadOnlyList<MatchChoice> Matches { get; } =
        [
            new(ConditionMatch.All, "All of them (and)"),
            new(ConditionMatch.Any, "Any of them (or)")
        ];

        public RuleField Field { get; }

        /// <summary>Severities or facilities to check; empty for the fields with text.</summary>
        public ObservableCollection<SeverityOptionViewModel> Options { get; }

        public bool HasOptions => Options.Count > 0;

        /// <summary>A condition the editor cannot change, only show and remove. Saving keeps it as it was.</summary>
        public bool IsFixed => _fixed != null;

        public string FixedText => _fixed == null ? string.Empty : ColorRule.Describe(_fixed);
        public bool IsDate => Field.IsDate && !IsFixed;
        public bool IsText => !HasOptions && !IsFixed && !IsDate;

        // The range of dates, in local time. Without a day there is no limit on that side
        public DateTime? FromDay { get; set => SetProperty(ref field, value); }
        public string FromTime { get; set => SetProperty(ref field, value); } = "00:00";
        public DateTime? ToDay { get; set => SetProperty(ref field, value); }
        public string ToTime { get; set => SetProperty(ref field, value); } = "23:59";

        public ComparisonType Comparison { get; set => SetProperty(ref field, value); } = ComparisonType.Contains;
        public string Value { get; set => SetProperty(ref field, value); } = string.Empty;
        public bool CaseSensitive { get; set => SetProperty(ref field, value); }

        /// <summary>What is missing in this filter; empty when it is complete.</summary>
        public string Problem
        {
            get
            {
                if (IsFixed) return string.Empty;
                if (HasOptions) return Options.Any(o => o.IsChecked) ? string.Empty : $"Choose at least one value in {Field.Name}, or remove the filter";
                if (IsDate)
                    return FromDay == null && ToDay == null ? $"Choose a day in {Field.Name}, or remove the filter"
                        : FromDay != null && Time(FromTime) == null || ToDay != null && Time(ToTime) == null ? $"Write the times of {Field.Name} like 08:30"
                        : DateRange.Parse(Range().ToString()) == null ? $"{Field.Name} ends before it starts"
                        : string.Empty;
                if (string.IsNullOrWhiteSpace(Value)) return $"Write the text of {Field.Name}, or remove the filter";
                if (Comparison != ComparisonType.RegexMatch) return string.Empty;
                try { _ = new Regex(Value); }
                catch (ArgumentException) { return $"This regular expression is not valid: {Value}"; }
                return string.Empty;
            }
        }

        private static TimeSpan? Time(string text) =>
            TimeSpan.TryParseExact(text?.Trim(), [@"h\:mm", @"hh\:mm"], CultureInfo.InvariantCulture, out var time) ? time : null;

        private DateRange Range() => new((FromDay?.Date + Time(FromTime))?.ToUniversalTime(), (ToDay?.Date + Time(ToTime))?.ToUniversalTime());

        /// <summary>The filter that shows a stored condition.</summary>
        public static RuleFilterViewModel From(ColorCondition condition)
        {
            var field = RuleField.All.FirstOrDefault(f => f.Property == condition.PropertyName);
            if (field == null) return new RuleFilterViewModel(condition);

            var filter = new RuleFilterViewModel(field);
            if (filter.HasOptions)
            {
                // 1.0.1 had an unknown severity, -1, that syslog does not have
                var values = condition.AlternativeValues.Prepend(condition.ComparisonValue).Where(v => field.Property != nameof(SyslogMessage.Severity) || v != "-1").ToList();
                if (values.Count == 0) return new RuleFilterViewModel(condition);
                var options = filter.Options.Where(o => values.Contains(o.Tag.ToString())).ToList();
                if (condition.ComparisonType != ComparisonType.Equals || options.Count != values.Distinct().Count()) return new RuleFilterViewModel(condition);
                foreach (var option in options) option.IsChecked = true;
                return filter;
            }

            if (field.IsDate)
            {
                if (condition.ComparisonType != ComparisonType.Between || condition.Range is not { } range) return new RuleFilterViewModel(condition);
                if (range.FromUtc?.ToLocalTime() is { } from) (filter.FromDay, filter.FromTime) = (from.Date, from.ToString("HH:mm", CultureInfo.InvariantCulture));
                if (range.ToUtc?.ToLocalTime() is { } to) (filter.ToDay, filter.ToTime) = (to.Date, to.ToString("HH:mm", CultureInfo.InvariantCulture));
                return filter;
            }

            if (condition.AlternativeValues.Count > 0 || Comparisons.All(c => c.Value != condition.ComparisonType)) return new RuleFilterViewModel(condition);
            filter.Comparison = condition.ComparisonType;
            filter.Value = condition.ComparisonValue;
            filter.CaseSensitive = condition.CaseSensitive;
            return filter;
        }

        /// <summary>The condition this filter stands for. Only for a filter without problems.</summary>
        public ColorCondition ToCondition()
        {
            if (IsFixed) return _fixed;
            if (IsDate) return new ColorCondition { PropertyName = Field.Property, ComparisonType = ComparisonType.Between, ComparisonValue = Range().ToString() };
            if (!HasOptions)
                return new ColorCondition { PropertyName = Field.Property, ComparisonType = Comparison, ComparisonValue = Value, CaseSensitive = CaseSensitive };
            var values = Options.Where(o => o.IsChecked).Select(o => o.Tag.ToString()).ToList();
            return new ColorCondition
            {
                PropertyName = Field.Property,
                ComparisonType = ComparisonType.Equals,
                ComparisonValue = values[0],
                AlternativeValues = values.Skip(1).ToList()
            };
        }
    }
}
