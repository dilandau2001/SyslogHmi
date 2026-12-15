using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogHmi.ViewModels
{
    /// <summary>
    /// Filters of a list of traces: text, severities, facilities and range of dates.
    /// </summary>
    public class FilterViewModel : ViewModelBase
    {
        private string[] _hosts = [];
        private string[] _apps = [];
        private string[] _messages = [];
        private bool _suspended;
        private Func<SyslogMessage, bool> _matcher;

        public FilterViewModel()
        {
            ClearFiltersCommand = new RelayCommand(_ => Change(Clear));
            SelectAllFacilitiesCommand = new RelayCommand(_ => Change(() => Check(FacilityOptions, false)));

            SeverityOptions = SeverityOptionViewModel.Severities(true);
            FacilityOptions = SeverityOptionViewModel.Facilities(false);

            foreach (var option in SeverityOptions) option.PropertyChanged += (_, _) => Notify();
            foreach (var option in FacilityOptions)
                option.PropertyChanged += (_, _) =>
                {
                    OnPropertyChanged(nameof(FacilitySummary));
                    Notify();
                };
        }

        /// <summary>Raised when the visible traces have to be calculated again.</summary>
        public event EventHandler FiltersChanged;

        /// <summary>Texts of the hostname, one per line. Any of them is enough.</summary>
        public string HostnameFilter
        {
            get;
            set { if (SetText(ref field, value, ref _hosts)) OnPropertyChanged(); }
        } = string.Empty;

        /// <summary>Texts of the application name, one per line. Any of them is enough.</summary>
        public string AppNameFilter
        {
            get;
            set { if (SetText(ref field, value, ref _apps)) OnPropertyChanged(); }
        } = string.Empty;

        /// <summary>Texts of the message, one per line. Any of them is enough.</summary>
        public string MessageFilter
        {
            get;
            set { if (SetText(ref field, value, ref _messages)) OnPropertyChanged(); }
        } = string.Empty;

        /// <summary>First day, in local time.</summary>
        public DateTime? StartTime
        {
            get;
            set
            {
                SetProperty(ref field, value);
                if (EndTime < value) EndTime = value;
                Notify();
            }
        }

        /// <summary>Last day, in local time.</summary>
        public DateTime? EndTime
        {
            get;
            set
            {
                // An end before the start would hide everything
                SetProperty(ref field, value < StartTime ? StartTime : value);
                Notify();
            }
        }

        public int StartHour { get; set { SetProperty(ref field, value); Notify(); } }
        public int StartMinute { get; set { SetProperty(ref field, value); Notify(); } }
        public int EndHour { get; set { SetProperty(ref field, value); Notify(); } } = 23;
        public int EndMinute { get; set { SetProperty(ref field, value); Notify(); } } = 59;

        public IReadOnlyList<int> Hours { get; } = Enumerable.Range(0, 24).ToList();
        public IReadOnlyList<int> Minutes { get; } = Enumerable.Range(0, 60).ToList();

        /// <summary>Severities; the unchecked ones are hidden.</summary>
        public ObservableCollection<SeverityOptionViewModel> SeverityOptions { get; }

        /// <summary>Facilities; with none checked all are shown.</summary>
        public ObservableCollection<SeverityOptionViewModel> FacilityOptions { get; }

        /// <summary>Text of the closed facility list.</summary>
        public string FacilitySummary
        {
            get
            {
                var names = FacilityOptions.Where(o => o.IsChecked).Select(o => o.Name).ToList();
                return names.Count switch
                {
                    0 => "All",
                    <= 3 => string.Join(", ", names),
                    _ => $"{names.Count} selected"
                };
            }
        }

        public ICommand ClearFiltersCommand { get; }

        /// <summary>Unchecks every facility, which shows them all.</summary>
        public ICommand SelectAllFacilitiesCommand { get; }

        /// <summary>True if the trace passes every filter.</summary>
        public bool MatchesFilters(SyslogMessage message) => Matcher(message);

        /// <summary>
        /// The filters as they are now, ready for a million traces: it does not look at the options again, and several
        /// threads can use it.
        /// </summary>
        public Func<SyslogMessage, bool> Matcher
        {
            get
            {
                if (_matcher != null) return _matcher;
                var (hosts, apps, messages, start, end) = (_hosts, _apps, _messages, StartUtc, EndUtc);
                var severities = ~Bits(SeverityOptions.Where(o => !o.IsChecked));
                var facilities = Bits(FacilityOptions.Where(o => o.IsChecked));
                if (facilities == 0) facilities = ulong.MaxValue;
                return _matcher = m =>
                    (severities & Bit((int)m.Severity)) != 0 && (facilities & Bit((int)m.Facility)) != 0 &&
                    !(m.Timestamp < start) && !(m.Timestamp >= end) &&
                    Any(hosts, m.Hostname) && Any(apps, m.AppName) && Any(messages, m.Message);
            }
        }

        private static ulong Bits(IEnumerable<SeverityOptionViewModel> options) => options.Aggregate(0UL, (bits, option) => bits | Bit(option.Tag));

        /// <summary>One bit for each severity or facility; the unknown one is -1.</summary>
        private static ulong Bit(int value) => 1UL << (value + 1);

        /// <summary>The same filters as a query over everything stored, not only what is loaded in the list.</summary>
        public string ToSql(int limit) => new TraceFilter
        {
            Hosts = _hosts,
            Apps = _apps,
            Messages = _messages,
            HiddenSeverities = SeverityOptions.Where(o => !o.IsChecked).Select(o => o.Tag).ToList(),
            Facilities = FacilityOptions.Where(o => o.IsChecked).Select(o => o.Tag).ToList(),
            FromUtc = StartUtc,
            ToUtc = EndUtc
        }.ToSql(limit);

        /// <summary>Puts the filters of the last run.</summary>
        public void Load(FilterSettings settings) => Change(() =>
        {
            HostnameFilter = settings.Hostname;
            AppNameFilter = settings.AppName;
            MessageFilter = settings.Message;
            foreach (var option in SeverityOptions) option.IsChecked = !settings.HiddenSeverities.Contains(option.Tag);
            foreach (var option in FacilityOptions) option.IsChecked = settings.Facilities.Contains(option.Tag);
        });

        /// <summary>The filters, to keep them for the next run.</summary>
        public FilterSettings Save() => new()
        {
            Hostname = HostnameFilter,
            AppName = AppNameFilter,
            Message = MessageFilter,
            HiddenSeverities = SeverityOptions.Where(o => !o.IsChecked).Select(o => o.Tag).ToList(),
            Facilities = FacilityOptions.Where(o => o.IsChecked).Select(o => o.Tag).ToList()
        };

        private DateTime? StartUtc => StartTime?.Date.AddHours(StartHour).AddMinutes(StartMinute).ToUniversalTime();

        /// <summary>The minute chosen as the end is included.</summary>
        private DateTime? EndUtc => EndTime?.Date.AddHours(EndHour).AddMinutes(EndMinute + 1).ToUniversalTime();

        private void Clear()
        {
            HostnameFilter = AppNameFilter = MessageFilter = string.Empty;
            StartTime = EndTime = null;
            StartHour = StartMinute = 0;
            EndHour = 23;
            EndMinute = 59;
            Check(SeverityOptions, true);
            Check(FacilityOptions, false);
        }

        private static void Check(IEnumerable<SeverityOptionViewModel> options, bool value)
        {
            foreach (var option in options) option.IsChecked = value;
        }

        /// <summary>Several changes with a single notification: each one goes through all the loaded traces.</summary>
        private void Change(Action action)
        {
            _suspended = true;
            try { action(); }
            finally { _suspended = false; }
            Notify();
        }

        private void Notify()
        {
            _matcher = null;
            if (!_suspended) FiltersChanged?.Invoke(this, EventArgs.Empty);
        }

        private bool SetText(ref string field, string value, ref string[] lines)
        {
            value ??= string.Empty;
            if (field == value) return false;
            field = value;
            lines = value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Notify();
            return true;
        }

        private static bool Any(string[] lines, string value)
        {
            if (lines.Length == 0) return true;
            if (value == null) return false;
            foreach (var line in lines)
                if (value.Contains(line, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }
}
