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
    /// <summary>What a tab of the main window shows.</summary>
    public enum PageKind { Traces, Pipeline, AnalysisPipeline, ColorRules, Sql, Chat, Settings }

    /// <summary>A tab of the main window.</summary>
    public sealed class PageEntry(PageKind page, string title, string hint, TraceTabViewModel tab = null) : ViewModelBase
    {
        public PageKind Page { get; } = page;
        public TraceTabViewModel Tab { get; } = tab;
        public string Title => Tab?.Title ?? title;
        public string Hint { get; } = hint;

        /// <summary>What its place among the tabs is remembered by.</summary>
        internal string Key => Tab is { NodeId.Length: > 0 } ? Tab.NodeId : Page.ToString();

        internal void Renamed() => OnPropertyChanged(nameof(Title));
    }

    /// <summary>A database SQL Analysis and AI Chat can read.</summary>
    public sealed record QueryChoice(string Text, DatabaseOptions Database);

    /// <summary>
    /// View model of the main window: the two modes, Live and Analysis, their tabs, the reception and the analysis.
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
        private PipelineRunner _runner;
        private long _receivedBefore; // By the pipelines that already stopped
        private long _receivedSeen;
        private long _savedSeen;
        private readonly SyslogMessageSender _sender = new();
        private readonly SyslogQueueManager _queue;
        private readonly RetentionService _retention;
        private readonly DispatcherTimer _timer;
        private bool _closed;
        private readonly CancellationTokenSource _importStop = new();
        private bool _importing;
        private readonly QuerySource _querySource;
        private CancellationTokenSource _analysis;
        private readonly Dictionary<PipelineMode, PageKind?> _lastPage = new() { [PipelineMode.Live] = null, [PipelineMode.Analysis] = null };
        private TraceTabViewModel _lastLiveTab, _lastResultTab;
        private bool _syncing;

        // Traces that arrive at the service
        private bool _polling;
        private DateTime _nextPoll;
        private DateTime _nextStatus;
        private long _rulesVersion;
        private Task _loadingOlder = Task.CompletedTask;
        private int _load; // Number of the last load of the list: what was asked before it is old

        public MainViewModel(SettingsService settings, DatabaseService database, IDialogService dialogs, IServiceManager service = null)
        {
            _settings = settings;
            _database = database;
            _dialogs = dialogs;
            _queue = new SyslogQueueManager(database, false); // The tabs of the pipeline take the traces for the screen
            _retention = new RetentionService(database);

            FilterViewModel.Load(settings.Current.Filter);

            _store = new CurrentStore(database);
            ConnectionViewModel = new ConnectionViewModel(settings, _store, dialogs) { Leaving = LeaveOwnTraces };
            ConnectionViewModel.Changed += async (_, _) => await ShowStoreAsync();
            ColorRuleViewModel = new ColorRuleViewModel(_store);
            MainTab = new TraceTabViewModel("Messages", FilterViewModel, ColorRuleViewModel);
            Traces = MainTab.Traces;
            TraceTabs.Add(MainTab);
            SelectedTraceTab = MainTab;
            _querySource = new QuerySource(_store);
            SqlAnalysisViewModel = new SqlAnalysisViewModel(_querySource, ColorRuleViewModel, dialogs);
            ChatViewModel = new ChatViewModel(settings, _querySource);
            SettingsViewModel = new SettingsViewModel(settings, dialogs, service);
            SettingsViewModel.Service.Installing += (_, _) => { if (IsListening) StopListening(); };
            LocalDatabase = new StorageViewModel(settings, _store, dialogs, _retention);
            PipelineViewModel = new PipelineViewModel(settings, ConnectionViewModel, dialogs, () => _runner?.Counts, PipelineMode.Live, LocalDatabase, TracesOf);
            PipelineViewModel.Applied += async (_, _) => await PipelineAppliedAsync();
            AnalysisPipelineViewModel = new PipelineViewModel(settings, ConnectionViewModel, dialogs, () => null, PipelineMode.Analysis);
            AnalysisPipelineViewModel.Applied += (_, _) => AnalysisApplied();

            StartListeningCommand = new RelayCommand(_ => StartListening(), _ => !IsListening && ConnectionViewModel.IsLocal);
            StopListeningCommand = new RelayCommand(_ => StopListening(), _ => IsListening);
            ClearMessagesCommand = new RelayCommand(_ => ClearView());
            SendRandomSyslogCommand = new AsyncRelayCommand(SendRandomAsync, () => IsListening);
            ExportCommand = new AsyncRelayCommand(() => ExportAsync(MainTab), () => FilteredMessages.Count > 0);
            ImportCommand = new AsyncRelayCommand(ImportAsync);
            SearchStoredCommand = new AsyncRelayCommand(() => SearchStoredAsync(MainTab));
            RunAnalysisCommand = new AsyncRelayCommand(RunAnalysisAsync, () => _analysis == null);
            CancelAnalysisCommand = new RelayCommand(_ => _analysis?.Cancel(), _ => _analysis != null);
            ShowLiveCommand = new RelayCommand(_ => Mode = PipelineMode.Live);
            ShowAnalysisCommand = new RelayCommand(_ => Mode = PipelineMode.Analysis);
            (MainTab.ExportCommand, MainTab.ImportCommand, MainTab.SearchStoredCommand) = (ExportCommand, ImportCommand, SearchStoredCommand);
            SyncTabs(LocalTabs(settings.Current.CurrentPipeline()));
            SyncResults();

            ChatViewModel.OpenQueryRequested += async (_, sql) => await OpenQueryAsync(sql);
            LocalDatabase.StoredMessagesDeleted += (_, _) =>
            {
                ClearView();
                StoredCount = 0;
            };
            LocalDatabase.ImportedDeleted += async (_, _) => await LoadStoredAsync();
            settings.Changed += (_, _) =>
            {
                _retention.Ask();
                OnPropertyChanged(nameof(PipelineText));
            };
            TraceTabs.CollectionChanged += (_, _) => BuildPages();
            ResultTabs.CollectionChanged += (_, _) => BuildPages();
            BuildPages();

            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
            _timer.Tick += (_, _) => Refresh();
        }

        /// <summary>The list of the first tab, live or paused.</summary>
        public TraceListViewModel Traces { get; }

        /// <summary>The first tab of Messages. It is always there, even if the pipeline shows nothing.</summary>
        public TraceTabViewModel MainTab { get; }

        /// <summary>A tab for each Show in tab box of the pipeline.</summary>
        public System.Collections.ObjectModel.ObservableCollection<TraceTabViewModel> TraceTabs { get; } = [];

        public TraceTabViewModel SelectedTraceTab { get; set => SetProperty(ref field, value ?? MainTab); }

        /// <summary>A tab for each Show in tab box of the analysis pipeline, filled by Run.</summary>
        public System.Collections.ObjectModel.ObservableCollection<TraceTabViewModel> ResultTabs { get; } = [];

        /// <summary>The editor of the live pipeline.</summary>
        public PipelineViewModel PipelineViewModel { get; }

        /// <summary>The editor of the analysis pipeline.</summary>
        public PipelineViewModel AnalysisPipelineViewModel { get; }

        /// <summary>The local database, under its Store in DB box.</summary>
        public StorageViewModel LocalDatabase { get; }

        /// <summary>Where it receives, from the Input boxes of the live pipeline.</summary>
        public string PipelineText => ConnectionViewModel.IsLocal ? PipelineRunner.Describe(_settings.Current.CurrentPipeline()) : string.Empty;

        /// <summary>Live: the traces as they arrive. Analysis: the stored ones, with SQL, AI and the analysis pipeline. The reception goes on in both.</summary>
        public PipelineMode Mode
        {
            get;
            set
            {
                if (field == value) return;
                _lastPage[field] = SelectedPage?.Page;
                if (SelectedPage?.Tab is { } tab)
                {
                    if (field == PipelineMode.Live) _lastLiveTab = tab;
                    else _lastResultTab = tab;
                }

                SetProperty(ref field, value);
                OnPropertyChanged(nameof(IsLive));
                OnPropertyChanged(nameof(IsAnalysis));
                BuildPages();
            }
        }

        public bool IsLive => Mode == PipelineMode.Live;
        public bool IsAnalysis => Mode == PipelineMode.Analysis;

        /// <summary>The tabs of the mode.</summary>
        public System.Collections.ObjectModel.ObservableCollection<PageEntry> Pages { get; } = [];

        public PageEntry SelectedPage
        {
            get;
            set
            {
                if (value == null) return; // While the list changes
                SetProperty(ref field, value);
                if (value.Tab != null) SelectedTraceTab = value.Tab;
                OnPropertyChanged(nameof(CurrentPage));
                OnPropertyChanged(nameof(ChoosesSource));
                if (value.Page is PageKind.Sql or PageKind.Chat) LoadQueryChoices();
            }
        }

        /// <summary>What the selected tab shows.</summary>
        public PageKind CurrentPage => SelectedPage?.Page ?? PageKind.Traces;

        /// <summary>Goes to a tab, in the mode it belongs to.</summary>
        public void ShowPage(PageKind page)
        {
            if (page is PageKind.Sql or PageKind.Chat or PageKind.AnalysisPipeline) Mode = PipelineMode.Analysis;
            if (page == PageKind.Pipeline) Mode = PipelineMode.Live;
            SelectedPage = Pages.FirstOrDefault(p => p.Page == page) ?? SelectedPage;
        }

        /// <summary>The tabs of the mode: Live, those of the live pipeline; Analysis, the results, SQL and AI.</summary>
        private void BuildPages()
        {
            if (_syncing) return;
            var wanted = new List<PageEntry>();
            PageEntry Reuse(PageKind page, string title, string hint, TraceTabViewModel tab = null) =>
                Pages.FirstOrDefault(p => p.Page == page && p.Tab == tab && (tab != null || p.Title == title)) ?? new PageEntry(page, title, hint, tab);

            if (IsLive)
            {
                foreach (var tab in TraceTabs) wanted.Add(Reuse(PageKind.Traces, null, "Traces as they arrive, from a Show in tab box of the live pipeline, with filters of its own", tab));
                wanted.Add(Reuse(PageKind.Pipeline, "Pipeline", "Where the traces go, as boxes and arrows: ports, filters, tabs, databases, files, other servers"));
            }
            else
            {
                foreach (var tab in ResultTabs) wanted.Add(Reuse(PageKind.Traces, null, "Results of the analysis pipeline, from a Show results box. Press Run to fill it", tab));
                wanted.Add(Reuse(PageKind.Sql, "SQL Analysis", "SQL queries over a database of traces"));
                wanted.Add(Reuse(PageKind.Chat, "AI Chat", "Questions about the traces of a database to an AI model"));
                wanted.Add(Reuse(PageKind.AnalysisPipeline, "Analysis pipeline", "Where the stored traces are read and where they go: results tabs, files, other databases"));
            }

            wanted.Add(Reuse(PageKind.ColorRules, "Color Rules", "Colors for the traces that meet what you choose"));
            wanted.Add(Reuse(PageKind.Settings, "Settings", "AI model, reception and Windows service"));
            var first = wanted[0];
            wanted = InOrder(wanted, _settings.Current.TabOrder?.GetValueOrDefault(Mode.ToString()));
            foreach (var page in wanted) page.Renamed();
            if (wanted.SequenceEqual(Pages)) return;

            var selected = SelectedPage;
            Pages.Clear();
            foreach (var page in wanted) Pages.Add(page);
            var lastTab = IsLive ? _lastLiveTab : _lastResultTab;
            SelectedPage = wanted.Contains(selected) ? selected
                : wanted.FirstOrDefault(p => p.Tab != null && p.Tab == lastTab)
                ?? wanted.FirstOrDefault(p => p.Page == _lastPage[Mode] && p.Page != PageKind.Traces)
                ?? first;
        }

        /// <summary>The tabs in the order the user left them. A new one goes after the one it follows by default.</summary>
        internal static List<PageEntry> InOrder(List<PageEntry> pages, List<string> order)
        {
            if (order is not { Count: > 0 }) return pages;
            var sorted = pages.Where(p => order.Contains(p.Key)).OrderBy(p => order.IndexOf(p.Key)).ToList();
            for (var i = 0; i < pages.Count; i++)
                if (!sorted.Contains(pages[i])) sorted.Insert(i == 0 ? 0 : sorted.IndexOf(pages[i - 1]) + 1, pages[i]);
            return sorted;
        }

        /// <summary>Puts a tab in another place, and remembers it for this mode.</summary>
        public void MovePage(PageEntry page, int index)
        {
            var now = Pages.IndexOf(page);
            index = Math.Clamp(index, 0, Pages.Count - 1);
            if (now < 0 || now == index) return;
            var selected = SelectedPage;
            Pages.Move(now, index);
            SelectedPage = selected;
            var orders = _settings.Current.TabOrder ??= [];
            var keys = Pages.Select(p => p.Key).ToList();
            // Those of another service or pipeline are kept for when it comes back
            orders[Mode.ToString()] = [.. keys, .. (orders.GetValueOrDefault(Mode.ToString()) ?? []).Except(keys).Take(100)];
        }

        /// <summary>The traces a box has now: those in the list of its tab, or in the local database. Null if it is not one of them.</summary>
        private long? TracesOf(PipelineNodeViewModel node) =>
            node.IsTab ? TraceTabs.FirstOrDefault(t => t.NodeId == node.Id)?.Messages.Count
            : node.IsStore && node.IsLocalDatabase ? StoredCount
            : null;

        /// <summary>The databases SQL Analysis and AI Chat can read: the local one and those of the Source boxes of the analysis pipeline.</summary>
        public System.Collections.ObjectModel.ObservableCollection<QueryChoice> QueryChoices { get; } = [];

        public QueryChoice SelectedQueryChoice
        {
            get;
            set
            {
                if (value == null || value == field) return;
                SetProperty(ref field, value);
                try
                {
                    _querySource.Database = value.Database == null ? null : TraceDatabase.Open(value.Database, FilesFolder, true);
                    SqlAnalysisViewModel.Reset();
                    ChatViewModel.Reset();
                    SqlAnalysisViewModel.Dialect = _querySource.Dialect;
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    _querySource.Database = null;
                    StatusMessage = $"SQL Analysis and AI Chat read the local database: {ex.Message}";
                }
            }
        }

        /// <summary>The selector of the database is shown.</summary>
        public bool ChoosesSource => CurrentPage is PageKind.Sql or PageKind.Chat;

        private void LoadQueryChoices()
        {
            var keep = SelectedQueryChoice?.Database?.Key;
            var choices = new List<QueryChoice> { new(ConnectionViewModel.IsLocal ? "Local database" : "Database of the service", null) };
            foreach (var node in (_settings.Current.AnalysisPipeline ?? Pipeline.Analysis()).Nodes.Where(n => n.Kind == NodeKind.Source && n.Database.Kind is not (DatabaseKind.Local or DatabaseKind.Csv)))
                if (choices.All(c => c.Database?.Key != node.Database.Key)) choices.Add(new($"{node.Title}: {DatabaseOptions.NameOf(node.Database.Kind)}", node.Database));
            if (choices.Select(c => c.Text).SequenceEqual(QueryChoices.Select(c => c.Text))) return;
            QueryChoices.Clear();
            foreach (var choice in choices) QueryChoices.Add(choice);
            SelectedQueryChoice = choices.FirstOrDefault(c => c.Database?.Key == keep) ?? choices[0];
        }

        /// <summary>The analysis is running.</summary>
        public bool IsAnalysing { get; private set => SetProperty(ref field, value); }

        public string AnalysisStatus { get; private set => SetProperty(ref field, value); } = "Press Run to read the stored traces with the analysis pipeline";

        private static string FilesFolder => Path.Combine(AppPaths.DataDirectory, "Files");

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

        public bool IsListening { get; private set => SetProperty(ref field, value); }

        /// <summary>Traces received since the application, or the service it shows, started.</summary>
        public long TotalMessagesReceived { get; private set => SetProperty(ref field, value); }

        /// <summary>Traces in the database, also those that do not fit in the list.</summary>
        public long StoredCount { get; private set => SetProperty(ref field, value); }

        public string StatusMessage { get; private set => SetProperty(ref field, value); } = "Ready to start listening for syslog messages";

        /// <summary>A problem that makes traces be lost or not stored; empty when all is well.</summary>
        public string StorageWarning { get; private set => SetProperty(ref field, value); } = string.Empty;

        public ICommand StartListeningCommand { get; }
        public ICommand ShowLiveCommand { get; }
        public ICommand ShowAnalysisCommand { get; }

        /// <summary>Reads the sources of the analysis pipeline and fills its results.</summary>
        public ICommand RunAnalysisCommand { get; }
        public ICommand CancelAnalysisCommand { get; }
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
            (_rulesVersion, _nextPoll, _nextStatus) = (-1, DateTime.MinValue, DateTime.MinValue);
            foreach (var tab in TraceTabs) tab.Traces.Clear();
            _savedSeen = _queue.SavedCount;
            _receivedSeen = _receivedBefore + (_runner?.Received ?? 0);
            SqlAnalysisViewModel.Reset();
            ChatViewModel.Reset();
            ColorRuleViewModel.Clear();
            foreach (var tab in ResultTabs) tab.Traces.Clear();
            OnPropertyChanged(nameof(PipelineText));
            QueryChoices.Clear();
            SelectedQueryChoice = null;
            if (ChoosesSource) LoadQueryChoices();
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
            PipelineViewModel.Load();
            await LoadStoredAsync();
            await LocalDatabase.RefreshAsync();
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
                PipelineViewModel.Load();
                if (!await LoadStoredAsync()) return false;
                await LocalDatabase.RefreshAsync();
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
                StatusMessage = $"Connected to {_store.Place}, " + (status.Listening ? $"which receives on {(string.IsNullOrEmpty(status.Ports) ? $"TCP:{status.Tcp} and UDP:{status.Udp}" : status.Ports)}" : "which is not receiving");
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
            var (client, load, version) = (ConnectionViewModel.Client, _load, _rulesVersion);
            var tabs = TraceTabs.Where(t => t.NodeId.Length > 0).Select(t => (Tab: t, t.NodeId, t.Seen)).ToList();
            var wait = PollInterval;
            try
            {
                if (version < 0) // The first load failed
                {
                    if (!await LoadServiceAsync()) wait = StatusInterval;
                    return;
                }

                var (arrived, status, rules, serviceTabs) = await Task.Run(() =>
                {
                    // The list first: a tab of an old pipeline is not there any more
                    var list = client.GetTabs();
                    var same = list.Select(t => (t.Id, t.Title, t.Epoch)).SequenceEqual(tabs.Select(t => (t.NodeId, t.Tab.Title, t.Tab.Epoch)));
                    var read = same ? tabs.Select(t => client.GetTab(t.NodeId, t.Seen, PollLimit)).ToList() : null;
                    var state = client.GetStatus();
                    return (read, state, state.Rules != version ? client.GetAllColorRules() : null, list);
                });
                if (client != ConnectionViewModel.Client || load != _load || _closed) return;
                if (rules != null) ColorRuleViewModel.Load(rules);
                // Another pipeline, or the service started again: its tabs are loaded again
                if (arrived == null || arrived.Zip(tabs).Any(p => p.First.Last < p.Second.Seen))
                {
                    if (!await LoadStoredAsync()) wait = StatusInterval;
                    return;
                }

                for (var i = 0; i < tabs.Count; i++)
                {
                    tabs[i].Tab.Seen = arrived[i].Last;
                    if (arrived[i].Traces.Count > 0) tabs[i].Tab.Traces.Add(arrived[i].Traces);
                    if (arrived[i].Traces.Count == PollLimit) wait = TimeSpan.Zero;
                }

                ShowStatus(status);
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
        private async Task LoadOlderAsync(ITraceStore store, long id, int max, int load, List<(TraceTabViewModel Tab, Func<SyslogMessage, bool> Test)> tests)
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
                    foreach (var (tab, test) in tests) tab.Traces.AddOlder(page.Where(test).ToList(), next == null);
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
                if (ConnectionViewModel.IsRemote) return await LoadServiceTabsAsync(ConnectionViewModel.Client, load);

                var pipeline = _settings.Current.CurrentPipeline();
                SyncTabs(LocalTabs(pipeline));
                var tests = Tests(pipeline);
                var (history, stored) = await Task.Run(() => (store.GetLastMessages(FirstPage), store.GetTotalMessageCount()));
                if (load != _load) return true; // Another load is on its way
                load = ++_load;
                foreach (var (tab, test) in tests) tab.Traces.ReplaceAll(history.Where(test).ToList());
                StoredCount = stored;
                if (history.Count == FirstPage) _loadingOlder = LoadOlderAsync(store, history[^1].Id, TraceTabs.Max(t => t.Keep), load, tests);
                return true;
            }
            catch (Exception ex)
            {
                if (load == _load) StatusMessage = $"Could not load the stored traces: {ex.Message}";
                if (load == _load) _rulesVersion = -1; // With a service, everything is loaded again
                return false;
            }
        }

        /// <summary>The Show in tab boxes of a pipeline of this application.</summary>
        private static List<(string Id, string Title, int Keep)> LocalTabs(Pipeline pipeline) =>
            pipeline.Nodes.Where(n => n.Kind == NodeKind.ShowInTab).Select(n => (n.Id, n.Title, n.Tab.Keep)).ToList();

        /// <summary>One tab for each box, in its order. The first one is always <see cref="MainTab"/>, with or without a box.</summary>
        private void SyncTabs(IReadOnlyList<(string Id, string Title, int Keep)> boxes)
        {
            var first = boxes.Count > 0 ? boxes[0] : (Id: string.Empty, Title: "Messages", Keep: 100_000);
            (MainTab.NodeId, MainTab.Title, MainTab.Keep) = (first.Id, first.Title, first.Keep);
            var wanted = new List<TraceTabViewModel> { MainTab };
            foreach (var (id, title, keep) in boxes.Skip(1))
            {
                var tab = TraceTabs.FirstOrDefault(t => t != MainTab && t.NodeId == id) ?? NewTab(title, id, false);
                (tab.Title, tab.Keep) = (title, keep);
                wanted.Add(tab);
            }

            Replace(TraceTabs, wanted);
        }

        private TraceTabViewModel NewTab(string title, string id, bool result)
        {
            var tab = new TraceTabViewModel(title, new FilterViewModel(), ColorRuleViewModel, null, result) { NodeId = id };
            tab.ExportCommand = new AsyncRelayCommand(() => ExportAsync(tab), () => tab.FilteredMessages.Count > 0);
            tab.SearchStoredCommand = new AsyncRelayCommand(() => SearchStoredAsync(tab));
            tab.ImportCommand = ImportCommand;
            return tab;
        }

        private void Replace(System.Collections.ObjectModel.ObservableCollection<TraceTabViewModel> tabs, List<TraceTabViewModel> wanted)
        {
            if (wanted.SequenceEqual(tabs))
            {
                BuildPages(); // The titles may have changed
                return;
            }

            _syncing = true; // The tabs at the top are made once, at the end
            try
            {
                tabs.Clear();
                foreach (var tab in wanted) tabs.Add(tab);
            }
            finally
            {
                _syncing = false;
            }

            BuildPages();
        }

        /// <summary>One results tab for each Show results box of the analysis pipeline.</summary>
        private void SyncResults() => SyncResultsOf(_settings.Current.AnalysisPipeline ?? Pipeline.Analysis());

        private void SyncResultsOf(Pipeline pipeline)
        {
            var wanted = pipeline.Nodes.Where(n => n.Kind == NodeKind.ShowInTab).Select(n =>
            {
                var tab = ResultTabs.FirstOrDefault(t => t.NodeId == n.Id) ?? NewTab(n.Title, n.Id, true);
                (tab.Title, tab.Keep) = (n.Title, n.Tab.Keep == 0 ? int.MaxValue : n.Tab.Keep);
                return tab;
            }).ToList();
            Replace(ResultTabs, wanted);
        }

        private void AnalysisApplied()
        {
            SyncResults();
            QueryChoices.Clear();
            if (ChoosesSource) LoadQueryChoices();
            AnalysisStatus = "The analysis pipeline changed. Press Run to read the traces with it";
        }

        /// <summary>Reads the sources, takes the traces through the boxes and shows the results. The reception goes on meanwhile.</summary>
        internal async Task RunAnalysisAsync()
        {
            var editor = AnalysisPipelineViewModel;
            var pipeline = editor.IsDirty ? editor.Build() : (_settings.Current.AnalysisPipeline ?? Pipeline.Analysis()).Clone();
            if (pipeline.Check() is { Count: > 0 } problems)
            {
                AnalysisStatus = "The analysis pipeline cannot run: " + problems[0];
                return;
            }

            SyncResultsOf(pipeline);
            using var stop = new CancellationTokenSource();
            _analysis = stop;
            IsAnalysing = true;
            CommandManager.InvalidateRequerySuggested();
            var store = _store.Store;
            var copied = new List<SyslogMessage>();
            var started = DateTime.UtcNow;
            AnalysisStatus = "Reading the stored traces...";
            try
            {
                var outputs = new Dictionary<string, TabOutput>();
                var (problem, read, arrived) = await Task.Run(() =>
                {
                    long count = 0;
                    using var runner = new PipelineRunner(pipeline, copied.Add, node => outputs[node.Id] = new TabOutput(node.Id, node.Title, node.Tab.Keep), FilesFolder);
                    var result = runner.RunAnalysis(node =>
                    {
                        var traces = PipelineRunner.ReadSource(node.Database, store, FilesFolder, stop.Token);
                        count += traces.Count;
                        return traces;
                    }, stop.Token);
                    if (copied.Count > 0) _database.SaveMessagesBulk(copied); // Copy to DB of the local database: the one of this application
                    return (result, count, runner.Counts);
                });
                foreach (var tab in ResultTabs)
                    tab.Traces.ReplaceAll(outputs.TryGetValue(tab.NodeId, out var output) ? output.ReadAfter(0, int.MaxValue, out _) : []);
                var shown = ResultTabs.Sum(t => t.Messages.Count);
                var cut = ResultTabs.Where(t => arrived.GetValueOrDefault(t.NodeId) > t.Messages.Count).Select(t => $". {t.Title} shows the newest {t.Messages.Count:N0} of {arrived[t.NodeId]:N0}: change it in its box");
                AnalysisStatus = $"{read:N0} traces read in {(DateTime.UtcNow - started).TotalSeconds:N1} s, {shown:N0} in the results" +
                    (copied.Count > 0 ? $", {copied.Count:N0} copied to the local database" : "") + string.Concat(cut) + (string.IsNullOrEmpty(problem) ? "" : $". Problem: {problem}");
                if (SelectedPage?.Tab is not { IsResult: true } && ResultTabs.Count > 0 && IsAnalysis) SelectedPage = Pages.First(p => p.Tab == ResultTabs[0]);
            }
            catch (OperationCanceledException)
            {
                AnalysisStatus = "The analysis was cancelled";
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                AnalysisStatus = $"The analysis stopped: {ex.Message}";
            }
            finally
            {
                _analysis = null;
                IsAnalysing = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }

        /// <summary>Which stored traces would have arrived at each tab.</summary>
        private List<(TraceTabViewModel Tab, Func<SyslogMessage, bool> Test)> Tests(Pipeline pipeline)
        {
            var runner = new PipelineRunner(pipeline, null, n => new TabOutput(n.Id, n.Title, 1), FilesFolder);
            return TraceTabs.Select(tab => (tab, tab.NodeId.Length == 0 ? (Func<SyslogMessage, bool>)(_ => false)
                : runner.AlwaysReaches(tab.NodeId) ? _ => true
                : m => runner.Reaches(m, tab.NodeId))).ToList();
        }

        /// <summary>The tabs of the service and their last traces.</summary>
        private async Task<bool> LoadServiceTabsAsync(ServiceClient client, int load)
        {
            var max = MaxServiceHistory;
            var (tabs, stored) = await Task.Run(() => (client.GetTabs(), client.GetTotalMessageCount()));
            var traces = await Task.Run(() => tabs.Select(t => client.GetTab(t.Id, 0, max)).ToList());
            if (load != _load || client != ConnectionViewModel.Client) return true;
            SyncTabs(tabs.Select(t => (t.Id, t.Title, MaxServiceHistory)).ToList());
            for (var i = 0; i < tabs.Count; i++)
            {
                TraceTabs[i].Traces.ReplaceAll(traces[i].Traces);
                TraceTabs[i].Seen = traces[i].Last;
                TraceTabs[i].Epoch = tabs[i].Epoch;
            }

            if (tabs.Count == 0) MainTab.Traces.Clear();
            StoredCount = stored;
            return true;
        }

        /// <summary>The pipeline changed: new tabs, and new ports if it was receiving.</summary>
        private async Task PipelineAppliedAsync()
        {
            OnPropertyChanged(nameof(PipelineText));
            if (ConnectionViewModel.IsRemote)
            {
                _nextPoll = DateTime.UtcNow + TimeSpan.FromSeconds(2); // The service changes its pipeline within a second
                return;
            }

            var listening = IsListening;
            if (listening) StopListening();
            await LoadStoredAsync();
            if (listening) StartListening();
        }

        private void StartListening()
        {
            var pipeline = _settings.Current.CurrentPipeline().Clone();
            if (pipeline.Check() is { Count: > 0 } problems)
            {
                StatusMessage = "The pipeline cannot be used: " + problems[0];
                return;
            }

            try
            {
                SyncTabs(LocalTabs(pipeline));
                var runner = new PipelineRunner(pipeline, _queue.EnqueueMessage, node => TraceTabs.FirstOrDefault(t => t.NodeId == node.Id)?.NewOutput() ?? new TabOutput(node.Id, node.Title, 1), FilesFolder);
                runner.Start();
                _runner = runner;
                _queue.Start();
                IsListening = true;
                StatusMessage = $"Listening on {runner.Ports}";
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
            StopRunner();
            var saved = _queue.Stop();
            IsListening = false;
            Refresh();
            foreach (var tab in TraceTabs) tab.Disconnect();
            StatusMessage = saved ? "Stopped listening" : "Stopped listening, but some traces could not be saved";
        }

        /// <summary>Moves what has arrived to the list. Called by the timer.</summary>
        internal void Refresh()
        {
            foreach (var tab in TraceTabs) tab.Traces.Settle();
            _ = CleanAsync();
            if (ConnectionViewModel.IsRemote)
            {
                _ = PollAsync();
                return;
            }

            foreach (var tab in TraceTabs)
            {
                if (tab.Output == null) continue;
                var batch = tab.Output.ReadAfter(tab.Seen, int.MaxValue, out var last);
                tab.Seen = last;
                if (batch.Count > 0) tab.Traces.Add(batch);
            }

            var received = _receivedBefore + (_runner?.Received ?? 0);
            TotalMessagesReceived += received - _receivedSeen;
            _receivedSeen = received;
            var saved = _queue.SavedCount;
            StoredCount += saved - _savedSeen;
            _savedSeen = saved;

            StorageWarning = _queue.DroppedCount > 0 ? $"{_queue.DroppedCount} traces lost: the disk cannot keep up or is failing"
                : _queue.LastError is { } error ? $"The traces are not being saved, trying again: {error}"
                : _runner?.Problem is { Length: > 0 } box ? box
                : _retention.Problem;
        }

        private void StopRunner()
        {
            if (_runner == null) return;
            _runner.Stop();
            _receivedBefore += _runner.Received;
            _runner = null;
        }

        /// <summary>Takes out the old traces of this application, if it is time to. It runs apart.</summary>
        private async Task CleanAsync()
        {
            if (await _retention.RunIfDueAsync(_settings.Current.LocalStorage) is not { Removed: > 0 } report || _closed || ConnectionViewModel.IsRemote) return;
            StoredCount -= report.Removed;
            StatusMessage = $"{report.Removed:N0} old traces left the database" +
                (report.Archives > 0 ? $" and were saved to {RetentionService.ArchiveFolder(_settings.Current.LocalStorage)}" : "");
        }

        private void ClearView()
        {
            _load++; // The older ones that were loading are not wanted any more
            SelectedTraceTab.Traces.Clear();
            StatusMessage = "List cleared. The stored traces are still in the database";
        }

        private async Task SendRandomAsync()
        {
            var port = _runner?.Pipeline.Nodes.FirstOrDefault(n => n.Kind == NodeKind.Input)?.Input.UdpPort ?? 514;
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

        private async Task ExportAsync(TraceTabViewModel tab)
        {
            if (_dialogs.AskExportFile(ExportService.MessageFilter) is not var (path, format)) return;
            var messages = tab.FilteredMessages.ToList();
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

        /// <summary>The filters of a tab over the whole local database, in SQL Analysis.</summary>
        private Task SearchStoredAsync(TraceTabViewModel tab)
        {
            ShowPage(PageKind.Sql);
            SelectedQueryChoice = QueryChoices.FirstOrDefault() ?? SelectedQueryChoice; // The filters are written in SQLite
            return OpenQueryAsync(tab.FilterViewModel.ToSql(SearchLimit));
        }

        private Task OpenQueryAsync(string sql)
        {
            SqlAnalysisViewModel.QueryText = sql;
            ShowPage(PageKind.Sql);
            return SqlAnalysisViewModel.ExecuteQueryAsync();
        }

        /// <summary>Saves the settings and what is waiting, and closes everything. Returns false if some trace was not saved.</summary>
        public bool Shutdown()
        {
            if (_closed) return true;
            _closed = true;
            _timer.Stop();
            ChatViewModel.Cancel();
            _analysis?.Cancel();
            _querySource.Database = null;
            _importStop.Cancel();
            StopRunner();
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
