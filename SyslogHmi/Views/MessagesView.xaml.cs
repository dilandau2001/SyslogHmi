using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using SyslogHmi.Models;
using SyslogHmi.ViewModels;

namespace SyslogHmi.Views
{
    /// <summary>List of traces with its filters and the detail of the selected one. Used by Messages and SQL Analysis.</summary>
    public partial class MessagesView : UserControl
    {
        private const int MaxSelection = 20_000;
        private TraceListViewModel _traces;
        private bool _restored;

        public MessagesView()
        {
            InitializeComponent();

            // The header does not inherit the tooltip of its column
            foreach (var column in TraceGrid.Columns)
            {
                var style = new Style(typeof(DataGridColumnHeader), (Style)TraceGrid.Resources["Header"]);
                style.Setters.Add(new Setter(ToolTipProperty, ToolTipService.GetToolTip(column)));
                column.HeaderStyle = style;
            }

            Loaded += (_, _) => RestoreColumns();
            DataContextChanged += (_, _) => Connect();
            TraceGrid.CommandBindings.Add(new CommandBinding(DataGrid.SelectAllCommand, SelectAll_Executed));
        }

        /// <summary>Name under which the columns of this list are remembered.</summary>
        public string GridName { get; set; } = "Messages";

        /// <summary>Keeps the visible columns, their order and width in the settings.</summary>
        public void SaveColumns()
        {
            if (!_restored || App.Settings == null) return; // Never shown: what was stored is still good
            App.Settings.Current.Columns[GridName] = TraceGrid.Columns.Select(c => new ColumnSettings
            {
                Name = (string)c.Header,
                Visible = c.Visibility == Visibility.Visible,
                Width = c.Width.IsStar ? 0 : c.ActualWidth,
                DisplayIndex = c.DisplayIndex
            }).ToList();
        }

        private void RestoreColumns()
        {
            if (_restored) return;
            _restored = true;
            if (App.Settings?.Current.Columns.GetValueOrDefault(GridName) is not { } stored) return;

            foreach (var saved in stored.OrderBy(c => c.DisplayIndex))
            {
                var column = TraceGrid.Columns.FirstOrDefault(c => (string)c.Header == saved.Name);
                if (column == null) continue;
                column.Visibility = saved.Visible ? Visibility.Visible : Visibility.Collapsed;
                if (saved.Width > 0 && !column.Width.IsStar) column.Width = Math.Clamp(saved.Width, 20, 2_000);
                if (saved.DisplayIndex >= 0 && saved.DisplayIndex < TraceGrid.Columns.Count) column.DisplayIndex = saved.DisplayIndex;
            }
        }

        /// <summary>The press of the right button chooses the trace under it, unless it is already one of the chosen ones.</summary>
        private void TraceGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            var item = e.OriginalSource as DependencyObject;
            while (item is not null and not DataGridRow) item = item is Visual ? VisualTreeHelper.GetParent(item) : LogicalTreeHelper.GetParent(item);
            if (item is DataGridRow { IsSelected: false } row) TraceGrid.SelectedItem = row.Item;
        }

        /// <summary>Puts a text in the clipboard. The tests change it, to leave alone the one of the user.</summary>
        internal Action<string> Copy { get; set; } = text =>
        {
            try { Clipboard.SetDataObject(text, true); }
            catch (System.Runtime.InteropServices.COMException) { MessageBox.Show("Another program is using the clipboard. Try again.", "Copy", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };

        /// <summary>The chosen traces, in the order of the list.</summary>
        private List<SyslogMessage> Chosen => TraceGrid.SelectedItems.OfType<TraceRow>().OrderBy(r => r.Index).Select(r => r.Trace).ToList();

        private void AddCopyItems(ItemsControl menu)
        {
            var traces = Chosen;
            void Add(string header, string hint, Func<string> text)
            {
                var item = new MenuItem { Header = header, ToolTip = hint, IsEnabled = traces.Count > 0 };
                ToolTipService.SetShowOnDisabled(item, true);
                item.Click += (_, _) => Copy(text());
                menu.Items.Add(item);
            }

            var several = traces.Count > 1 ? $" ({traces.Count:N0} traces)" : "";
            Add("Copy message" + several, "Copies the text of the chosen traces, one after another. Choose several with Ctrl or Shift", () => TraceText.Messages(traces));
            Add("Copy original text" + several, "Copies the chosen traces as they were received, with their headers", () => TraceText.Originals(traces));
            Add("Copy columns" + several, "Copies the visible columns of the chosen traces with their names, to paste them in a spreadsheet", () =>
                TraceText.Table(traces, TraceGrid.Columns.Where(c => c.Visibility == Visibility.Visible).OrderBy(c => c.DisplayIndex).Select(c => ((string)c.Header, c.SortMemberPath)).ToList()));
            menu.Items.Add(new Separator());
        }

        /// <summary>Fills the menu each time it opens, so the marks always show the real state.</summary>
        internal void GridMenu_Opened(object sender, RoutedEventArgs e)
        {
            var menu = (ContextMenu)sender;
            menu.Items.Clear();
            AddCopyItems(menu);
            foreach (var column in TraceGrid.Columns)
            {
                var item = new MenuItem { Header = column.Header, IsCheckable = true, IsChecked = column.Visibility == Visibility.Visible, StaysOpenOnClick = true, ToolTip = "Shows or hides this column" };
                item.Click += (_, _) =>
                {
                    // With every column hidden there would be no header to bring them back from
                    if (!item.IsChecked && TraceGrid.Columns.Count(c => c.Visibility == Visibility.Visible) == 1) item.IsChecked = true;
                    column.Visibility = item.IsChecked ? Visibility.Visible : Visibility.Collapsed;
                };
                menu.Items.Add(item);
            }
        }

        private void Connect()
        {
            if (_traces != null)
            {
                _traces.PropertyChanged -= OnTracesChanged;
                _traces.Moved -= OnMoved;
                _traces.SelectedMoved -= OnSelectedMoved;
            }

            _traces = (DataContext as TraceTabViewModel)?.Traces ?? (DataContext as MainViewModel)?.Traces ?? (DataContext as SqlAnalysisViewModel)?.Traces;
            if (_traces != null)
            {
                _traces.PropertyChanged += OnTracesChanged;
                _traces.Moved += OnMoved;
                _traces.SelectedMoved += OnSelectedMoved;
            }

            Actions.DataContext = DataContext is TraceTabViewModel or MainViewModel ? DataContext : null; // Only the Messages tab has these buttons
            Actions.Visibility = Actions.DataContext != null ? Visibility.Visible : Visibility.Collapsed;
        }

        // Without this, the click that closes the list on its own button opens it again
        private void FacilityPopup_Opened(object sender, EventArgs e) => FacilityButton.IsHitTestVisible = false;

        private void FacilityPopup_Closed(object sender, EventArgs e) =>
            Dispatcher.BeginInvoke(() => FacilityButton.IsHitTestVisible = true, System.Windows.Threading.DispatcherPriority.Input);

        private void OnTracesChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(TraceListViewModel.IsLive) && _traces.IsLive) FindScroll(TraceGrid)?.ScrollToTop();
            if (e.PropertyName == nameof(TraceListViewModel.IsSorted) && !_traces.IsSorted)
                foreach (var column in TraceGrid.Columns) column.SortDirection = null;
        }

        /// <summary>Follows the traces on screen to their new place, so they are seen still.</summary>
        private void OnMoved(object sender, int rows)
        {
            if (FindScroll(TraceGrid) is not { } scroll) return;
            var place = scroll.VerticalOffset + rows;
            TraceGrid.UpdateLayout(); // Until it knows the new rows it does not go further than the old ones
            scroll.ScrollToVerticalOffset(place);
        }

        private void OnSelectedMoved(object sender, EventArgs e)
        {
            if (_traces.SelectedRow is { } row) TraceGrid.ScrollIntoView(row);
        }

        /// <summary>Who moves the list wants to look at something: it stops following.</summary>
        private void TraceGrid_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (_traces is { IsLive: true } && e.VerticalChange != 0 && e.VerticalOffset > 0) _traces.IsLive = false;
        }

        /// <summary>The grid would block the window sorting a long list; the view model does it apart. A third click removes the order.</summary>
        private async void TraceGrid_Sorting(object sender, DataGridSortingEventArgs e)
        {
            e.Handled = true;
            if (_traces == null) return;
            ListSortDirection? next = e.Column.SortDirection switch
            {
                null => ListSortDirection.Ascending,
                ListSortDirection.Ascending => ListSortDirection.Descending,
                _ => null
            };
            foreach (var column in TraceGrid.Columns) column.SortDirection = null;
            e.Column.SortDirection = next;
            await _traces.SortAsync(next == null ? null : e.Column.SortMemberPath, next == ListSortDirection.Descending);
        }

        /// <summary>Selecting a million rows one by one would leave the window without answer.</summary>
        private void SelectAll_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (TraceGrid.Items.Count <= MaxSelection) TraceGrid.SelectAll();
            else MessageBox.Show(Window.GetWindow(this)!, $"There are more than {MaxSelection:N0} traces. To take them all use Export.", "Select all", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private static ScrollViewer FindScroll(DependencyObject parent)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if ((child as ScrollViewer ?? FindScroll(child)) is { } scroll) return scroll;
            }

            return null;
        }
    }
}
