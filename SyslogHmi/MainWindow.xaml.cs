using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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

        // The tabs are dragged to put them in order. The strip takes the mouse: the list would choose each tab it goes over
        private PageEntry _pressedTab;
        private Point _pressedAt;

        private void Tabs_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _pressedTab = (e.OriginalSource as FrameworkElement)?.DataContext as PageEntry;
            _pressedAt = e.GetPosition(TabStrip);
        }

        private void Tabs_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (_pressedTab == null || TabStrip.IsMouseCaptured) return;
            if (e.LeftButton != MouseButtonState.Pressed) _pressedTab = null;
            else if (Math.Abs(e.GetPosition(TabStrip).X - _pressedAt.X) > SystemParameters.MinimumHorizontalDragDistance * 2) TabStrip.CaptureMouse();
        }

        private void TabStrip_MouseMove(object sender, MouseEventArgs e)
        {
            if (_pressedTab != null && TabStrip.IsMouseCaptured) DragTab(_pressedTab, e.GetPosition(Tabs));
        }

        private void TabStrip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (TabStrip.IsMouseCaptured) TabStrip.ReleaseMouseCapture();
            _pressedTab = null;
        }

        private void TabStrip_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (e.OriginalSource == TabStrip) _pressedTab = null;
        }

        /// <summary>The tab takes the place of the one under the mouse once it has passed the middle of it.</summary>
        internal void DragTab(PageEntry tab, Point at)
        {
            var now = _viewModel.Pages.IndexOf(tab);
            for (var i = 0; i < _viewModel.Pages.Count; i++)
            {
                if (i == now || Tabs.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem item) continue;
                var place = item.TransformToAncestor(Tabs).TransformBounds(new Rect(item.RenderSize));
                if (!place.Contains(at)) continue;
                var middle = place.Left + place.Width / 2;
                if (i < now ? at.X < middle : at.X > middle) _viewModel.MovePage(tab, i);
                return;
            }
        }

        private void MoveTabLeft_Click(object sender, RoutedEventArgs e) => MoveTab(sender, -1);
        private void MoveTabRight_Click(object sender, RoutedEventArgs e) => MoveTab(sender, 1);

        private void MoveTab(object sender, int step)
        {
            if ((sender as FrameworkElement)?.DataContext is PageEntry tab) _viewModel.MovePage(tab, _viewModel.Pages.IndexOf(tab) + step);
        }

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
