using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogHmi.ViewModels
{
    /// <summary>
    /// View model of the main window: reception, the list of traces, and the view models of the other tabs.
    /// </summary>
    public class MainViewModel : ViewModelBase
    {
        private const int SearchLimit = 100_000;
        private const int FirstPage = 1_000;
        private const int OlderPage = 50_000;

        /// <summary>Traces of a service the list starts with: more would take long to arrive.</summary>
        private const int MaxServiceHistory = 20_000;

        private readonly SettingsService _settings;
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan StatusInterval = TimeSpan.FromSeconds(5);
        private const int PollLimit = 5_000;

        private readonly DatabaseService _database;
        private readonly CurrentStore _store;
        private readonly IDialogService _dialogs;
        private readonly SyslogListener _listener = new();
        private readonly SyslogMessageSender _sender = new();
        private readonly SyslogQueueManager _queue;
        private readonly RetentionService _retention;
        private readonly DispatcherTimer _timer;
        private bool _closed;
        private readonly CancellationTokenSource _importStop = new();
        private bool _importing;

        // Traces that arrive at the service
        private bool _polling;
        private DateTime _nextPoll;
        private DateTime _nextStatus;
        private long _lastId;
        private long _rulesVersion;
        private Task _loadingOlder = Task.CompletedTask;
        private int _load; // Number of the last load of the list: what was asked before it is old

        public MainViewModel(SettingsService settings, DatabaseService database, IDialogService dialogs, IServiceManager service = null)
        {
            _settings = settings;
            _database = database;
            _dialogs = dialogs;
            _queue = new SyslogQueueManager(database);
            _retention = new RetentionService(database);
            _listener.MessageReceived += _queue.EnqueueMessage;

            SelectedTcpPort = settings.Current.TcpPort;
            SelectedUdpPort = settings.Current.UdpPort;
            FilterViewModel.Load(settings.Current.Filter);

            _store = new CurrentStore(database);
            ConnectionViewModel = new ConnectionViewModel(settings, _store, dialogs) { Leaving = LeaveOwnTraces };
            ConnectionViewModel.Changed += async (_, _) => await ShowStoreAsync();
            ColorRuleViewModel = new ColorRuleViewModel(_store);
            Traces = new TraceListViewModel(FilterViewModel, ColorRuleViewModel, () => settings.Current.MaxVisibleMessages, true);
            SqlAnalysisViewModel = new SqlAnalysisViewModel(_store, ColorRuleViewModel, dialogs);
            ChatViewModel = new ChatViewModel(settings, _store);
            SettingsViewModel = new SettingsViewModel(settings, _store, dialogs, service, _retention);
            SettingsViewModel.Service.Installing += (_, _) => { if (IsListening) StopListening(); };

            StartListeningCommand = new RelayCommand(_ => StartListening(), _ => !IsListening && ConnectionViewModel.IsLocal);
            StopListeningCommand = new RelayCommand(_ => StopListening(), _ => IsListening);
            ClearMessagesCommand = new RelayCommand(_ => ClearView());
            SendRandomSyslogCommand = new AsyncRelayCommand(SendRandomAsync, () => IsListening);
            ExportCommand = new AsyncRelayCommand(ExportAsync, () => FilteredMessages.Count > 0);
            ImportCommand = new AsyncRelayCommand(ImportAsync);
            SearchStoredCommand = new AsyncRelayCommand(SearchStoredAsync);

            ChatViewModel.OpenQueryRequested += async (_, sql) => await OpenQueryAsync(sql);
            SettingsViewModel.StoredMessagesDeleted += (_, _) =>
            {
                ClearView();
                StoredCount = 0;
            };
            SettingsViewModel.ImportedDeleted += async (_, _) => await LoadStoredAsync();
            settings.Changed += (_, _) => _retention.Ask();

            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
            _timer.Tick += (_, _) => Refresh();
        }

        /// <summary>The list, live or paused.</summary>
        public TraceListViewModel Traces { get; }

        /// <summary>Traces loaded, newest first.</summary>
        public TraceList Messages => Traces.All;

        /// <summary>Traces that pass the filters.</summary>
        public TraceList FilteredMessages => Traces.Visible;

        /// <summary>Whose traces these are: of this application or of a service.</summary>
        public ConnectionViewModel ConnectionViewModel { get; }

        public FilterViewModel FilterViewModel { get; } = new();
        public ColorRuleViewModel ColorRuleViewModel { get; }
        public SqlAnalysisViewModel SqlAnalysisViewModel { get; }
        public ChatViewModel ChatViewModel { get; }
        public SettingsViewModel SettingsViewModel { get; }

        /// <summary>Index of the visible tab: 0 Messages, 1 Color Rules, 2 SQL Analysis, 3 AI Chat, 4 Settings.</summary>
        public int SelectedTab { get; set => SetProperty(ref field, value); }

        public bool IsListening { get; private set => SetProperty(ref field, value); }

        /// <summary>Traces received since the application, or the service it shows, started.</summary>
        public long TotalMessagesReceived { get; private set => SetProperty(ref field, value); }

        /// <summary>Traces in the database, also those that do not fit in the list.</summary>
        public long StoredCount { get; private set => SetProperty(ref field, value); }

        public string StatusMessage { get; private set => SetProperty(ref field, value); } = "Ready to start listening for syslog messages";

        /// <summary>A problem that makes traces be lost or not stored; empty when all is well.</summary>
        public string StorageWarning { get; private set => SetProperty(ref field, value); } = string.Empty;

        public int SelectedTcpPort
        {
            get;
            set
            {
                SetProperty(ref field, value);
                if (SettingsService.IsPort(value)) _settings.Current.TcpPort = value;
            }
        }

        public int SelectedUdpPort
        {
            get;
            set
            {
                SetProperty(ref field, value);
                if (SettingsService.IsPort(value)) _settings.Current.UdpPort = value;
            }
        }

        public ICommand StartListeningCommand { get; }
        public ICommand StopListeningCommand { get; }

        /// <summary>Empties the list. The stored traces stay.</summary>
        public ICommand ClearMessagesCommand { get; }

        public ICommand SendRandomSyslogCommand { get; }

        /// <summary>Exports the visible traces.</summary>
        public ICommand ExportCommand { get; }

        /// <summary>Stores the traces of a CSV file captured somewhere else.</summary>
        public ICommand ImportCommand { get; }

        /// <summary>Applies the filters to everything stored, in the SQL Analysis tab.</summary>
        public ICommand SearchStoredCommand { get; }

        /// <summary>Loads the last traces and, if the settings say so, starts listening.</summary>
        public async Task InitializeAsync()
        {
            _timer.Start();
            ConnectionViewModel.Resume();
            if (ConnectionViewModel.IsRemote) return;
            await LoadStoredAsync();
            if (_settings.Current.StartListeningOnLaunch && ConnectionViewModel.IsLocal) StartListening();
            await _loadingOlder;
        }

        /// <summary>Stops listening before going to a service. False if the user prefers to stay.</summary>
        private bool LeaveOwnTraces()
        {
            if (_importing)
            {
                StatusMessage = "Wait until the import ends";
                return false;
            }

            if (!IsListening) return true;
            if (!_dialogs.Confirm("Connect to a service", "This application is receiving traces. It will stop receiving while it shows those of the service.\n\nContinue?")) return false;
            StopListening();
            return true;
        }

        /// <summary>Changes everything on screen to the store in use.</summary>
        private async Task ShowStoreAsync()
        {
            _load++;
            (_lastId, _rulesVersion, _nextPoll, _nextStatus) = (0, -1, DateTime.MinValue, DateTime.MinValue);
            _queue.ClearUiQueue();
            Traces.Clear();
            SqlAnalysisViewModel.Reset();
            ChatViewModel.Reset();
            ColorRuleViewModel.Clear();
            (TotalMessagesReceived, StoredCount, StorageWarning) = (0, 0, string.Empty);
            if (ConnectionViewModel.IsRemote)
            {
                StatusMessage = $"Connecting to {_store.Place}...";
                _nextPoll = DateTime.MaxValue; // Not until the list is loaded
                _nextPoll = await LoadServiceAsync() ? DateTime.MinValue : DateTime.UtcNow + StatusInterval;
                return;
            }

            StatusMessage = "Traces of this computer. Press Start to receive";
            ColorRuleViewModel.Load(_database.GetAllColorRules());
            await LoadStoredAsync();
            await SettingsViewModel.RefreshUsageAsync();
        }

        /// <summary>Loads the rules and the last traces of the service. False if it has to be tried again.</summary>
        private async Task<bool> LoadServiceAsync()
        {
            var client = ConnectionViewModel.Client;
            try
            {
                var (status, rules) = await Task.Run(() => (client.GetStatus(), client.GetAllColorRules()));
                if (client != ConnectionViewModel.Client) return true;
                ColorRuleViewModel.Load(rules);
                ShowStatus(status);
                if (!await LoadStoredAsync()) return false;
                await SettingsViewModel.RefreshUsageAsync();
                return true;
            }
            catch (InvalidOperationException ex)
            {
                if (client == ConnectionViewModel.Client) ShowProblem(ex);
                return false;
            }
        }

        private void ShowStatus(ServiceStatus status)
        {
            TotalMessagesReceived = status.Received;
            StoredCount = status.Stored;
            _rulesVersion = status.Rules;
            _nextStatus = DateTime.UtcNow + StatusInterval;
            StorageWarning = string.IsNullOrEmpty(status.Problem) ? string.Empty : $"The service has a problem: {status.Problem}";
            if (StatusMessage.StartsWith("Connecting", StringComparison.Ordinal))
                StatusMessage = $"Connected to {_store.Place}, " + (status.Listening ? $"which receives on TCP:{status.Tcp} and UDP:{status.Udp}" : "which is not receiving");
        }

        private void ShowProblem(Exception ex)
        {
            StatusMessage = $"Connecting to {_store.Place}..."; // Until it answers
            if (ex is ServiceException { Problem: ServiceProblem.Password or ServiceProblem.Certificate })
            {
                StorageWarning = ex.Message;
                if (ConnectionViewModel.Status == ex.Message) return;
                ConnectionViewModel.Status = ex.Message;
                ConnectionViewModel.IsOpen = true; // Only the user can solve it
                return;
            }

            StorageWarning = $"No connection, trying again: {ex.Message}";
        }

        /// <summary>Asks the service for what has arrived since the last time.</summary>
        private async Task PollAsync()
        {
            if (_polling || DateTime.UtcNow < _nextPoll) return;
            _polling = true;
            var (client, load, after, version) = (ConnectionViewModel.Client, _load, _lastId, _rulesVersion);
            var wait = PollInterval;
            try
            {
                if (version < 0) // The first load failed
                {
                    if (!await LoadServiceAsync()) wait = StatusInterval;
                    return;
                }

                var askStatus = StorageWarning.Length > 0 || DateTime.UtcNow >= _nextStatus;
                var (batch, status, rules) = await Task.Run(() =>
                {
                    var arrived = client.GetMessagesAfter(after, PollLimit);
                    var state = askStatus ? client.GetStatus() : null;
                    return (arrived, state, state != null && state.Rules != version ? client.GetAllColorRules() : null);
                });
                if (client != ConnectionViewModel.Client || load != _load || _closed) return;
                if (rules != null) ColorRuleViewModel.Load(rules);
                if (batch.Count > 0)
                {
                    _lastId = batch[0].Id;
                    TotalMessagesReceived += batch.Count;
                    StoredCount += batch.Count;
                    Traces.Add(batch);
                }

                if (status != null) ShowStatus(status);
                if (batch.Count == PollLimit) wait = TimeSpan.Zero;
            }
            catch (InvalidOperationException ex)
            {
                wait = StatusInterval;
                if (client == ConnectionViewModel.Client && !_closed) ShowProblem(ex);
            }
            finally
            {
                _polling = false;
                if (client == ConnectionViewModel.Client) _nextPoll = DateTime.UtcNow + wait;
            }
        }

        /// <summary>Goes on loading, in blocks, while the first traces are already on screen.</summary>
        private async Task LoadOlderAsync(ITraceStore store, long id, int max, int load)
        {
            try
            {
                Task<List<SyslogMessage>> Read(long before, int count) => Task.Run(() => store.GetMessagesBefore(before, count));

                var left = max - FirstPage;
                for (var next = Read(id, Math.Min(OlderPage, left)); next != null;)
                {
                    var page = await next;
                    if (load != _load || _closed) return;
                    left -= page.Count;
                    // The next block is read while the window takes this one
                    next = page.Count == OlderPage && left > 0 ? Read(page[^1].Id, Math.Min(OlderPage, left)) : null;
                    Traces.AddOlder(page, next == null);
                }
            }
            catch (Exception ex)
            {
                if (load == _load && !_closed) StatusMessage = $"Could not load the older traces: {ex.Message}";
            }
        }

        /// <summary>Fills the list with the last stored traces: the first ones at once and the rest little by little.</summary>
        private async Task<bool> LoadStoredAsync()
        {
            var load = ++_load;
            try
            {
                var store = _store.Store;
                var (history, stored) = await Task.Run(() => (store.GetLastMessages(FirstPage), store.GetTotalMessageCount()));
                if (load != _load) return true; // Another load is on its way
                load = ++_load;
                _lastId = history.Count > 0 ? history[0].Id : 0;
                Traces.ReplaceAll(history);
                StoredCount = stored;
                var max = ConnectionViewModel.IsRemote ? Math.Min(MaxServiceHistory, _settings.Current.MaxVisibleMessages) : _settings.Current.MaxVisibleMessages;
                if (history.Count == FirstPage) _loadingOlder = LoadOlderAsync(store, history[^1].Id, max, load);
                return true;
            }
            catch (Exception ex)
            {
                if (load == _load) StatusMessage = $"Could not load the stored traces: {ex.Message}";
                if (load == _load) _rulesVersion = -1; // With a service, everything is loaded again
                return false;
            }
        }

        private void StartListening()
        {
            if (!SettingsService.IsPort(SelectedTcpPort) || !SettingsService.IsPort(SelectedUdpPort))
            {
                StatusMessage = "The ports must be between 1 and 65535";
                return;
            }

            try
            {
                _listener.Start(SelectedTcpPort, SelectedUdpPort, _settings.Current.LocalOnly);
                _queue.Start();
                IsListening = true;
                StatusMessage = $"Listening on TCP:{SelectedTcpPort} and UDP:{SelectedUdpPort}" + (_settings.Current.LocalOnly ? " (this computer only)" : "");
            }
            catch (InvalidOperationException ex)
            {
                SettingsViewModel.Service.Refresh();
                StatusMessage = SettingsViewModel.Service.State == ServiceState.Running
                    ? "The DilanSyslogHmi service is already receiving. To see its traces, press This computer, above, and connect to it"
                    : ex.Message;
            }
        }

        private void StopListening()
        {
            _listener.Stop();
            var saved = _queue.Stop();
            IsListening = false;
            Refresh();
            StatusMessage = saved ? "Stopped listening" : "Stopped listening, but some traces could not be saved";
        }

        /// <summary>Moves what has arrived to the list. Called by the timer.</summary>
        internal void Refresh()
        {
            Traces.Settle();
            _ = CleanAsync();
            if (ConnectionViewModel.IsRemote)
            {
                _ = PollAsync();
                return;
            }

            var batch = _queue.DequeueUiBatch();
            if (batch.Count > 0)
            {
                TotalMessagesReceived += batch.Count;
                StoredCount += batch.Count;
                Traces.Add(batch);
            }

            StorageWarning = _queue.DroppedCount > 0 ? $"{_queue.DroppedCount} traces lost: the disk cannot keep up or is failing"
                : _queue.LastError is { } error ? $"The traces are not being saved, trying again: {error}"
                : _retention.Problem;
        }

        /// <summary>Takes out the old traces of this application, if it is time to. It runs apart.</summary>
        private async Task CleanAsync()
        {
            if (await _retention.RunIfDueAsync(_settings.Current.Storage) is not { Removed: > 0 } report || _closed || ConnectionViewModel.IsRemote) return;
            StoredCount -= report.Removed;
            StatusMessage = $"{report.Removed:N0} old traces left the database" +
                (report.Archives > 0 ? $" and were saved to {RetentionService.ArchiveFolder(_settings.Current.Storage)}" : "");
        }

        private void ClearView()
        {
            _load++; // The older ones that were loading are not wanted any more
            _queue.ClearUiQueue();
            Traces.Clear();
            StatusMessage = "List cleared. The stored traces are still in the database";
        }

        private async Task SendRandomAsync()
        {
            var port = SelectedUdpPort;
            try
            {
                await Task.Run(() =>
                {
                    for (var i = 0; i < 100; i++) _sender.SendRandomSyslogMessage("127.0.0.1", port);
                });
                StatusMessage = "100 random syslog messages sent";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Could not send the test traces: {ex.Message}";
            }
        }

        private async Task ExportAsync()
        {
            if (_dialogs.AskExportFile(ExportService.MessageFilter) is not var (path, format)) return;
            var messages = FilteredMessages.ToList();
            try
            {
                await Task.Run(() => ExportService.Export(messages, path, format));
                StatusMessage = $"{messages.Count} traces exported to {path}";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Could not export: {ex.Message}";
            }
        }

        private async Task ImportAsync()
        {
            if (_dialogs.AskImportFile() is not { } path) return;
            var source = Path.GetFileName(path);
            var store = _store.Store;
            _importing = true;
            try
            {
                if (await Task.Run(() => store.HasImport(source)) &&
                    !_dialogs.Confirm("Import traces", $"{source} was already imported. Its traces will be there twice.\n\nImport it again?")) return;

                StatusMessage = $"Importing {source}...";
                var result = await Task.Run(() => store.Import(path, source, _importStop.Token));
                if (_closed || store != _store.Store) return;
                await LoadStoredAsync();
                StatusMessage = $"{result}, from {source}";
            }
            catch (OperationCanceledException) { } // The application is closing
            catch (Exception ex)
            {
                StatusMessage = $"Nothing was imported: {ex.Message}";
            }
            finally
            {
                _importing = false;
            }
        }

        private Task SearchStoredAsync() => OpenQueryAsync(FilterViewModel.ToSql(SearchLimit));

        private Task OpenQueryAsync(string sql)
        {
            SqlAnalysisViewModel.QueryText = sql;
            SelectedTab = 2;
            return SqlAnalysisViewModel.ExecuteQueryAsync();
        }

        /// <summary>Saves the settings and what is waiting, and closes everything. Returns false if some trace was not saved.</summary>
        public bool Shutdown()
        {
            if (_closed) return true;
            _closed = true;
            _timer.Stop();
            ChatViewModel.Cancel();
            _importStop.Cancel();
            _listener.Stop();
            var saved = _queue.Stop();
            _retention.Stop();

            var current = _settings.Current;
            current.Filter = FilterViewModel.Save();
            try { _settings.Save(); }
            catch (Exception ex) { Debug.WriteLine($"Settings not saved: {ex.Message}"); }

            ConnectionViewModel.Client?.Dispose();
            _database.Dispose();
            return saved;
        }
    }
}
