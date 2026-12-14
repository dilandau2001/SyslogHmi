using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using SyslogHmi.ViewModels;

namespace SyslogHmi.Views
{
    public partial class SettingsView : UserControl
    {
        private SettingsViewModel _viewModel;

        public SettingsView() => InitializeComponent();

        private async void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (Root.DataContext is not SettingsViewModel viewModel) return;
            if (_viewModel == null)
            {
                _viewModel = viewModel;
                viewModel.PropertyChanged += OnPropertyChanged;
                viewModel.Service.PropertyChanged += (_, change) =>
                {
                    if (change.PropertyName == nameof(ServiceViewModel.Password) && WebPasswordBox.Password != viewModel.Service.Password) WebPasswordBox.Password = viewModel.Service.Password;
                };
            }

            if (IsVisible) viewModel.Service.Refresh();
            if (IsVisible) await viewModel.RefreshUsageAsync();
        }

        // A PasswordBox cannot be bound: the key goes one way, and the box is emptied once it is stored
        private void KeyBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            if (_viewModel != null && _viewModel.ApiKey != KeyBox.Password) _viewModel.ApiKey = KeyBox.Password;
        }

        private void WebPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            if (_viewModel != null && _viewModel.Service.Password != WebPasswordBox.Password) _viewModel.Service.Password = WebPasswordBox.Password;
        }

        private void OnPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SettingsViewModel.ApiKey) && KeyBox.Password != _viewModel.ApiKey) KeyBox.Password = _viewModel.ApiKey;
        }
    }
}
