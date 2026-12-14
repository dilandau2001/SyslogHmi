using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogHmi.ViewModels
{
    /// <summary>One value of a list, with its text.</summary>
    public sealed record Choice<T>(string Text, T Value);

    /// <summary>
    /// Part of the Settings tab about how long the traces stay. It shows the values of the traces in use: those of
    /// this application, or those of the service it is connected to.
    /// </summary>
    public sealed class StorageViewModel : ViewModelBase
    {
        private readonly SettingsService _settings;
        private readonly ITraceStore _store;
        private readonly IDialogService _dialogs;
        private readonly RetentionService _retention;
        private ServiceClient _shown; // The service whose values are on screen; null for this application
        private StorageSettings _saved = new();

        public StorageViewModel(SettingsService settings, ITraceStore store, IDialogService dialogs, RetentionService retention)
        {
            _settings = settings;
            _store = store;
            _dialogs = dialogs;
            _retention = retention;
            ChooseFolderCommand = new RelayCommand(_ => ArchiveFolder = _dialogs.AskFolder("Folder for the old traces") ?? ArchiveFolder, _ => IsLocal);
            CleanNowCommand = new AsyncRelayCommand(CleanNowAsync);
            Load();
        }

        public static IReadOnlyList<Choice<int>> Periods { get; } = [new("Every day", 1), new("Every week", 7), new("Every 30 days", 30)];
        public static IReadOnlyList<Choice<int>> Hours { get; } = Enumerable.Range(0, 24).Select(h => new Choice<int>($"{h:00}:00", h)).ToList();

        public static IReadOnlyList<Choice<ArchiveCompression>> Compressions { get; } =
        [
            new("Best: about 6 times smaller", ArchiveCompression.Best),
            new("Fast: about 4 times smaller", ArchiveCompression.Fast),
            new("None: plain CSV", ArchiveCompression.None)
        ];

        private ServiceClient Remote => _store is CurrentStore { IsLocal: false } current ? current.Store as ServiceClient : null;

        /// <summary>The values are those of this application.</summary>
        public bool IsLocal => _shown == null;

        /// <summary>The values could be read, so they can be changed.</summary>
        public bool IsReady { get; private set => SetProperty(ref field, value); } = true;

        public string Title => IsLocal ? "Old traces" : $"Old traces of {_shown.Place}";

        public int KeepDays { get; set { SetProperty(ref field, value); ChangedLimits(); } }
        public int MaxSizeMb { get; set { SetProperty(ref field, value); ChangedLimits(); } }

        /// <summary>Something removes old traces.</summary>
        public bool HasLimit => KeepDays > 0 || MaxSizeMb > 0;

        public int CleanEveryDays { get; set => SetProperty(ref field, value); } = 1;
        public int CleanHour { get; set => SetProperty(ref field, value); }
        public bool Archive { get; set => SetProperty(ref field, value); }
        public ArchiveCompression Compression { get; set => SetProperty(ref field, value); }
        public string ArchiveFolder { get; set => SetProperty(ref field, value); } = string.Empty;
        public int KeepArchivesDays { get; set => SetProperty(ref field, value); }
        public int MaxArchivesMb { get; set => SetProperty(ref field, value); }

        /// <summary>What the traces take and when the next cleaning is.</summary>
        public string Summary { get; private set => SetProperty(ref field, value); } = string.Empty;

        public ICommand ChooseFolderCommand { get; }
        public ICommand CleanNowCommand { get; }

        private void ChangedLimits() => OnPropertyChanged(nameof(HasLimit));

        /// <summary>Puts back the saved values.</summary>
        public void Load()
        {
            if (IsLocal) Show(_settings.Current.Storage, RetentionService.ArchiveFolder(_settings.Current.Storage));
            else Show(_saved, ArchiveFolder);
        }

        private void Show(StorageSettings s, string folder)
        {
            _saved = s;
            KeepDays = s.KeepDays;
            MaxSizeMb = s.MaxSizeMb;
            CleanEveryDays = s.CleanEveryDays;
            CleanHour = s.CleanHour;
            Archive = s.Archive;
            Compression = s.Compression;
            ArchiveFolder = folder;
            KeepArchivesDays = s.KeepArchivesDays;
            MaxArchivesMb = s.MaxArchivesMb;
        }

        /// <summary>Asks again what the traces take, and reads the values if the application has changed from its traces to a service or back.</summary>
        public async Task RefreshAsync()
        {
            var remote = Remote;
            if (remote != _shown)
            {
                _shown = remote;
                IsReady = remote == null;
                OnPropertyChanged(nameof(IsLocal));
                OnPropertyChanged(nameof(Title));
                if (remote == null) Load();
            }

            try
            {
                var settings = _settings.Current.Storage;
                var status = await Task.Run(() => remote?.GetStorage() ?? _retention.GetStatus(settings));
                if (remote != Remote) return; // It changed meanwhile, and another call is asking
                Summary = string.Join("\n", status.Summary);
                if (remote == null || IsReady) return;
                Show(status.Settings, status.Folder);
                IsReady = true;
            }
            catch (Exception ex)
            {
                if (remote == Remote) Summary = $"Could not read how the traces are stored: {ex.Message}";
            }
        }

        private StorageSettings Written() => new StorageSettings
        {
            KeepDays = KeepDays, MaxSizeMb = MaxSizeMb, CleanEveryDays = CleanEveryDays, CleanHour = CleanHour, Archive = Archive, Compression = Compression,
            ArchiveFolder = !IsLocal ? _saved.ArchiveFolder : ArchiveFolder?.Trim() == AppPaths.File("Archive") ? string.Empty : ArchiveFolder,
            KeepArchivesDays = KeepArchivesDays, MaxArchivesMb = MaxArchivesMb
        }.Sanitized();

        /// <summary>Asks before saving something that deletes traces. False if the user does not want to, or the values are not valid.</summary>
        public bool Confirm(out string problem)
        {
            problem = "Nothing was saved";
            if (!IsReady) return true; // They are not going to be saved
            var written = Written();
            if (IsLocal && written.ArchiveFolder.Length > 0 && !Path.IsPathFullyQualified(written.ArchiveFolder))
            {
                problem = @"Write the whole path of the folder for the old traces, for example D:\Logs";
                return false;
            }

            if (written.ToString() == _saved.ToString() && written.ArchiveFolder == _saved.ArchiveFolder) return true;
            return !(written.HasLimit || written.HasArchiveLimit) || _dialogs.Confirm(Title, $"{written.Describe(ArchiveFolder)}\n\nContinue?");
        }

        /// <summary>Takes the values to the settings of this application, which the caller saves.</summary>
        public void TakeTo(AppSettings settings)
        {
            if (IsLocal) settings.Storage = Written();
        }

        /// <summary>Sends the values to the service, if they are from one. Empty if all went well.</summary>
        public async Task<string> SendAsync()
        {
            if (_shown is not { } service || !IsReady) return string.Empty;
            var written = Written();
            if (written.ToString() == _saved.ToString()) return string.Empty;
            try
            {
                var status = await Task.Run(() => service.SaveStorage(written));
                if (service == _shown) Show(status.Settings, status.Folder);
                return string.Empty;
            }
            catch (InvalidOperationException ex)
            {
                return $"The service did not save how long the traces stay: {ex.Message}";
            }
        }

        /// <summary>Cleans with the saved values, without waiting for the hour.</summary>
        private async Task CleanNowAsync()
        {
            var remote = Remote;
            try
            {
                if (remote == null) _retention.Ask();
                else await Task.Run(remote.CleanStorage);
                Summary = "Cleaning now...";
                await Task.Delay(1500);
            }
            catch (InvalidOperationException ex)
            {
                Summary = ex.Message;
                return;
            }

            await RefreshAsync();
        }
    }
}
