using System.ComponentModel;
using System.Windows;
using SyslogHmi.Models;
using SyslogHmi.ViewModels;

namespace SyslogHmi
{
    /// <summary>Main window. It remembers its position and size.</summary>
    public partial class MainWindow : Window
    {
        private readonly MainViewModel _viewModel;

        public MainWindow(MainViewModel viewModel)
        {
            _viewModel = viewModel;
            DataContext = viewModel;
            InitializeComponent();
            viewModel.ConnectionViewModel.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(ConnectionViewModel.Password) && ServicePasswordBox.Password != viewModel.ConnectionViewModel.Password) ServicePasswordBox.Password = viewModel.ConnectionViewModel.Password;
            };
            RestorePosition(App.Settings.Current.Window);
            Loaded += async (_, _) => await _viewModel.InitializeAsync();
        }

        /// <summary>Shows the About window over this one.</summary>
        internal Views.AboutWindow ShowAbout(bool modal = true)
        {
            var about = new Views.AboutWindow(new AboutViewModel()) { Owner = this };
            if (modal) about.ShowDialog();
            else about.Show();
            return about;
        }

        private void About_Click(object sender, RoutedEventArgs e) => ShowAbout();

        private void About_Click(object sender, System.Windows.Input.ExecutedRoutedEventArgs e) => ShowAbout();

        private void RestorePosition(WindowSettings saved)
        {
            if (saved.Width < MinWidth || saved.Height < MinHeight) return;

            // A screen that is no longer connected would leave the window out of reach
            var screens = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            if (!screens.Contains(new Point(saved.Left + 100, saved.Top + 20))) return;

            WindowStartupLocation = WindowStartupLocation.Manual;
            (Left, Top, Width, Height) = (saved.Left, saved.Top, saved.Width, saved.Height);
            if (saved.Maximized) WindowState = WindowState.Maximized;
        }

        // A PasswordBox cannot be bound
        private void ServicePasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            if (_viewModel.ConnectionViewModel.Password != ServicePasswordBox.Password) _viewModel.ConnectionViewModel.Password = ServicePasswordBox.Password;
        }

        private void Exit_Click(object sender, RoutedEventArgs e) => Close();

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            App.Settings.Current.Window = new WindowSettings
            {
                Left = bounds.Left, Top = bounds.Top, Width = bounds.Width, Height = bounds.Height, Maximized = WindowState == WindowState.Maximized
            };
            Traces.SaveColumns();
            Sql.MessagesResult.SaveColumns();
            if (!_viewModel.Shutdown())
                MessageBox.Show("Some of the last traces could not be saved: the disk is full, very slow or the database is locked.", "DilanSyslogHmi", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
