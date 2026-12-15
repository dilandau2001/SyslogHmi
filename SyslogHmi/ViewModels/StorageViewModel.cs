using System;
using System.Collections.Generic;
using System.Diagnostics;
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
    /// The local database, under the properties of its Store in DB box: what it takes, when it is cleaned, and buttons to
    /// clean it or delete traces. It is the database of this application, or of the service the window is connected to.
    /// Its limits are properties of the box.
    /// </summary>
    public sealed class StorageViewModel : ViewModelBase
    {
        private readonly SettingsService _settings;
        private readonly ITraceStore _store;
        private readonly IDialogService _dialogs;
        private readonly RetentionService _retention;

        public StorageViewModel(SettingsService settings, ITraceStore store, IDialogService dialogs, RetentionService retention)
        {
            _settings = settings;
            _store = store;
            _dialogs = dialogs;
            _retention = retention;
            CleanNowCommand = new AsyncRelayCommand(CleanNowAsync);
            RefreshCommand = new AsyncRelayCommand(RefreshAsync);
            DeleteAllCommand = new AsyncRelayCommand(DeleteAllAsync, () => IsLocal);
            DeleteImportedCommand = new AsyncRelayCommand(DeleteImportedAsync);
            OpenDataFolderCommand = new RelayCommand(_ => OpenDataFolder(), _ => IsLocal);
        }

        public static IReadOnlyList<Choice<int>> Periods { get; } = [new("Every day", 1), new("Every week", 7), new("Every 30 days", 30)];
        public static IReadOnlyList<Choice<int>> Hours { get; } = Enumerable.Range(0, 24).Select(h => new Choice<int>($"{h:00}:00", h)).ToList();

        public static IReadOnlyList<Choice<ArchiveCompression>> Compressions { get; } =
        [
            new("Best: about 6 times smaller", ArchiveCompression.Best),
            new("Fast: about 4 times smaller", ArchiveCompression.Fast),
            new("None: plain CSV", ArchiveCompression.None)
        ];

        /// <summary>The user deleted the imported traces.</summary>
        public event EventHandler ImportedDeleted;

        /// <summary>The user deleted every stored trace.</summary>
        public event EventHandler StoredMessagesDeleted;

        private ServiceClient Remote => _store is CurrentStore { IsLocal: false } current ? current.Store as ServiceClient : null;

        /// <summary>The database of this application, not of a service.</summary>
        public bool IsLocal => Remote == null;

        public string DataFolder => AppPaths.DataDirectory;

        /// <summary>What the traces take and when the next cleaning is.</summary>
        public string Summary { get; private set => SetProperty(ref field, value); } = string.Empty;

        public string Status { get; private set => SetProperty(ref field, value); } = string.Empty;

        public ICommand CleanNowCommand { get; }
        public ICommand RefreshCommand { get; }
        public ICommand DeleteAllCommand { get; }
        public ICommand DeleteImportedCommand { get; }
        public ICommand OpenDataFolderCommand { get; }

        /// <summary>Asks again what the traces take.</summary>
        public async Task RefreshAsync()
        {
            var remote = Remote;
            OnPropertyChanged(nameof(IsLocal));
            try
            {
                var settings = _settings.Current.LocalStorage;
                var (status, count, size) = await Task.Run(() => remote != null
                    ? (remote.GetStorage(), -1L, 0L)
                    : (_retention?.GetStatus(settings), _store.GetTotalMessageCount(), _store.GetSizeOnDisk()));
                if (remote != Remote) return; // It changed meanwhile, and another call is asking
                var lines = status?.Summary.ToList() ?? [];
                if (count >= 0 && status == null) lines.Insert(0, $"{count:N0} traces stored in {_store.Place}, {size / 1024.0 / 1024.0:N1} MB on disk");
                Summary = string.Join("\n", lines);
            }
            catch (Exception ex)
            {
                if (remote == Remote) Summary = $"Could not read how the traces are stored: {ex.Message}";
            }
        }

        /// <summary>Cleans with the saved values, without waiting for the hour.</summary>
        private async Task CleanNowAsync()
        {
            var remote = Remote;
            try
            {
                if (remote == null) _retention?.Ask();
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

        private async Task DeleteAllAsync()
        {
            if (!_dialogs.Confirm("Delete all the stored traces", "Every trace in the local database will be deleted. This cannot be undone.\n\nDelete them?")) return;
            try
            {
                await Task.Run(_store.DeleteAllMessages);
                Status = "All the stored traces were deleted";
                StoredMessagesDeleted?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                Status = $"Could not delete the traces: {ex.Message}";
            }

            await RefreshAsync();
        }

        private async Task DeleteImportedAsync()
        {
            if (!_dialogs.Confirm("Delete the imported traces", $"The traces imported from CSV files in {_store.Place} will be deleted. The received ones stay.\n\nDelete them?")) return;
            try
            {
                Status = $"{await Task.Run(() => _store.DeleteImported()):N0} imported traces were deleted";
                ImportedDeleted?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                Status = $"Could not delete the traces: {ex.Message}";
            }

            await RefreshAsync();
        }

        private void OpenDataFolder()
        {
            try { Process.Start(new ProcessStartInfo(AppPaths.DataDirectory) { UseShellExecute = true }); }
            catch (Exception ex) { Status = ex.Message; }
        }
    }
}
