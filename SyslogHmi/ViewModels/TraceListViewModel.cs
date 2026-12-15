using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using SyslogHmi.Models;

namespace SyslogHmi.ViewModels
{
    /// <summary>
    /// A list of traces with its filters, its order and the selected one. It has two modes: live, with the last
    /// traces always on top, and paused, where nothing moves and what arrives waits to be shown.
    /// </summary>
    public sealed class TraceListViewModel : ViewModelBase
    {
        private const int OnePart = 10_000;
        private readonly FilterViewModel _filter;
        private readonly Func<int> _max;
        private readonly TraceList _waiting = new();
        private Func<SyslogMessage, object> _order;
        private bool _descending;
        private int _change; // Number of the last change of the whole list: a slower one that ends later is old
        private bool _moving;
        private bool _loading;

        /// <param name="max">Most traces kept.</param>
        /// <param name="canFollow">New traces arrive to this list. Otherwise it is always paused.</param>
        public TraceListViewModel(FilterViewModel filter, ColorRuleViewModel rules, Func<int> max, bool canFollow)
        {
            _filter = filter;
            _max = max;
            Rows = new TraceRows(Visible, rules.Paint);
            CanFollow = canFollow; // Before IsLive, which needs it
            IsLive = canFollow;
            filter.FiltersChanged += async (_, _) => await ArrangeAsync();
            rules.RuleChanged += (_, _) => Rows.Repaint();
            ToggleLiveCommand = new RelayCommand(_ => IsLive = !IsLive, _ => CanFollow);
            ShowNewCommand = new AsyncRelayCommand(ShowNewAsync); // Its button is only there when there are new ones

            // Windows only looks at which buttons are enabled after a click or a key, and traces arrive without them
            var empty = true;
            Visible.PropertyChanged += (_, _) =>
            {
                if (empty == (Visible.Count == 0)) return;
                empty = !empty;
                CommandManager.InvalidateRequerySuggested();
            };
        }

        /// <summary>The rows have moved down this many places, and the window has to follow them.</summary>
        public event EventHandler<int> Moved;

        /// <summary>The selected trace is in another place, and the window has to go there.</summary>
        public event EventHandler SelectedMoved;

        /// <summary>Every trace loaded, newest first.</summary>
        public TraceList All { get; } = new();

        /// <summary>The ones that pass the filters, in the order of the list.</summary>
        public TraceList Visible { get; } = new();

        /// <summary><see cref="Visible"/>, for the grid.</summary>
        public TraceRows Rows { get; }

        public bool CanFollow { get; }

        /// <summary>The last traces are always in view. Choosing a trace, moving the list or sorting it stops it.</summary>
        public bool IsLive
        {
            get;
            set
            {
                if (field == value || !CanFollow) return;
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsPaused));
                if (value) ShowLast();
            }
        }

        public bool IsPaused
        {
            get => !IsLive;
            set => IsLive = !value;
        }

        /// <summary>Traces that pass the filters and wait because the list is paused.</summary>
        public int NewCount { get; private set => SetProperty(ref field, value); }

        /// <summary>A long list is being sorted.</summary>
        public bool IsSorting { get; private set => SetProperty(ref field, value); }

        public bool IsSorted => _order != null;

        /// <summary>The selected row of the grid.</summary>
        public TraceRow SelectedRow
        {
            get;
            set
            {
                if (_moving) return; // The grid drops its selection while the rows change
                field = value;
                OnPropertyChanged();
                Selected = value?.Trace;
            }
        }

        /// <summary>The trace of the detail. Choosing one pauses the list.</summary>
        public SyslogMessage Selected
        {
            get;
            private set
            {
                if (value != null) IsLive = false;
                SetProperty(ref field, value);
                OnPropertyChanged(nameof(Detail));
            }
        }

        public string Detail => Selected?.Message ?? string.Empty;

        /// <summary>From live to paused and back.</summary>
        public ICommand ToggleLiveCommand { get; }

        /// <summary>Puts on top the traces that were waiting, without moving what is on screen.</summary>
        public ICommand ShowNewCommand { get; }

        /// <summary>Selects a trace of the list.</summary>
        public void Select(SyslogMessage trace)
        {
            var index = Visible.IndexOf(trace);
            Rows.Update(true);
            SelectedRow = index < 0 ? null : Rows[index];
        }

        /// <summary>New traces, newest first.</summary>
        public void Add(IReadOnlyList<SyslogMessage> traces)
        {
            if (traces.Count == 0) return;
            All.Prepend(traces);
            All.TrimTo(_max());
            var passing = Passing(traces);
            if (IsLive)
            {
                Visible.Prepend(passing);
                Visible.TrimTo(_max());
                Rows.Update(false);
                return;
            }

            _waiting.Prepend(passing);
            _waiting.TrimTo(_max());
            NewCount = _waiting.Count;
        }

        /// <summary>Traces older than the ones it has, newest first.</summary>
        /// <param name="last">No more are coming.</param>
        public void AddOlder(IReadOnlyList<SyslogMessage> traces, bool last)
        {
            _loading = !last;
            traces = traces.Take(Math.Max(0, _max() - All.Count)).ToList();
            All.Append(traces);
            if (IsSorted)
            {
                if (last) _ = ArrangeAsync();
                return;
            }

            Visible.Append(Passing(traces)); // They go to the end: nothing on screen moves
            Rows.Update(last);
        }

        /// <summary>Changes the whole content.</summary>
        public void ReplaceAll(IReadOnlyList<SyslogMessage> traces)
        {
            _change++;
            _loading = IsSorting = false;
            SelectedRow = null;
            _order = null;
            OnPropertyChanged(nameof(IsSorted));
            Wait(false);
            All.ReplaceAll(traces);
            Visible.ReplaceAll(Passing(traces));
            Rows.Update(true);
            IsLive = true;
        }

        public void Clear() => ReplaceAll([]);

        /// <summary>Called from time to time: tells the grid the rows it does not know about, when nobody is choosing one.</summary>
        public void Settle()
        {
            if (!IsLive) Rows.Update(!_loading);
        }

        /// <summary>Sorts by a property of the trace; null goes back to the newest first. It pauses the list.</summary>
        public Task SortAsync(string property, bool descending)
        {
            IsLive = false;
            (_order, _descending) = (Key(property), descending);
            OnPropertyChanged(nameof(IsSorted));
            return ArrangeAsync();
        }

        private void ShowLast()
        {
            SelectedRow = null;
            var sorted = IsSorted;
            _order = null;
            OnPropertyChanged(nameof(IsSorted));
            if (sorted)
            {
                _ = ArrangeAsync();
                return;
            }

            Visible.Prepend(_waiting);
            Visible.TrimTo(_max());
            Wait(false);
            Rows.Update(false);
        }

        private async Task ShowNewAsync()
        {
            if (IsSorted)
            {
                await ArrangeAsync();
                return;
            }

            var count = _waiting.Count;
            Change(() =>
            {
                Visible.Prepend(_waiting);
                Visible.TrimTo(Math.Max(_max(), Visible.IndexOf(Selected) + 1)); // The selected one stays, even if it is too old
            });
            Wait(false);
            Moved?.Invoke(this, count);
        }

        /// <summary>Applies the filters and the order to everything loaded.</summary>
        private async Task ArrangeAsync()
        {
            var change = ++_change;
            var traces = Passing(All);
            Wait(false); // They are already among the loaded ones
            if (_order is { } order)
            {
                var descending = _descending;
                IsSorting = true;
                traces = await Task.Run(() => Sort(traces, order, descending));
                if (change != _change) return;
            }

            IsSorting = false;
            var selected = Selected;
            Change(() => Visible.ReplaceAll(traces));
            if (selected != null && Selected != null) SelectedMoved?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Changes the rows and leaves selected the same trace, wherever it is now.</summary>
        private void Change(Action change)
        {
            var selected = Selected;
            _moving = true;
            try
            {
                change();
                Rows.Update(true);
            }
            finally
            {
                _moving = false;
            }

            if (selected == null) return;
            var index = Visible.IndexOf(selected);
            SelectedRow = index < 0 ? null : Rows[index];
        }

        private void Wait(bool keep)
        {
            if (!keep) _waiting.Clear();
            NewCount = _waiting.Count;
        }

        private static List<SyslogMessage> Sort(List<SyslogMessage> traces, Func<SyslogMessage, object> key, bool descending)
        {
            var comparer = Comparer<object>.Create((a, b) => a is string x && b is string y ? string.Compare(x, y, StringComparison.OrdinalIgnoreCase) : Comparer<object>.Default.Compare(a, b));
            return (descending ? traces.OrderByDescending(key, comparer) : traces.OrderBy(key, comparer)).ToList();
        }

        private static Func<SyslogMessage, object> Key(string property) => property switch
        {
            nameof(SyslogMessage.Timestamp) => m => m.Timestamp,
            nameof(SyslogMessage.ReceivedTime) => m => m.ReceivedTime,
            nameof(SyslogMessage.Hostname) => m => m.Hostname,
            nameof(SyslogMessage.AppName) => m => m.AppName,
            nameof(SyslogMessage.ProcessId) => m => m.ProcessId,
            nameof(SyslogMessage.Severity) => m => (int)m.Severity,
            nameof(SyslogMessage.Facility) => m => (int)m.Facility,
            nameof(SyslogMessage.Source) => m => m.Source,
            nameof(SyslogMessage.Message) => m => m.Message,
            _ => null
        };

        /// <summary>The traces that pass the filters, in the same order. A long list is shared among the processors.</summary>
        private List<SyslogMessage> Passing(IReadOnlyList<SyslogMessage> traces)
        {
            var matches = _filter.Matcher;
            List<SyslogMessage> Part(int from)
            {
                var part = new List<SyslogMessage>();
                for (var i = from; i < Math.Min(from + OnePart, traces.Count); i++)
                    if (matches(traces[i])) part.Add(traces[i]);
                return part;
            }

            if (traces.Count <= OnePart) return Part(0);
            var parts = new List<SyslogMessage>[(traces.Count + OnePart - 1) / OnePart];
            Parallel.For(0, parts.Length, i => parts[i] = Part(i * OnePart));
            var all = new List<SyslogMessage>(parts.Sum(p => p.Count));
            foreach (var part in parts) all.AddRange(part);
            return all;
        }
    }
}
