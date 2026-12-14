using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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

    /// <summary>One filter of the rule in the editor: a list of values to check, or a comparison with a text.</summary>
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

        public RuleField Field { get; }

        /// <summary>Severities or facilities to check; empty for the fields with text.</summary>
        public ObservableCollection<SeverityOptionViewModel> Options { get; }

        public bool HasOptions => Options.Count > 0;

        /// <summary>A condition the editor cannot change, only show and remove. Saving keeps it as it was.</summary>
        public bool IsFixed => _fixed != null;

        public string FixedText => _fixed == null ? string.Empty : ColorRule.Describe(_fixed);
        public bool IsText => !HasOptions && !IsFixed;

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
                if (string.IsNullOrWhiteSpace(Value)) return $"Write the text of {Field.Name}, or remove the filter";
                if (Comparison != ComparisonType.RegexMatch) return string.Empty;
                try { _ = new Regex(Value); }
                catch (ArgumentException) { return $"This regular expression is not valid: {Value}"; }
                return string.Empty;
            }
        }

        /// <summary>The filter that shows a stored condition.</summary>
        public static RuleFilterViewModel From(ColorCondition condition)
        {
            var field = RuleField.All.FirstOrDefault(f => f.Property == condition.PropertyName);
            if (field == null) return new RuleFilterViewModel(condition);

            var filter = new RuleFilterViewModel(field);
            if (filter.HasOptions)
            {
                var values = condition.AlternativeValues.Prepend(condition.ComparisonValue).ToList();
                var options = filter.Options.Where(o => values.Contains(o.Tag.ToString())).ToList();
                if (condition.ComparisonType != ComparisonType.Equals || options.Count != values.Distinct().Count()) return new RuleFilterViewModel(condition);
                foreach (var option in options) option.IsChecked = true;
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
