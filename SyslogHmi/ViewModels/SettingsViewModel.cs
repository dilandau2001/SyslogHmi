using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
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
    /// <summary>The Settings tab: the AI model, the reception and the Windows service. Nothing changes until Save.</summary>
    public sealed class SettingsViewModel : ViewModelBase
    {
        private readonly SettingsService _settings;

        public SettingsViewModel(SettingsService settings, IDialogService dialogs, IServiceManager service = null)
        {
            Service = new ServiceViewModel(settings, service ?? new ServiceManager(), dialogs);
            settings.Changed += (_, _) => StartListeningOnLaunch = settings.Current.StartListeningOnLaunch; // The service turns it off
            _settings = settings;
            SaveCommand = new RelayCommand(_ => Save(), _ => HasChanges);
            RevertCommand = new RelayCommand(_ => { Load(); Status = "Changes discarded"; }, _ => HasChanges);
            TestConnectionCommand = new AsyncRelayCommand(TestConnectionAsync);
            ClearKeyCommand = new RelayCommand(_ => { HasStoredKey = false; ApiKey = string.Empty; }, _ => HasStoredKey);
            OpenDataFolderCommand = new RelayCommand(_ => OpenDataFolder());
            Load();
            PropertyChanged += (_, change) =>
            {
                if (_loading || change.PropertyName is nameof(HasChanges) or nameof(Status) or nameof(ConnectionStatus)) return;
                LookForChanges();
                if (HasChanges) Status = string.Empty;
            };
        }

        private bool _loading;

        /// <summary>Something is different from what is saved. Save and Discard changes are only enabled then.</summary>
        public bool HasChanges { get; private set => SetProperty(ref field, value); }

        private void LookForChanges()
        {
            var s = _settings.Current;
            var changed = StartListeningOnLaunch != s.StartListeningOnLaunch || (BaseUrl ?? "") != s.Ai.BaseUrl || (Model ?? "").Trim() != s.Ai.Model
                || ApiKey.Length > 0 || HasStoredKey != s.Ai.ProtectedApiKey.Length > 0
                || ParseNumber(TemperatureText) != s.Ai.Temperature || MaxToolRounds != s.Ai.MaxToolRounds || TimeoutSeconds != s.Ai.TimeoutSeconds;
            if (changed == HasChanges) return;
            HasChanges = changed;
            CommandManager.InvalidateRequerySuggested();
        }

        /// <summary>The Windows service and its web page.</summary>
        public ServiceViewModel Service { get; }

        // Reception
        public bool StartListeningOnLaunch { get; set => SetProperty(ref field, value); }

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
        public double Temperature { get => ParseNumber(TemperatureText) ?? _settings.Current.Ai.Temperature; set => TemperatureText = value.ToString(CultureInfo.InvariantCulture); }

        /// <summary>As it is being written: a number would lose the point of "0." before the next digit.</summary>
        public string TemperatureText { get; set => SetProperty(ref field, value); } = string.Empty;

        private static double? ParseNumber(string text) =>
            double.TryParse(text?.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : null;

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

        private void Load()
        {
            _loading = true;
            var s = _settings.Current;
            StartListeningOnLaunch = s.StartListeningOnLaunch;
            BaseUrl = s.Ai.BaseUrl;
            Model = s.Ai.Model;
            Temperature = s.Ai.Temperature;
            MaxToolRounds = s.Ai.MaxToolRounds;
            TimeoutSeconds = s.Ai.TimeoutSeconds;
            HasStoredKey = s.Ai.ProtectedApiKey.Length > 0;
            ApiKey = string.Empty;
            _loading = false;
            LookForChanges();
        }

        private void Save()
        {
            if (ParseNumber(TemperatureText) == null)
            {
                Status = "Write the temperature as a number from 0 to 2";
                return;
            }

            string url;
            try { url = ChatClient.NormalizeUrl(BaseUrl); }
            catch (ModelException ex)
            {
                Status = ex.Message;
                return;
            }

            var s = _settings.Current;
            s.StartListeningOnLaunch = StartListeningOnLaunch;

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
                _settings.Apply();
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

        private void OpenDataFolder()
        {
            try { Process.Start(new ProcessStartInfo(AppPaths.DataDirectory) { UseShellExecute = true }); }
            catch (Exception ex) { Status = ex.Message; }
        }
    }
}
