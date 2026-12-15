using System.Data;
using System.Linq;
using System.Windows.Controls;
using System.Windows.Data;
using SyslogHmi.ViewModels;

namespace SyslogHmi.Views
{
    public partial class SqlAnalysisView : UserControl
    {
        public SqlAnalysisView() => InitializeComponent();

        private void Example_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var list = (ComboBox)sender;
            if (list.SelectedIndex < 0 || list.DataContext is not SqlAnalysisViewModel viewModel) return;
            viewModel.UseExampleCommand.Execute(SqlAnalysisViewModel.ExampleQueries[list.SelectedIndex].Sql);
            Dispatcher.BeginInvoke(() =>
            {
                // Back to its title, so the same example can be chosen again
                list.SelectedIndex = -1;
                list.Text = "Example queries";
            });
        }

        /// <summary>A column called "COUNT(*)" is a path expression for a binding: the column is taken by its position instead.</summary>
        private void Table_AutoGeneratingColumn(object sender, DataGridAutoGeneratingColumnEventArgs e)
        {
            var table = ((DataView)((DataGrid)sender).ItemsSource)?.Table;
            if (table == null || e.Column is not DataGridBoundColumn column) return;
            var index = table.Columns.Cast<DataColumn>().ToList().FindIndex(c => c.ColumnName == e.PropertyName);
            column.Binding = new Binding($"Row.ItemArray[{index}]") { Mode = BindingMode.OneWay };
            column.CanUserSort = e.PropertyName.All(c => char.IsLetterOrDigit(c) || c == '_');
            column.Header = new TextBlock { Text = e.PropertyName, ToolTip = column.CanUserSort ? "Click to sort by this column" : "Column of the query. Use ORDER BY to sort by it" };
        }
    }
}
