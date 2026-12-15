using System;
using System.Windows;
using Microsoft.Win32;

namespace SyslogHmi.Services
{
    /// <summary>Questions to the user, apart from the view models so they can be tested.</summary>
    public interface IDialogService
    {
        /// <summary>File and format to export to; null if the user cancels.</summary>
        (string Path, ExportFormat Format)? AskExportFile(string filter);

        /// <summary>A CSV file to import; null if the user cancels.</summary>
        string AskImportFile();

        /// <summary>A folder; null if the user cancels.</summary>
        string AskFolder(string title);

        /// <summary>Yes or no, with no as the default.</summary>
        bool Confirm(string title, string question);

        /// <summary>A file to open; null if the user cancels.</summary>
        string AskOpenFile(string title, string filter) => null;

        /// <summary>Where to save a file; null if the user cancels.</summary>
        string AskSaveFile(string title, string filter, string name) => null;
    }

    /// <summary>The Windows dialogs.</summary>
    public sealed class DialogService : IDialogService
    {
        public string AskOpenFile(string title, string filter)
        {
            var dialog = new OpenFileDialog { Title = title, Filter = filter };
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        }

        public string AskSaveFile(string title, string filter, string name)
        {
            var dialog = new SaveFileDialog { Title = title, Filter = filter, FileName = name };
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        }

        public (string Path, ExportFormat Format)? AskExportFile(string filter)
        {
            var dialog = new SaveFileDialog { Title = "Export", Filter = filter, FileName = $"syslog_export_{DateTime.Now:yyyyMMdd_HHmmss}" };
            return dialog.ShowDialog() == true ? (dialog.FileName, (ExportFormat)(dialog.FilterIndex - 1)) : null;
        }

        public string AskImportFile()
        {
            var dialog = new OpenFileDialog { Title = "Import traces", Filter = "CSV (*.csv;*.csv.gz;*.tsv;*.txt)|*.csv;*.csv.gz;*.tsv;*.txt|All files|*.*" };
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        }

        public string AskFolder(string title)
        {
            var dialog = new OpenFolderDialog { Title = title };
            return dialog.ShowDialog() == true ? dialog.FolderName : null;
        }

        public bool Confirm(string title, string question) =>
            MessageBox.Show(question, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }
}
