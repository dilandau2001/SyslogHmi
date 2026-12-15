using System;
using System.Windows.Input;
using SyslogHmi.Services;

namespace SyslogHmi.ViewModels
{
    /// <summary>
    /// A tab of traces with its own filters: the live one of a Show in tab box, or the results of the analysis.
    /// </summary>
    public sealed class TraceTabViewModel : ViewModelBase
    {
        /// <summary>Traces that can wait between two refreshes of the window.</summary>
        private const int OutputSize = 500_000;

        public TraceTabViewModel(string title, FilterViewModel filter, ColorRuleViewModel rules, Func<int> max = null, bool isResult = false)
        {
            Title = title;
            FilterViewModel = filter;
            IsResult = isResult;
            Traces = new TraceListViewModel(filter, rules, max ?? (() => Keep), !isResult);
        }

        /// <summary>Most traces the list keeps: the Keep of its box.</summary>
        public int Keep { get; set; } = 100_000;

        /// <summary>A tab of the analysis, filled by Run, not live.</summary>
        public bool IsResult { get; }

        public string Title { get; set => SetProperty(ref field, value); }

        /// <summary>The box of the pipeline; empty if the pipeline has none for this tab.</summary>
        public string NodeId { get; set; } = string.Empty;

        public FilterViewModel FilterViewModel { get; }
        public TraceListViewModel Traces { get; }

        /// <summary>Traces loaded, newest first.</summary>
        public TraceList Messages => Traces.All;

        /// <summary>Traces that pass the filters.</summary>
        public TraceList FilteredMessages => Traces.Visible;

        /// <summary>Where the pipeline of this application leaves the traces of the tab.</summary>
        internal TabOutput Output { get; private set; }

        /// <summary>Number of the last trace taken, from <see cref="Output"/> or from the tab of a service.</summary>
        internal long Seen { get; set; }

        /// <summary>Of the tab of a service: when it changes, its numbers started again.</summary>
        internal string Epoch { get; set; } = string.Empty;

        public ICommand ExportCommand { get; internal set; }
        public ICommand ImportCommand { get; internal set; }
        public ICommand SearchStoredCommand { get; internal set; }

        /// <summary>A new place for the traces of a new pipeline; what was waiting in the old one is taken first.</summary>
        internal TabOutput NewOutput()
        {
            Output = new TabOutput(NodeId, Title, OutputSize);
            Seen = 0;
            return Output;
        }

        internal void Disconnect()
        {
            Output = null;
            Seen = 0;
        }
    }
}
