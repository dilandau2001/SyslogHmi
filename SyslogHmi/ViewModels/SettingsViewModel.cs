using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using SyslogHmi.Ai;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogHmi.ViewModels
{
    /// <summary>The Settings tab. Nothing changes until Save.</summary>
    public sealed class SettingsViewModel : ViewModelBase
    {
        private readonly SettingsService _settings;
        private readonly ITraceStore _database;
        private readonly IDialogService _dialogs;

        public SettingsViewModel(SettingsService settings, ITraceStore database, IDialogService dialogs, IServiceManager service = null, RetentionService retention = null)
        {
            Storage = new StorageViewModel(settings, database, dialogs, retention ?? (database is DatabaseService own ? new RetentionService(own) : null));
            Service = new ServiceViewModel(settings, service ?? new ServiceManager(), dialogs);
            settings.Changed += (_, _) => StartListeningOnLaunch = settings.Current.StartListeningOnLaunch; // The service turns it off
            _settings = settings;
            _database = database;
            _dialogs = dialogs;
            SaveCommand = new AsyncRelayCommand(SaveAsync);
            RevertCommand = new RelayCommand(_ => { Load(); Status = "Changes discarded"; });
            TestConnectionCommand = new AsyncRelayCommand(TestConnectionAsync);
            ClearKeyCommand = new RelayCommand(_ => { HasStoredKey = false; ApiKey = string.Empty; }, _ => HasStoredKey);
            OpenDataFolderCommand = new RelayCommand(_ => OpenDataFolder());
            RefreshUsageCommand = new AsyncRelayCommand(RefreshUsageAsync);
            DeleteAllCommand = new AsyncRelayCommand(DeleteAllAsync, () => _database is not CurrentStore { IsLocal: false });
            DeleteImportedCommand = new AsyncRelayCommand(DeleteImportedAsync);
            Load();
        }

        /// <summary>The user deleted the imported traces.</summary>
        public event EventHandler ImportedDeleted;

        /// <summary>The user deleted every stored trace.</summary>
        public event EventHandler StoredMessagesDeleted;

        /// <summary>The Windows service and its web page.</summary>
        public ServiceViewModel Service { get; }

        // Reception
        public bool LocalOnly { get; set => SetProperty(ref field, value); }
        public bool StartListeningOnLaunch { get; set => SetProperty(ref field, value); }

        // Storage
        public int MaxVisibleMessages { get; set => SetProperty(ref field, value); }

        /// <summary>How long the traces stay.</summary>
        public StorageViewModel Storage { get; }

        public string Usage { get; private set => SetProperty(ref field, value); } = string.Empty;

        // Model
        public string BaseUrl
        {
            get;
            set
            {
                SetProperty(ref field, value);
                OnPropertyChanged(nameof(ServerWarning));
            }
        }

        public string Model { get; set => SetProperty(ref field, value); }

        /// <summary>A new key; empty keeps the stored one.</summary>
        public string ApiKey { get; set => SetProperty(ref field, value); } = string.Empty;

        public bool HasStoredKey { get; private set => SetProperty(ref field, value); }
        public double Temperature { get; set => SetProperty(ref field, value); }
        public int MaxToolRounds { get; set => SetProperty(ref field, value); }
        public int TimeoutSeconds { get; set => SetProperty(ref field, value); }
        public ObservableCollection<string> Models { get; } = [];
        public string ConnectionStatus { get; private set => SetProperty(ref field, value); } = string.Empty;

        public string ServerWarning =>
            ChatClient.IsExposed(BaseUrl) ? "The traces and the key travel without encryption to another computer. Use https if the server has it."
            : ChatClient.IsRemote(BaseUrl) ? "The traces the model reads are sent to that server."
            : string.Empty;

        public string Status { get; private set => SetProperty(ref field, value); } = string.Empty;
        public string DataFolder => AppPaths.DataDirectory;
        public string Version => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? string.Empty;

        public ICommand SaveCommand { get; }
        public ICommand RevertCommand { get; }
        public ICommand TestConnectionCommand { get; }
        public ICommand ClearKeyCommand { get; }
        public ICommand OpenDataFolderCommand { get; }
        public ICommand RefreshUsageCommand { get; }
        public ICommand DeleteAllCommand { get; }
        public ICommand DeleteImportedCommand { get; }

        private void Load()
        {
            var s = _settings.Current;
            LocalOnly = s.LocalOnly;
            StartListeningOnLaunch = s.StartListeningOnLaunch;
            MaxVisibleMessages = s.MaxVisibleMessages;
            Storage.Load();
            BaseUrl = s.Ai.BaseUrl;
            Model = s.Ai.Model;
            Temperature = s.Ai.Temperature;
            MaxToolRounds = s.Ai.MaxToolRounds;
            TimeoutSeconds = s.Ai.TimeoutSeconds;
            HasStoredKey = s.Ai.ProtectedApiKey.Length > 0;
            ApiKey = string.Empty;
        }

        private async Task SaveAsync()
        {
            string url;
            try { url = ChatClient.NormalizeUrl(BaseUrl); }
            catch (ModelException ex)
            {
                Status = ex.Message;
                return;
            }

            var s = _settings.Current;
            if (!Storage.Confirm(out var problem))
            {
                Status = problem;
                return;
            }

            s.LocalOnly = LocalOnly;
            s.StartListeningOnLaunch = StartListeningOnLaunch;
            s.MaxVisibleMessages = MaxVisibleMessages;
            Storage.TakeTo(s);

            // A stored key only goes to the server it was written for
            var sameServer = SameServer(url, s.Ai.BaseUrl);
            var key = ApiKey.Length > 0 ? SettingsService.Protect(ApiKey) : HasStoredKey && sameServer ? s.Ai.ProtectedApiKey : string.Empty;
            var keyForgotten = HasStoredKey && !sameServer && ApiKey.Length == 0;
            s.Ai = new AiSettings
            {
                BaseUrl = url,
                Model = Model?.Trim() ?? string.Empty,
                ProtectedApiKey = key,
                Temperature = Temperature,
                MaxToolRounds = MaxToolRounds,
                TimeoutSeconds = TimeoutSeconds
            };

            try
            {
                var refused = await Storage.SendAsync();
                _settings.Apply();
                if (refused.Length > 0)
                {
                    Status = refused;
                    return;
                }

                Load(); // Shows the values as they were stored
                Status = keyForgotten ? "Saved. The server changed, so its API key has to be written again if it needs one" : "Saved";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Status = $"Could not save: {ex.Message}";
            }
        }

        private static bool SameServer(string one, string other)
        {
            try { return new Uri(ChatClient.NormalizeUrl(one)).GetLeftPart(UriPartial.Authority) == new Uri(ChatClient.NormalizeUrl(other)).GetLeftPart(UriPartial.Authority); }
            catch (ModelException) { return false; }
        }

        private async Task TestConnectionAsync()
        {
            ConnectionStatus = "Connecting...";
            try
            {
                var stored = _settings.Current.Ai;
                var key = ApiKey.Length > 0 ? ApiKey : HasStoredKey && SameServer(BaseUrl, stored.BaseUrl) ? SettingsService.Unprotect(stored.ProtectedApiKey) : string.Empty;
                using var client = new ChatClient(new AiSettings { BaseUrl = BaseUrl }, key);
                var models = await client.ListModelsAsync(CancellationToken.None);
                var chosen = Model;
                Models.Clear();
                foreach (var model in models) Models.Add(model);
                Model = string.IsNullOrEmpty(chosen) ? models.FirstOrDefault() : chosen;
                ConnectionStatus = models.Count == 0 ? "Connected, but the server has no model"
                    : models.Contains(Model) ? $"Connected: {models.Count} models"
                    : $"Connected, but the server does not have {Model}";
            }
            catch (ModelException ex)
            {
                ConnectionStatus = ex.Message;
            }
        }

        public async Task RefreshUsageAsync()
        {
            try
            {
                var (count, size) = await Task.Run(() => (_database.GetTotalMessageCount(), _database.GetSizeOnDisk()));
                Usage = $"{count:N0} traces stored in {_database.Place}, {size / 1024.0 / 1024.0:N1} MB on disk";
            }
            catch (Exception ex)
            {
                Usage = $"Could not read the traces of {_database.Place}: {ex.Message}";
            }

            await Storage.RefreshAsync();
        }

        private async Task DeleteAllAsync()
        {
            if (!_dialogs.Confirm("Delete all the stored traces", "Every trace in the database will be deleted. This cannot be undone.\n\nDelete them?")) return;
            try
            {
                await Task.Run(_database.DeleteAllMessages);
                Status = "All the stored traces were deleted";
                StoredMessagesDeleted?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                Status = $"Could not delete the traces: {ex.Message}";
            }

            await RefreshUsageAsync();
        }

        private async Task DeleteImportedAsync()
        {
            if (!_dialogs.Confirm("Delete the imported traces", $"The traces imported from CSV files in {_database.Place} will be deleted. The received ones stay.\n\nDelete them?")) return;
            try
            {
                Status = $"{await Task.Run(() => _database.DeleteImported()):N0} imported traces were deleted";
                ImportedDeleted?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                Status = $"Could not delete the traces: {ex.Message}";
            }

            await RefreshUsageAsync();
        }

        private void OpenDataFolder()
        {
            try { Process.Start(new ProcessStartInfo(AppPaths.DataDirectory) { UseShellExecute = true }); }
            catch (Exception ex) { Status = ex.Message; }
        }
    }
}
