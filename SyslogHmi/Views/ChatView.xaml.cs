using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SyslogHmi.ViewModels;

namespace SyslogHmi.Views
{
    public partial class ChatView : UserControl
    {
        private bool _atEnd = true;

        public ChatView() => InitializeComponent();

        private void Question_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
            e.Handled = true;
            var send = ((ChatViewModel)Root.DataContext).SendCommand;
            if (send.CanExecute(null)) send.Execute(null);
        }

        private void Suggestion_Click(object sender, RoutedEventArgs e) => QuestionBox.Focus();

        /// <summary>Follows the answer while the user is at the end, and stays still if they scrolled up to read.</summary>
        private void Scroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.OriginalSource != Scroll) return;
            if (e.ExtentHeightChange == 0) _atEnd = Scroll.VerticalOffset >= Scroll.ScrollableHeight - 4;
            else if (_atEnd) Scroll.ScrollToEnd();
        }
    }
}
