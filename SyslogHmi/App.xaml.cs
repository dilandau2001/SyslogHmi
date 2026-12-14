using System;
using System.IO;
using System.Windows;
using Microsoft.Data.Sqlite;
using SyslogHmi.Services;
using SyslogHmi.ViewModels;

namespace SyslogHmi
{
    /// <summary>Starts the application and puts its pieces together.</summary>
    public partial class App : Application
    {
        /// <summary>Settings of the application. Views use them to remember their layout.</summary>
        public static SettingsService Settings { get; internal set; }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            try
            {
                Settings = new SettingsService();
                var viewModel = new MainViewModel(Settings, new DatabaseService(), new DialogService());
                new MainWindow(viewModel).Show();
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                MessageBox.Show($"The data in {AppPaths.DataDirectory} could not be opened:\n\n{ex.Message}", "DilanSyslogHmi", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
        }
    }
}
