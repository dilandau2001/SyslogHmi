using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Windows.Input;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogHmi.ViewModels
{
    /// <summary>
    /// The color rules, in order: the first one that matches a trace gives it its colors.
    /// </summary>
    public class ColorRuleViewModel : ViewModelBase
    {
        private readonly ITraceStore _database;

        public ColorRuleViewModel(ITraceStore database)
        {
            _database = database;
            foreach (var rule in database.GetAllColorRules()) ColorRules.Add(rule);

            NewRuleCommand = new RelayCommand(_ => NewRule());
            DeleteRuleCommand = new RelayCommand(rule => Delete((ColorRule)rule ?? SelectedRule), rule => (rule ?? SelectedRule) != null);
            DuplicateRuleCommand = new RelayCommand(rule => Duplicate((ColorRule)rule), rule => rule != null);
            MoveRuleUpCommand = new RelayCommand(rule => Move((ColorRule)rule, -1), rule => CanMove(rule as ColorRule, -1));
            MoveRuleDownCommand = new RelayCommand(rule => Move((ColorRule)rule, 1), rule => CanMove(rule as ColorRule, 1));
            ToggleRuleCommand = new RelayCommand(rule => Toggle((ColorRule)rule));

            FormViewModel.RuleSaved += (_, rule) => Save(rule);
            FormViewModel.Cancelled += (_, _) => NewRule();
            FormViewModel.Reset();
        }

        /// <summary>The colors of the traces have to be calculated again.</summary>
        public event EventHandler RuleChanged;

        public ObservableCollection<ColorRule> ColorRules { get; } = [];
        public ColorRuleFormViewModel FormViewModel { get; } = new();

        /// <summary>The rule open in the editor; null while a new one is written.</summary>
        public ColorRule SelectedRule
        {
            get;
            set
            {
                SetProperty(ref field, value);
                if (value != null) FormViewModel.LoadRuleForEditing(value);
            }
        }

        /// <summary>What went wrong with the last change; empty if nothing.</summary>
        public string Error { get; private set => SetProperty(ref field, value); } = string.Empty;

        public ICommand NewRuleCommand { get; }
        public ICommand DeleteRuleCommand { get; }
        public ICommand DuplicateRuleCommand { get; }
        public ICommand MoveRuleUpCommand { get; }
        public ICommand MoveRuleDownCommand { get; }
        public ICommand ToggleRuleCommand { get; }

        /// <summary>The first rule that matches the trace, or null.</summary>
        public ColorRule GetApplicableRule(SyslogMessage message) => RulePainter.Find(ColorRules, message);

        /// <summary>Gives each trace the colors of its rule.</summary>
        public void Paint(IEnumerable<SyslogMessage> messages)
        {
            RulePainter.Paint(ColorRules, messages);
        }

        /// <summary>Shows the rules of another store, or those another program has changed.</summary>
        public void Load(IReadOnlyList<ColorRule> rules)
        {
            if (Content(rules) == Content(ColorRules)) return;
            ColorRules.Clear(); // What is being written in the editor stays
            foreach (var rule in rules) ColorRules.Add(rule);
            Error = string.Empty;
            RuleChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Empties the list and the editor, before showing the rules of another store.</summary>
        public void Clear()
        {
            ColorRules.Clear();
            Error = string.Empty;
            NewRule();
        }

        private static string Content(IEnumerable<ColorRule> rules) => JsonSerializer.Serialize(rules.Select(RuleDto.From));

        private void NewRule()
        {
            SelectedRule = null;
            FormViewModel.Reset();
        }

        private void Save(ColorRule rule) => Change(() =>
        {
            var index = rule.Id == 0 ? -1 : ColorRules.ToList().FindIndex(r => r.Id == rule.Id);
            if (index < 0) rule.Priority = ColorRules.Count;
            _database.SaveColorRule(rule);
            if (index < 0) ColorRules.Add(rule);
            else ColorRules[index] = rule;
            SelectedRule = rule;
        });

        private void Delete(ColorRule rule) => Change(() =>
        {
            _database.DeleteColorRule(rule.Id);
            var open = SelectedRule == rule;
            ColorRules.Remove(rule);
            SavePriorities();
            if (open) NewRule();
        });

        private void Duplicate(ColorRule rule) => Change(() =>
        {
            var copy = new ColorRule
            {
                Name = rule.Name + " (copy)",
                IsActive = rule.IsActive,
                Format = rule.Format.Clone(),
                Match = rule.Match,
                Conditions = new ObservableCollection<ColorCondition>(rule.Conditions)
            };
            ColorRules.Insert(ColorRules.IndexOf(rule) + 1, copy);
            SavePriorities();
            SelectedRule = copy;
        });

        private void Toggle(ColorRule rule) => Change(() =>
        {
            _database.SaveColorRule(rule); // The switch already changed IsActive
            if (SelectedRule == rule) FormViewModel.LoadRuleForEditing(rule);
        });

        private bool CanMove(ColorRule rule, int step)
        {
            var index = rule == null ? -1 : ColorRules.IndexOf(rule);
            return index >= 0 && index + step >= 0 && index + step < ColorRules.Count;
        }

        private void Move(ColorRule rule, int step)
        {
            if (!CanMove(rule, step)) return;
            Change(() =>
            {
                var index = ColorRules.IndexOf(rule);
                ColorRules.Move(index, index + step);
                SavePriorities();
            });
        }

        /// <summary>Stores the order. In 1.0.0 it was only kept in memory and was lost on closing.</summary>
        private void SavePriorities()
        {
            for (var i = 0; i < ColorRules.Count; i++)
            {
                ColorRules[i].Priority = i;
                if (ColorRules[i].Id == 0) _database.SaveColorRule(ColorRules[i]);
            }

            _database.SaveColorRuleOrder(ColorRules.Select(r => r.Id).ToList());
        }

        private void Change(Action action)
        {
            try
            {
                action();
                Error = string.Empty;
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ServiceException)
            {
                Error = $"The change could not be stored: {ex.Message}";
            }

            RuleChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
