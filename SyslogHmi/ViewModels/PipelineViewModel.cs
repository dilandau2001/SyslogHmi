using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Input;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogHmi.ViewModels
{
    /// <summary>
    /// A pipeline tab: the way of the traces, as boxes and arrows. The live one edits the pipeline of this application or,
    /// when the window is connected to a service, the one of the service. The analysis one is always of this application.
    /// </summary>
    public sealed class PipelineViewModel : ViewModelBase
    {
        private readonly SettingsService _settings;
        private readonly ConnectionViewModel _connection;
        private readonly IDialogService _dialogs;
        private readonly Func<Dictionary<string, long>> _localCounts;
        private readonly Func<PipelineNodeViewModel, long?> _shown;
        private bool _loading;
        private int _load;

        /// <param name="localCounts">Traces that went into each box since it receives; null while it does not.</param>
        /// <param name="shown">Traces a box has now, if the window knows it: those of a tab or of the local database.</param>
        public PipelineViewModel(SettingsService settings, ConnectionViewModel connection, IDialogService dialogs, Func<Dictionary<string, long>> localCounts,
            PipelineMode mode = PipelineMode.Live, StorageViewModel localDatabase = null, Func<PipelineNodeViewModel, long?> shown = null)
        {
            _shown = shown ?? (_ => null);
            _settings = settings;
            _connection = connection;
            _dialogs = dialogs;
            _localCounts = localCounts;
            Mode = mode;
            LocalDatabase = localDatabase;
            Palette = Pipeline.KindsOf(mode).Select(k => PipelineNode.Create(k))
                .Select(n => new PaletteItem(n.Kind, Pipeline.NameOf(n.Kind, mode), Pipeline.HintOf(n.Kind, mode), n.HasInput, n.HasOutput)).ToList();

            SimpleCommand = new RelayCommand(_ => Show(IsAnalysis ? Pipeline.Analysis() : DefaultLive(), true), _ => IsReady);
            OpenCommand = new RelayCommand(_ => Open(), _ => IsReady);
            SaveAsCommand = new RelayCommand(_ => SaveAs(), _ => IsReady);
            ApplyCommand = new AsyncRelayCommand(ApplyAsync, () => IsReady && IsDirty && Problems.Count == 0);
            RevertCommand = new RelayCommand(_ => Load(), _ => IsDirty);
            DeleteCommand = new RelayCommand(_ => Delete(), _ => SelectedNode != null || SelectedLink != null);
            ChooseFolderCommand = new RelayCommand(_ =>
            {
                if (SelectedNode is { IsFile: true } node && _dialogs.AskFolder("Folder of the files") is { } folder) node.FileFolder = folder;
            }, _ => IsLocal);
            ChooseDatabaseFileCommand = new RelayCommand(_ => ChooseDatabaseFile(), _ => IsLocal);
            ChooseArchiveFolderCommand = new RelayCommand(_ =>
            {
                if (SelectedNode is { IsStore: true } node && _dialogs.AskFolder("Folder for the old traces") is { } folder) node.ArchiveFolder = folder;
            }, _ => IsLocal);
            AddCommand = new RelayCommand(kind => AddNode((NodeKind)kind, 60 + 30 * (Nodes.Count % 8), 60 + 30 * (Nodes.Count % 8)), _ => IsReady);
            Load();
        }

        /// <summary>The pipeline was saved and is in use now.</summary>
        public event EventHandler Applied;

        public PipelineMode Mode { get; }
        public bool IsAnalysis => Mode == PipelineMode.Analysis;

        /// <summary>The boxes of its mode.</summary>
        public IReadOnlyList<PaletteItem> Palette { get; }

        /// <summary>What the local database takes, and its buttons, under the properties of its Store in DB box.</summary>
        public StorageViewModel LocalDatabase { get; }

        public ObservableCollection<PipelineNodeViewModel> Nodes { get; } = [];
        public ObservableCollection<PipelineLinkViewModel> Links { get; } = [];

        public PipelineNodeViewModel SelectedNode
        {
            get;
            set
            {
                if (field != null) field.IsSelected = false;
                SetProperty(ref field, value);
                if (value != null)
                {
                    value.IsSelected = true;
                    SelectedLink = null;
                }

                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(ShowsLocalDatabase));
                if (ShowsLocalDatabase) _ = LocalDatabase.RefreshAsync();
            }
        }

        public PipelineLinkViewModel SelectedLink
        {
            get;
            set
            {
                if (field != null) field.IsSelected = false;
                SetProperty(ref field, value);
                if (value != null)
                {
                    value.IsSelected = true;
                    SelectedNode = null;
                }
            }
        }

        public bool HasSelection => SelectedNode != null;

        /// <summary>The selected box is the Store in DB of the local database.</summary>
        public bool ShowsLocalDatabase => SelectedNode is { IsStore: true, IsLocalDatabase: true } && LocalDatabase != null && !IsAnalysis;

        public string Name { get; set { SetProperty(ref field, value); if (!_loading) Edited(); } } = string.Empty;

        /// <summary>Changes that are not in use yet.</summary>
        public bool IsDirty { get; private set => SetProperty(ref field, value); }

        /// <summary>False while the pipeline of a service is on its way.</summary>
        public bool IsReady { get; private set => SetProperty(ref field, value); }

        /// <summary>It edits the pipeline of this application, not the one of a service.</summary>
        public bool IsLocal => IsAnalysis || _connection.IsLocal;

        public string Title => IsAnalysis ? "Analysis pipeline: from stored traces to results, files and other databases"
            : IsLocal ? "Live pipeline of this computer: from the ports to tabs, databases, files and other servers"
            : $"Live pipeline of the service at {_connection.Client?.Place}";

        public string FilesHint => IsLocal
            ? $@"An empty folder is {Path.Combine(AppPaths.DataDirectory, "Files")}. Or write a whole path, for example D:\Logs"
            : $"The service writes inside its own Files folder{(FilesFolder.Length > 0 ? $", {FilesFolder}" : "")}. Write the name of a folder there, or leave it empty";

        private string FilesFolder { get; set; } = string.Empty;

        /// <summary>Why it cannot be applied; empty when it can.</summary>
        public IReadOnlyList<string> Problems { get; private set => SetProperty(ref field, value); } = [];

        public string ProblemText => string.Join(Environment.NewLine, Problems);

        public string Status { get; set => SetProperty(ref field, value); } = string.Empty;

        /// <summary>Back to the pipeline to start with.</summary>
        public ICommand SimpleCommand { get; }
        public ICommand OpenCommand { get; }
        public ICommand SaveAsCommand { get; }
        public ICommand ApplyCommand { get; }
        public ICommand RevertCommand { get; }
        public ICommand DeleteCommand { get; }
        public ICommand ChooseFolderCommand { get; }
        public ICommand ChooseDatabaseFileCommand { get; }
        public ICommand ChooseArchiveFolderCommand { get; }

        private void ChooseDatabaseFile()
        {
            if (SelectedNode is not { IsFileDatabase: true } node) return;
            var path = node.IsCsv ? _dialogs.AskOpenFile("CSV file to read", "CSV (*.csv;*.csv.gz)|*.csv;*.csv.gz|All files|*.*")
                : node.IsSource ? _dialogs.AskOpenFile("SQLite file to read", "SQLite (*.db;*.sqlite)|*.db;*.sqlite|All files|*.*")
                : _dialogs.AskSaveFile("SQLite file to store in", "SQLite (*.db)|*.db|All files|*.*", Path.GetFileName(node.DatabasePath));
            if (path != null) node.DatabasePath = path;
        }

        /// <summary>Adds a box of a kind, without dragging it.</summary>
        public ICommand AddCommand { get; }

        /// <summary>Shows the pipeline in use, of this computer or of the service.</summary>
        public void Load()
        {
            var load = ++_load;
            OnPropertyChanged(nameof(IsLocal));
            OnPropertyChanged(nameof(Title));
            if (IsLocal)
            {
                FilesFolder = string.Empty;
                OnPropertyChanged(nameof(FilesHint));
                Show((IsAnalysis ? _settings.Current.AnalysisPipeline ?? Pipeline.Analysis() : _settings.Current.CurrentPipeline()).Clone(), false);
                IsReady = true;
                return;
            }

            IsReady = false;
            Status = "Loading the pipeline of the service...";
            _ = LoadServiceAsync(_connection.Client, load);
        }

        private async Task LoadServiceAsync(ServiceClient client, int load)
        {
            try
            {
                var state = await Task.Run(client.GetPipeline);
                if (load != _load) return;
                FilesFolder = state.FilesFolder ?? string.Empty;
                OnPropertyChanged(nameof(FilesHint));
                Show(state.Pipeline.Sanitized(), false);
                ShowCounts(state.Counts);
                IsReady = true;
                Status = string.Empty;
            }
            catch (InvalidOperationException ex)
            {
                if (load == _load) Status = $"Could not load the pipeline of the service: {ex.Message}";
            }
        }

        /// <summary>Traces of each box. Called often while the tab is visible.</summary>
        public async Task RefreshCountsAsync()
        {
            if (!IsReady || IsAnalysis) return;
            if (IsLocal)
            {
                ShowCounts(_localCounts());
                return;
            }

            var (client, load) = (_connection.Client, _load);
            try
            {
                var state = await Task.Run(client.GetPipeline);
                if (load == _load) ShowCounts(state.Counts);
            }
            catch (InvalidOperationException) { } // The window shows the problems of the connection
        }

        private void ShowCounts(Dictionary<string, long> counts)
        {
            // Only while the pipeline on screen is the one in use
            foreach (var node in Nodes) node.ShowCount(IsDirty ? null : _shown(node) ?? (counts != null && counts.TryGetValue(node.Id, out var count) ? count : null));
        }

        public PipelineNodeViewModel AddNode(NodeKind kind, double x, double y)
        {
            var node = PipelineNode.Create(kind, x, y);
            if (kind == NodeKind.ShowInTab) node.Title = NewName("Tab", n => n.IsTab);
            if (kind == NodeKind.Input && Nodes.Any(n => n.IsInput))
                (node.Input.TcpPort, node.Input.UdpPort) = (Nodes.Where(n => n.IsInput).Max(n => n.InputTcp) + 1, Nodes.Where(n => n.IsInput).Max(n => n.InputUdp) + 1);
            if (kind == NodeKind.StoreInFile && Nodes.Any(n => n.IsFile)) node.File.FileName = NewName("syslog", n => n.IsFile, n => System.IO.Path.GetFileNameWithoutExtension(n.FileName)) + ".log";
            if (kind == NodeKind.ShowInTab && IsAnalysis) node.Title = NewName("Results", n => n.IsTab && n.Title.StartsWith("Results", StringComparison.OrdinalIgnoreCase));
            if (kind == NodeKind.StoreInDb && Nodes.Any(n => n.IsStore && n.IsLocalDatabase) || kind == NodeKind.StoreInDb && IsAnalysis)
                (node.Database.Kind, node.Database.Path) = (DatabaseKind.Sqlite, IsLocal ? Path.Combine(AppPaths.DataDirectory, "Files", NewName("copy", n => n.IsStore, n => Path.GetFileNameWithoutExtension(n.DatabasePath)) + ".db") : NewName("copy", n => n.IsStore, n => Path.GetFileNameWithoutExtension(n.DatabasePath)) + ".db");
            var added = Add(node);
            SelectedNode = added;
            Edited();
            return added;
        }

        private string NewName(string start, Func<PipelineNodeViewModel, bool> kind, Func<PipelineNodeViewModel, string> name = null)
        {
            name ??= n => n.Title;
            var used = Nodes.Where(kind).Select(name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var i = used.Count + 1; ; i++)
                if (!used.Contains($"{start} {i}") && !used.Contains($"{start}-{i}")) return start == "syslog" ? $"{start}-{i}" : $"{start} {i}";
        }

        /// <summary>Joins two boxes. False, with the reason in <see cref="Status"/>, if they cannot be joined.</summary>
        public bool Connect(PipelineNodeViewModel from, PipelineNodeViewModel to)
        {
            string problem = from == to ? null
                : !from.HasOutput ? $"{from.Title} has no output: traces do not leave it"
                : !to.HasInput ? $"{to.Title} has no input: traces do not go into it"
                : Links.Any(l => l.From == from && l.To == to) ? "They are already joined"
                : Reaches(to, from) ? "That arrow would make a circle: the traces would go round for ever"
                : string.Empty;
            if (problem == null) return false;
            if (problem.Length > 0)
            {
                Status = problem;
                return false;
            }

            Links.Add(new PipelineLinkViewModel(from, to));
            Status = string.Empty;
            Edited();
            return true;
        }

        private bool Reaches(PipelineNodeViewModel from, PipelineNodeViewModel target) =>
            from == target || Links.Where(l => l.From == from).Any(l => Reaches(l.To, target));

        /// <summary>Removes the selected box, with its arrows, or the selected arrow.</summary>
        public void Delete()
        {
            if (SelectedLink is { } link)
            {
                Links.Remove(link);
                SelectedLink = null;
            }
            else if (SelectedNode is { } node)
            {
                foreach (var joined in Links.Where(l => l.From == node || l.To == node).ToList()) Links.Remove(joined);
                Nodes.Remove(node);
                SelectedNode = null;
            }
            else return;

            Edited();
        }

        /// <summary>The pipeline as it is now in the editor.</summary>
        public Pipeline Build() => new Pipeline
        {
            Name = string.IsNullOrWhiteSpace(Name) ? "Pipeline" : Name.Trim(),
            Mode = Mode,
            Nodes = Nodes.Select(n => n.ToNode()).ToList(),
            Links = Links.Select(l => new PipelineLink(l.From.Id, l.To.Id)).ToList()
        }.Clone();

        /// <summary>The live pipeline to start with, with the limits the local database has now.</summary>
        private Pipeline DefaultLive()
        {
            var now = Build().LocalDatabase?.Database.Storage;
            var first = Nodes.FirstOrDefault(n => n.IsInput);
            return Pipeline.Simple(first?.InputTcp ?? 601, first?.InputUdp ?? 514, first?.InputLocalOnly ?? false, now);
        }

        private void Show(Pipeline pipeline, bool dirty)
        {
            _loading = true;
            try
            {
                SelectedNode = null;
                SelectedLink = null;
                Links.Clear();
                Nodes.Clear();
                foreach (var node in pipeline.Nodes) Add(node);
                foreach (var link in pipeline.Links)
                {
                    var (from, to) = (Nodes.FirstOrDefault(n => n.Id == link.From), Nodes.FirstOrDefault(n => n.Id == link.To));
                    if (from != null && to != null) Links.Add(new PipelineLinkViewModel(from, to));
                }

                Name = pipeline.Name;
            }
            finally
            {
                _loading = false;
            }

            IsDirty = dirty;
            Status = string.Empty;
            Check();
        }

        private PipelineNodeViewModel Add(PipelineNode node)
        {
            var added = new PipelineNodeViewModel(node, Mode) { FilesFolder = Path.Combine(AppPaths.DataDirectory, "Files") };
            added.Edited += (_, _) =>
            {
                Edited();
                OnPropertyChanged(nameof(ShowsLocalDatabase));
            };
            Nodes.Add(added);
            return added;
        }

        private void Edited()
        {
            if (_loading) return;
            IsDirty = true;
            Check();
        }

        private void Check()
        {
            Problems = Nodes.Select(n => n.FilterProblem).Where(p => p.Length > 0).Concat(Build().Check(!IsLocal)).Distinct().ToList();
            OnPropertyChanged(nameof(ProblemText));
            CommandManager.InvalidateRequerySuggested();
        }

        /// <summary>What the new limits will delete, for each database whose limits changed.</summary>
        private IEnumerable<string> LimitChanges(Pipeline pipeline)
        {
            var before = IsAnalysis ? _settings.Current.AnalysisPipeline : IsLocal ? _settings.Current.CurrentPipeline() : null;
            foreach (var node in pipeline.Nodes.Where(n => n.Database?.Storage is { } s && (s.HasLimit || s.HasArchiveLimit)))
            {
                var storage = node.Database.Storage;
                var old = before?.Nodes.FirstOrDefault(n => n.Kind == NodeKind.StoreInDb && n.Database.Key == node.Database.Key)?.Database.Storage;
                if (old != null && old.ToString() == storage.ToString() && old.ArchiveFolder == storage.ArchiveFolder) continue;
                var folder = node.Database.Kind == DatabaseKind.Local && IsLocal ? RetentionService.ArchiveFolder(storage) : storage.ArchiveFolder;
                yield return node.Database.IsServer
                    ? $"{node.Title}: the traces older than {storage.KeepDays} days will be deleted from the server, every hour."
                    : $"{node.Title}: {storage.Describe(folder)}";
            }
        }

        private void Open()
        {
            if (_dialogs.AskOpenFile("Open a pipeline", Pipeline.FileFilter) is not { } path) return;
            try
            {
                var opened = Pipeline.Load(path);
                if (opened.Mode != Mode)
                {
                    Status = $"{Path.GetFileName(path)} is a pipeline of {(opened.IsAnalysis ? "Analysis" : "Live")}. Open it in that mode";
                    return;
                }

                Show(opened, true);
                Status = $"Opened {Path.GetFileName(path)}. Press Apply to use it";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                Status = $"Could not open {Path.GetFileName(path)}: {ex.Message}";
            }
        }

        private void SaveAs()
        {
            var pipeline = Build();
            if (_dialogs.AskSaveFile("Save the pipeline", Pipeline.FileFilter, pipeline.Name + ".pipeline.json") is not { } path) return;
            try
            {
                pipeline.WithoutSecrets().Save(path); // Passwords stay in the settings
                Status = $"Saved in {path}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Status = $"Could not save it: {ex.Message}";
            }
        }

        private async Task ApplyAsync()
        {
            var pipeline = Build();
            if (pipeline.Check(!IsLocal) is { Count: > 0 } problems)
            {
                Status = problems[0];
                return;
            }

            var warnings = new List<string>();
            if (!IsAnalysis && pipeline.LocalDatabase == null)
                warnings.Add("Nothing goes to the local database: Analysis, by default, will not see the new traces.");
            if (!pipeline.Nodes.Any(n => n.Kind == NodeKind.ShowInTab))
                warnings.Add(IsAnalysis ? "No tab shows the results." : "No tab shows the traces as they arrive.");
            warnings.AddRange(LimitChanges(pipeline));
            var where = IsAnalysis ? "It runs when you press Run." : IsLocal ? "If it is receiving, it starts again with this pipeline." : "The service changes its pipeline at once. The change is written in its Windows event log.";
            if (!_dialogs.Confirm(IsAnalysis ? "Apply the analysis pipeline" : "Apply the pipeline", string.Join("\n\n", warnings.Append(where)) + "\n\nApply it?")) return;

            if (IsLocal)
            {
                if (IsAnalysis) _settings.Current.AnalysisPipeline = pipeline;
                else _settings.Current.Pipeline = pipeline;
                _settings.Apply();
                Done();
                return;
            }

            var client = _connection.Client;
            try
            {
                var state = await Task.Run(() => client.SavePipeline(pipeline));
                if (client != _connection.Client) return;
                Show(state.Pipeline.Sanitized(), false);
                Done();
            }
            catch (InvalidOperationException ex)
            {
                Status = $"The service did not take it: {ex.Message}";
            }

            void Done()
            {
                if (LocalDatabase != null) _ = LocalDatabase.RefreshAsync();
                IsDirty = false;
                Status = "Applied: it is in use now";
                Applied?.Invoke(this, EventArgs.Empty);
            }
        }
    }
}
