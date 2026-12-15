using System.Windows;
using System.Windows.Input;
using SyslogHmi.ViewModels;

namespace SyslogHmi.Views
{
    /// <summary>Version, license and links of the application.</summary>
    public partial class AboutWindow : Window
    {
        public AboutWindow(AboutViewModel viewModel)
        {
            DataContext = viewModel;
            InitializeComponent();
        }

        private void Close_Executed(object sender, ExecutedRoutedEventArgs e) => Close();
    }
}
