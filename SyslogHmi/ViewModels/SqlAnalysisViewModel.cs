using System;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogHmi.ViewModels
{
    /// <summary>
    /// SQL over everything stored. Complete traces are shown like in the Messages tab; any other result
    /// (counts, groups, a few columns) as a table.
    /// </summary>
    public class SqlAnalysisViewModel : ViewModelBase
    {
        private const int MaxRows = 100_000;
        private const string DefaultQuery = "SELECT * FROM SyslogMessages ORDER BY Id DESC LIMIT 100";

        private readonly ITraceStore _database;
        private readonly IDialogService _dialogs;
        private CancellationTokenSource _running;
        private QueryResult _result;

        public SqlAnalysisViewModel(ITraceStore database, ColorRuleViewModel colorRules, IDialogService dialogs)
        {
            _database = database;
            _dialogs = dialogs;
            ColorRuleViewModel = colorRules;

            ExecuteQueryCommand = new RelayCommand(async void (_) => await ExecuteQueryAsync(), _ => !IsExecuting);
            CancelQueryCommand = new RelayCommand(_ => _running?.Cancel(), _ => IsExecuting);
            ClearResultsCommand = new RelayCommand(_ => Clear("Results cleared"));
            ResetQueryCommand = new RelayCommand(_ => QueryText = DefaultQuery);
            UseExampleCommand = new RelayCommand(sql => QueryText = (string)sql);
            ExportCommand = new AsyncRelayCommand(ExportAsync, () => ResultCount > 0);

            Traces = new TraceListViewModel(FilterViewModel, colorRules, () => MaxRows, false);
        }

        /// <summary>The SQL of the database the queries go to.</summary>
        public string Dialect { get; set => SetProperty(ref field, value); } = "SQLite";

        /// <summary>The result, when it is a list of traces.</summary>
        public TraceListViewModel Traces { get; }

        public TraceList Messages => Traces.All;

        /// <summary>Traces that pass the filters.</summary>
        public TraceList FilteredMessages => Traces.Visible;
        public FilterViewModel FilterViewModel { get; } = new();
        public ColorRuleViewModel ColorRuleViewModel { get; }

        /// <summary>Rows of a result that is not a list of traces; null when it is.</summary>
        public DataView Table
        {
            get;
            private set
            {
                SetProperty(ref field, value);
                OnPropertyChanged(nameof(IsTable));
            }
        }

        public bool IsTable => Table != null;

        public string QueryText { get; set => SetProperty(ref field, value); } = DefaultQuery;
        public string StatusMessage { get; private set => SetProperty(ref field, value); } = "Ready";
        public int ResultCount { get; private set => SetProperty(ref field, value); }
        public bool IsExecuting { get; private set => SetProperty(ref field, value); }

        public ICommand ExecuteQueryCommand { get; }
        public ICommand CancelQueryCommand { get; }
        public ICommand ClearResultsCommand { get; }
        public ICommand ResetQueryCommand { get; }
        public ICommand UseExampleCommand { get; }
        public ICommand ExportCommand { get; }

        /// <summary>Queries to start from.</summary>
        public static (string Name, string Sql)[] ExampleQueries { get; } =
        [
            ("Last 100 traces", DefaultQuery),
            ("Errors of the last hour", "SELECT * FROM SyslogMessages\nWHERE Severity BETWEEN 0 AND 3\n  AND ReceivedTime >= strftime('%Y-%m-%dT%H:%M:%S', 'now', '-1 hour')\nORDER BY Id DESC"),
            ("Traces by severity", "SELECT SeverityName, COUNT(*) AS Traces FROM SyslogMessages\nGROUP BY Severity ORDER BY Severity"),
            ("Hosts with most errors", "SELECT Hostname, COUNT(*) AS Errors FROM SyslogMessages\nWHERE Severity BETWEEN 0 AND 3\nGROUP BY Hostname ORDER BY Errors DESC LIMIT 20"),
            ("Traces per hour (UTC)", "SELECT substr(ReceivedTime, 1, 13) AS Hour, COUNT(*) AS Traces FROM SyslogMessages\nGROUP BY Hour ORDER BY Hour DESC LIMIT 48"),
            ("Most repeated messages", "SELECT Message, COUNT(*) AS Times FROM SyslogMessages\nGROUP BY Message ORDER BY Times DESC LIMIT 50")
        ];

        /// <summary>The examples, for the menu.</summary>
        public object Examples { get; } = ExampleQueries.Select(e => new { e.Name, e.Sql }).ToList();

        public async Task ExecuteQueryAsync()
        {
            if (IsExecuting) return;
            IsExecuting = true;
            StatusMessage = "Running the query...";
            using var running = _running = new CancellationTokenSource();
            try
            {
                var sql = QueryText;
                var (result, messages, table) = await Task.Run(() =>
                {
                    var rows = _database.ExecuteQuery(sql, MaxRows, running.Token);
                    var traces = DatabaseService.ToMessages(rows);
                    return (rows, traces, traces == null ? ToTable(rows) : null);
                });

                running.Token.ThrowIfCancellationRequested(); // The store may have changed meanwhile
                _result = result;
                Table = table;
                Traces.ReplaceAll(messages ?? []);
                ResultCount = result.Rows.Count;
                StatusMessage = result.Truncated ? $"First {MaxRows} rows. Add a filter to see the rest" : $"{ResultCount} rows";
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "Query cancelled";
            }
            catch (InvalidOperationException ex)
            {
                StatusMessage = $"Error: {ex.Message}";
            }
            finally
            {
                _running = null;
                IsExecuting = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }

        private static DataView ToTable(QueryResult result)
        {
            var table = new DataTable();
            foreach (var column in result.Columns)
            {
                // Two columns may have the same name, and a table does not take it
                var name = string.IsNullOrEmpty(column) ? "Column" : column;
                for (var i = 2; table.Columns.Contains(name); i++) name = $"{column} ({i})";
                table.Columns.Add(name, typeof(object));
            }

            foreach (var row in result.Rows) table.Rows.Add(row);
            return table.DefaultView;
        }

        /// <summary>The results are from another store.</summary>
        public void Reset()
        {
            _running?.Cancel();
            Clear("Ready");
        }

        private void Clear(string status)
        {
            _result = null;
            Table = null;
            Traces.Clear();
            ResultCount = 0;
            StatusMessage = status;
        }

        /// <summary>Exports what is seen: the traces that pass the filters, or the table.</summary>
        private async Task ExportAsync()
        {
            var table = IsTable ? _result : null;
            var messages = FilteredMessages.ToList();
            if (_dialogs.AskExportFile(table != null ? ExportService.TableFilter : ExportService.MessageFilter) is not var (path, format)) return;
            try
            {
                await Task.Run(() =>
                {
                    if (table != null) ExportService.Export(table, path, format);
                    else ExportService.Export(messages, path, format);
                });
                StatusMessage = $"{table?.Rows.Count ?? messages.Count} rows exported to {path}";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Could not export: {ex.Message}";
            }
        }
    }
}
