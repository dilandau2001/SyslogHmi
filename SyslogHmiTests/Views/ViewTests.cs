#nullable disable
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using SyslogHmi;
using SyslogHmi.Converters;
using SyslogHmi.Models;
using SyslogHmi.Services;
using SyslogHmi.ViewModels;

namespace SyslogHmiTests.Views;

public class ViewTests : DatabaseTest
{
    /// <summary>Collects the binding errors, which WPF only writes to its trace.</summary>
    private sealed class BindingErrors : TraceListener
    {
        public List<string> Messages { get; } = [];
        public override void Write(string message) { }
        public override void WriteLine(string message)
        {
            // The style of WPF itself looks for the menu of an item that is not in an open one, or that no longer exists. It is not ours, and does no harm
            if (message.Contains("ContentAlignment; DataItem=null") && (message.Contains("target element is 'MenuItem'") || !message.Contains("target element is '"))) return;
            Messages.Add(message);
        }
    }

    [Fact]
    public void WindowShowsEveryTabAndRemembersItsColumns()
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try { UseWindow(); }
            catch (Exception ex) { failure = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "The window did not finish");
        if (failure != null) throw new InvalidOperationException(failure.ToString());
    }

    private void UseWindow()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var errors = new BindingErrors();
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
        PresentationTraceSources.DataBindingSource.Listeners.Add(errors);
        using (var seed = new DatabaseService())
        {
            seed.SaveMessagesBulk([Trace("one", SyslogSeverity.Error), Trace("two")]);
            seed.SaveColorRule(new ColorRule
            {
                Name = "errors", Format = new ColorFormat("Red", "White"),
                Conditions = [new ColorCondition { PropertyName = "Severity", ComparisonValue = "3" }]
            });
        }

        // The real start of the application, on the data folder of the tests
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        Pump(() => app.MainWindow is MainWindow { IsLoaded: true });
        var window = (MainWindow)app.MainWindow!;
        var main = (MainViewModel)window.DataContext;
        Pump(() => main.Messages.Count == 2);
        Assert.Equal("Red", main.Messages[1].BackgroundColor);

        main.ChatViewModel.Entries.Add(new ChatEntry { Role = ChatRole.Tool, Text = "query_traces", Sql = "SELECT 1", Detail = "1" });
        main.ColorRuleViewModel.SelectedRule = main.ColorRuleViewModel.ColorRules[0];
        foreach (var item in main.ColorRuleViewModel.FormViewModel.FilterMenu.Where(f => f.Command.CanExecute(null))) item.Command.Execute(null);
        var without = new List<string>();
        main.ConnectionViewModel.IsOpen = true;
        Pump();
        without.AddRange(ControlsWithoutToolTip(window.SourcePanel.Child));
        main.ConnectionViewModel.IsOpen = false;
        // Every tab of both modes
        foreach (var mode in new[] { PipelineMode.Analysis, PipelineMode.Live })
        {
            main.Mode = mode;
            foreach (var page in main.Pages.ToList())
            {
                main.SelectedPage = page;
                Pump();
                without.AddRange(ControlsWithoutToolTip(window).Select(c => $"{page.Title}: {c}"));
            }
        }

        // The results of the analysis, in their tab
        main.Mode = PipelineMode.Analysis;
        var run = main.RunAnalysisAsync();
        Pump(() => run.IsCompleted);
        Assert.Equal(2, main.ResultTabs[0].Messages.Count);
        Assert.Equal(main.ResultTabs[0], main.SelectedTraceTab);
        Pump();
        without.AddRange(ControlsWithoutToolTip(window));

        // The analysis pipeline, with a box of each kind and each database
        main.ShowPage(PageKind.AnalysisPipeline);
        Pump();
        var analysis = main.AnalysisPipelineViewModel;
        foreach (var item in analysis.Palette)
        {
            var node = analysis.AddNode(item.Kind, 600, 100);
            foreach (var kind in node.IsDatabaseBox ? node.DatabaseKinds.Select(k => k.Value).ToArray() : [default])
            {
                if (node.IsDatabaseBox) node.DatabaseKind = kind;
                Pump();
                without.AddRange(ControlsWithoutToolTip(window).Select(c => $"Analysis {item.Name} {kind}: {c}"));
            }
        }

        analysis.RevertCommand.Execute(null);

        // The live pipeline, with a box of each kind selected in turn, and two tabs of traces
        var before = App.Settings.Current.CurrentPipeline().Clone();
        main.ShowPage(PageKind.Pipeline);
        Pump();
        var editor = main.PipelineViewModel;
        editor.SelectedNode = editor.Nodes.Single(n => n.IsStore);
        Pump(() => main.LocalDatabase.Summary.Length > 0);
        without.AddRange(ControlsWithoutToolTip(window).Select(c => $"Local database: {c}"));
        foreach (var item in editor.Palette)
        {
            var node = editor.AddNode(item.Kind, 600, 100);
            if (node.IsFilter) node.FilterMenu.First(f => f.Name == "Severity").Command.Execute(null);
            if (node.IsFilter) node.FilterMenu.First(f => f.Name == "Message").Command.Execute(null);
            if (node.IsFilter) node.FilterMenu.First(f => f.Name == "Date").Command.Execute(null);
            if (node.IsFile) node.FileFormat = FileFormat.Csv;
            if (node.IsStore) node.DatabaseKind = DatabaseKind.SqlServer;
            Pump();
            without.AddRange(ControlsWithoutToolTip(window).Select(c => $"{item.Kind}: {c}"));
        }

        editor.SelectedLink = editor.Links[0];
        Pump();
        without.AddRange(ControlsWithoutToolTip(window));
        var tab2 = editor.Nodes.Last(n => n.IsTab);
        Assert.True(editor.Connect(editor.Nodes.First(n => n.IsInput), tab2));
        editor.Nodes.Where(n => !n.IsInput && editor.Links.All(l => l.To != n)).ToList().ForEach(n => { editor.SelectedNode = n; editor.Delete(); });
        editor.Nodes.Where(n => n.IsInput && editor.Links.All(l => l.From != n)).ToList().ForEach(n => { editor.SelectedNode = n; editor.Delete(); });
        Assert.Empty(editor.Problems);
        // As Apply does, without its question in a real window
        App.Settings.Current.Pipeline = editor.Build();
        App.Settings.Apply();
        var applied = (Task)typeof(MainViewModel).GetMethod("PipelineAppliedAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(main, null);
        Pump(() => applied.IsCompleted && main.TraceTabs.Count == 2);
        Assert.Contains(main.Pages, p => p.Tab == main.TraceTabs[1]); // Its own tab at the top
        main.SelectedPage = main.Pages.Single(p => p.Tab == main.TraceTabs[1]);
        Pump();
        without.AddRange(ControlsWithoutToolTip(window));
        App.Settings.Current.Pipeline = before;
        App.Settings.Apply();
        applied = (Task)typeof(MainViewModel).GetMethod("PipelineAppliedAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(main, null);
        Pump(() => applied.IsCompleted && main.TraceTabs.Count == 1 && main.Messages.Count == 2);

        // Copy with the right button, in the order of the list
        main.ShowPage(PageKind.Traces);
        Pump();
        var traces = window.Traces.TraceGrid;
        string copied = null;
        window.Traces.Copy = text => copied = text;
        MenuItem[] Menu()
        {
            window.Traces.GridMenu_Opened(traces.ContextMenu, null);
            return traces.ContextMenu!.Items.OfType<MenuItem>().ToArray();
        }

        void Click(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        traces.UnselectAll();
        Assert.Equal([false, false, false], Menu().Take(3).Select(i => i.IsEnabled));
        traces.SelectedItems.Add(main.Traces.Rows[1]);
        traces.SelectedItems.Add(main.Traces.Rows[0]);
        Assert.All(Menu(), i => Assert.NotNull(i.ToolTip));
        Assert.Contains("2 traces", (string)Menu()[0].Header);
        Click(Menu()[0]);
        Assert.Equal(string.Join(Environment.NewLine, new[] { main.Traces.Rows[0], main.Traces.Rows[1] }.Select(r => r.Trace.Message)), copied);
        Click(Menu()[2]);
        Assert.Equal((3, traces.Columns.Count(c => c.Visibility == Visibility.Visible)), (copied.Split(Environment.NewLine).Length, copied.Split(Environment.NewLine)[0].Split('\t').Length));
        Assert.Contains("Severity", copied);
        traces.UnselectAll();
        main.Traces.IsLive = true; // Choosing them paused the list

        // A tab is dragged over the next ones, and back
        var titles = main.Pages.Select(p => p.Title).ToArray();
        var first = main.Pages[0];
        Point Over(int tab, double part)
        {
            Pump();
            var item = (ListBoxItem)window.Tabs.ItemContainerGenerator.ContainerFromIndex(tab);
            return item.TranslatePoint(new Point(item.ActualWidth * part, item.ActualHeight / 2), window.Tabs);
        }

        window.DragTab(first, Over(1, 0.2));
        Assert.Equal(0, main.Pages.IndexOf(first)); // Not yet past the middle
        window.DragTab(first, Over(1, 0.8));
        Assert.Equal((1, first), (main.Pages.IndexOf(first), main.SelectedPage));
        window.DragTab(first, Over(0, 0.2));
        Assert.Equal(titles, main.Pages.Select(p => p.Title));
        var tabMenu = ((ListBoxItem)window.Tabs.ItemContainerGenerator.ContainerFromIndex(0)).ContextMenu!;
        Assert.All(tabMenu.Items.OfType<MenuItem>(), i => Assert.NotNull(i.ToolTip));

        // The About window
        var about = window.ShowAbout(false);
        Pump(() => about.IsLoaded);
        without.AddRange(ControlsWithoutToolTip(about).Select(c => $"About: {c}"));
        Assert.StartsWith("1.", ((AboutViewModel)about.DataContext).Version);
        System.Windows.Input.ApplicationCommands.Close.Execute(null, about);
        Pump(() => !about.IsVisible);

        Assert.Empty(without.Distinct());

        // What is being looked at stays in its place of the screen while others arrive
        main.ShowPage(PageKind.Traces);
        Assert.Equal(main.MainTab, main.SelectedTraceTab);
        main.Traces.Add(Enumerable.Range(0, 3_000).Select(i => Trace("before " + i)).ToList());
        Pump();
        var grid = window.Traces.TraceGrid;
        Assert.True(main.Traces.IsLive);
        grid.ScrollIntoView(main.Traces.Rows[500]);
        Pump(() => main.Traces.IsPaused); // Moving the list stops it
        grid.SelectedItem = main.Traces.Rows[495];
        Pump(() => main.Traces.Detail == "before 495");
        double Place() => ((DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(grid.SelectedItem)).TranslatePoint(new Point(), grid).Y;
        var place = Place();
        for (var i = 0; i < 20; i++)
        {
            main.Traces.Add(Enumerable.Range(0, 100).Select(n => Trace("after " + n)).ToList());
            Pump();
        }

        Assert.Equal((place, "before 495", 2_000), (Place(), main.Traces.Detail, main.Traces.NewCount));
        main.Traces.ShowNewCommand.Execute(null);
        Pump();
        Assert.Equal((place, "before 495", 2_495, 0), (Place(), main.Traces.Detail, grid.SelectedIndex, main.Traces.NewCount));
        main.Traces.IsLive = true;
        Pump();
        Assert.Null(grid.SelectedItem);

        // The grid does not know yet about the last rows: telling it later does not touch the selection either
        main.Traces.Add(Enumerable.Range(0, 100).Select(n => Trace("after " + n)).ToList());
        Assert.True(main.Traces.Rows.Count < main.Traces.Visible.Count);
        grid.SelectedItem = main.Traces.Rows[2];
        Pump(() => main.Traces.IsPaused);
        place = Place();
        main.Traces.Settle();
        Pump();
        Assert.Equal(main.Traces.Visible.Count, main.Traces.Rows.Count);
        Assert.Equal(("after 2", 2, place), (main.Traces.Detail, grid.SelectedIndex, Place()));
        main.Traces.IsLive = true;
        Pump();
        Assert.Equal("after 0", ((TraceRow)((DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0)).Item).Trace.Message);

        main.ShowPage(PageKind.Sql);
        main.SqlAnalysisViewModel.QueryText = "SELECT Severity, COUNT(*) FROM SyslogMessages GROUP BY Severity";
        main.SqlAnalysisViewModel.ExecuteQueryCommand.Execute(null);
        Pump(() => main.SqlAnalysisViewModel.IsTable);
        Pump();

        window.Traces.TraceGrid.Columns.Single(c => (string)c.Header == "Facility").Visibility = Visibility.Collapsed;
        window.Close();
        Pump();

        var stored = new SettingsService().Current;
        Assert.False(stored.Columns["Messages"].Single(c => c.Name == "Facility").Visible);
        Assert.True(stored.Window.Width > 0);

        // A second start shows what the first one left
        using var again = new DatabaseService(TestEnvironment.NewPath(".db"));
        App.Settings = new SettingsService();
        var second = new MainWindow(new MainViewModel(App.Settings, again, new FakeDialogs())) { ShowInTaskbar = false, ShowActivated = false };
        second.Show();
        Pump();
        Assert.Equal(Visibility.Collapsed, second.Traces.TraceGrid.Columns.Single(c => (string)c.Header == "Facility").Visibility);
        second.Close();
        Assert.True(errors.Messages.Count == 0, string.Join("\n", errors.Messages));
    }

    /// <summary>Controls the user can press or write in that do not explain themselves.</summary>
    private static IEnumerable<string> ControlsWithoutToolTip(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            var isControl = child is ButtonBase or TextBoxBase or PasswordBox or ComboBox or DatePicker or MenuItem or Expander;
            if (isControl && child is FrameworkElement { TemplatedParent: not Control, IsVisible: true } element)
            {
                // The text of an answer is read, not used
                if (element.ToolTip == null && element is not TextBox { IsReadOnly: true, BorderThickness.Left: 0 })
                    yield return $"{element.GetType().Name} {element.Name} {AutomationProperties.GetName(element)} {(element as ContentControl)?.Content}";
            }

            foreach (var name in ControlsWithoutToolTip(child)) yield return name;
        }
    }

    /// <summary>Lets the interface work until the condition is true.</summary>
    private static void Pump(Func<bool> condition = null)
    {
        for (var i = 0; i < 500; i++)
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            if (condition == null || condition()) return;
            Thread.Sleep(10);
        }

        Assert.Fail("The interface did not get there");
    }

    [Fact]
    public void Converters()
    {
        var c = CultureInfo.InvariantCulture;
        Assert.Equal(Visibility.Collapsed, new HasValueToVisibilityConverter().Convert("", null, null, c));
        Assert.Equal(Visibility.Visible, new HasValueToVisibilityConverter().Convert("x", null, null, c));
        Assert.Equal(Visibility.Visible, new BoolToVisibilityConverter().Convert(true, null, null, c));
        Assert.Equal(Visibility.Collapsed, new BoolToVisibilityConverter().Convert(null, null, null, c));
        Assert.Equal("a ↵ b", new SingleLineConverter().Convert("a\r\nb", null, null, c));
        Assert.Equal(Colors.Red, ((SolidColorBrush)new StringToColorBrushConverter().Convert("Red", null, null, c)).Color);
        Assert.Equal(Colors.Transparent, ((SolidColorBrush)new StringToColorBrushConverter().Convert("no color", null, null, c)).Color);
        var utc = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.StartsWith(utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", c), (string)new UtcToLocalConverter().Convert(utc, null, null, c));
    }
}
