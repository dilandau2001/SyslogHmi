using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using System.Windows.Media;
using SyslogHmi.Models;

namespace SyslogHmi.ViewModels
{
    /// <summary>
    /// Editor of a color rule. It works on its own copy: the rule changes when it is saved.
    /// </summary>
    public class ColorRuleFormViewModel : ViewModelBase
    {
        private const string DefaultBackground = "#FDE2E1";
        private const string DefaultForeground = "#9B1C1C";

        private ColorRule _editing;
        private bool _loading;

        public ColorRuleFormViewModel()
        {
            FilterMenu = RuleField.All.Select(field => new FilterMenuItem(field.Name, field.Hint,
                new RelayCommand(_ => Add(new RuleFilterViewModel(field)), _ => CanAdd(field)))).ToList();

            SaveRuleCommand = new RelayCommand(_ => RuleSaved?.Invoke(this, Build()), _ => CanSave);
            CancelCommand = new RelayCommand(_ => Cancelled?.Invoke(this, EventArgs.Empty));
            RemoveFilterCommand = new RelayCommand(filter =>
            {
                Filters.Remove((RuleFilterViewModel)filter);
                Changed();
            });
            SetBackgroundCommand = new RelayCommand(color => Background = (string)color);
            SetForegroundCommand = new RelayCommand(color => Foreground = (string)color);
        }

        public event EventHandler<ColorRule> RuleSaved;
        public event EventHandler Cancelled;

        /// <summary>The trace has to pass all the filters, or one is enough.</summary>
        public ConditionMatch Match { get; set { SetProperty(ref field, value); Changed(); } }

        /// <summary>Filters of the rule. See <see cref="Match"/>.</summary>
        public ObservableCollection<RuleFilterViewModel> Filters { get; } = [];

        /// <summary>Entries of the "Add filter" menu.</summary>
        public IReadOnlyList<FilterMenuItem> FilterMenu { get; }

        /// <summary>Colors to choose with one click: soft, dark and vivid.</summary>
        public IReadOnlyList<string> Palette { get; } =
        [
            "#FFFFFF", "#F1F3F5", "#FDE2E1", "#FFF3D6", "#FFFAC2", "#DDF4E4", "#D5F2F2", "#DDEBFB", "#ECE3FA", "#FBE1EF",
            "#000000", "#6B7280", "#9B1C1C", "#C2410C", "#8A5300", "#17643A", "#0E7490", "#174EA6", "#5B2A9D", "#9D174D",
            "#A52A2A", "#FF0000", "#FFA500", "#FFFF00", "#00FF00", "#00FFFF", "#1E90FF", "#0000FF", "#800080", "#FF00FF"
        ];

        public string RuleName { get; set { SetProperty(ref field, value); Changed(); } } = string.Empty;
        public string Background { get; set { SetProperty(ref field, value); Changed(); } } = DefaultBackground;
        public string Foreground { get; set { SetProperty(ref field, value); Changed(); } } = DefaultForeground;
        public bool IsBold { get; set { SetProperty(ref field, value); Changed(); } }
        public bool IsItalic { get; set { SetProperty(ref field, value); Changed(); } }

        public bool IsEditMode { get; private set { SetProperty(ref field, value); OnPropertyChanged(nameof(Title)); } }
        public string Title => IsEditMode ? "Edit rule" : "New rule";

        /// <summary>Why the rule cannot be saved yet; empty when it can.</summary>
        public string Problem =>
            Filters.Count == 0 ? "Add a filter: the rule needs at least one"
            : Filters.Select(f => f.Problem).FirstOrDefault(p => p.Length > 0) is { } problem ? problem
            : !IsColor(Background) || !IsColor(Foreground) ? "Write the colors like #1A2B3C"
            : string.Empty;

        public bool CanSave => Problem.Length == 0;

        public ICommand SaveRuleCommand { get; }
        public ICommand CancelCommand { get; }
        public ICommand RemoveFilterCommand { get; }
        public ICommand SetBackgroundCommand { get; }
        public ICommand SetForegroundCommand { get; }

        /// <summary>Opens a rule in the editor.</summary>
        public void LoadRuleForEditing(ColorRule rule) => Fill(() =>
        {
            _editing = rule;
            IsEditMode = true;
            RuleName = rule.Name;
            Match = rule.Match;
            Background = rule.Format.BackgroundColor;
            Foreground = rule.Format.ForegroundColor;
            IsBold = rule.Format.IsBold;
            IsItalic = rule.Format.IsItalic;
            foreach (var condition in rule.Conditions) Add(RuleFilterViewModel.From(condition));
        });

        /// <summary>Leaves the editor ready for a new rule.</summary>
        public void Reset() => Fill(() =>
        {
            _editing = null;
            IsEditMode = false;
            RuleName = string.Empty;
            Match = ConditionMatch.All;
            Background = DefaultBackground;
            Foreground = DefaultForeground;
            IsBold = IsItalic = false;
        });

        /// <summary>The rule as it is now in the editor.</summary>
        public ColorRule Build()
        {
            var rule = new ColorRule
            {
                Id = _editing?.Id ?? 0,
                Priority = _editing?.Priority ?? 0,
                IsActive = _editing?.IsActive ?? true,
                Match = Match,
                Conditions = new ObservableCollection<ColorCondition>(Filters.Select(f => f.ToCondition())),
                Format = new ColorFormat(Background, Foreground, IsBold, IsItalic)
            };
            rule.Name = string.IsNullOrWhiteSpace(RuleName) ? rule.Summary : RuleName.Trim();
            return rule;
        }

        /// <summary>A second list of severities or facilities would contradict the first; the texts can be repeated.</summary>
        private bool CanAdd(RuleField field) => !Filters.Any(f => f.HasOptions && f.Field.Property == field.Property);

        private void Add(RuleFilterViewModel filter)
        {
            filter.PropertyChanged += (_, _) => Changed();
            Filters.Add(filter);
            Changed();
        }

        private void Fill(Action fill)
        {
            _loading = true;
            try
            {
                Filters.Clear();
                fill();
            }
            finally
            {
                _loading = false;
            }

            Changed();
        }

        private void Changed()
        {
            if (_loading) return;
            OnPropertyChanged(nameof(Problem));
            OnPropertyChanged(nameof(CanSave));
        }

        private static bool IsColor(string text)
        {
            try { return !string.IsNullOrWhiteSpace(text) && ColorConverter.ConvertFromString(text) is Color; }
            catch (FormatException) { return false; }
        }
    }
}
