#nullable disable
using System.Net.Sockets;
using System.Text;
using SyslogHmi.Models;
using SyslogHmi.Services;
using SyslogHmi.ViewModels;

namespace SyslogHmiTests.ViewModels;

/// <summary>What 1.0.2 adds: and/or and dates in the filters, the numbers of the boxes, the order of the tabs...</summary>
public class FiltersAndTabsTests : DatabaseTest
{
    private readonly SettingsService _settings = new(TestEnvironment.NewPath(".json"));
    private readonly FakeDialogs _dialogs = new() { Answer = true };

    private static ColorCondition Text(string value) => new() { PropertyName = "Message", ComparisonType = ComparisonType.Contains, ComparisonValue = value };

    private static PipelineNode Node(NodeKind kind, string id, params ColorCondition[] conditions)
    {
        var node = PipelineNode.Create(kind);
        (node.Id, node.Title) = (id, id);
        node.Filter?.Conditions.AddRange(conditions);
        return node;
    }

    private MainViewModel Main()
    {
        if (_settings.Current.Pipeline == null) _settings.Current.Ports(TestEnvironment.FreePort(), TestEnvironment.FreePort());
        return new MainViewModel(_settings, Database, _dialogs, new FakeService());
    }

    private static string[] Read(TabOutput tab) => tab.ReadAfter(0, 1_000, out _).Select(m => m.Message).Reverse().ToArray();

    [Theory]
    [InlineData(NodeKind.Filter, ConditionMatch.All, "red blue")]
    [InlineData(NodeKind.Filter, ConditionMatch.Any, "red,blue,red blue")]
    [InlineData(NodeKind.Discard, ConditionMatch.All, "red,blue,green")]
    [InlineData(NodeKind.Discard, ConditionMatch.Any, "green")]
    public void AFilterNeedsAllItsConditionsOrAnyOfThem(NodeKind kind, ConditionMatch match, string expected)
    {
        var filter = Node(kind, "filter", Text("red"), Text("blue"));
        filter.Filter.Match = match;
        var pipeline = Pipeline.FromJson(new Pipeline { Nodes = [Node(NodeKind.Input, "in"), filter, Node(NodeKind.ShowInTab, "tab")], Links = [new("in", "filter"), new("filter", "tab")] }.ToJson());
        Assert.Equal(match, pipeline.Find("filter").Filter.Match); // It is kept in the file
        using var runner = new PipelineRunner(pipeline, null, n => new TabOutput(n.Id, n.Title, 100), TestEnvironment.NewPath(""));
        foreach (var text in new[] { "red", "blue", "green", "red blue" }) runner.Push("in", Trace(text));
        Assert.Equal(expected.Split(','), Read(runner.Tabs[0]));
    }

    /// <summary>One text or another with two filters side by side, or from two Source boxes of one database: each trace is there once.</summary>
    [Fact]
    public void ATraceThatPassesTwoFiltersIsOnceInTheTab()
    {
        Database.SaveMessagesBulk([Trace("red"), Trace("blue"), Trace("red blue"), Trace("green")]);
        var pipeline = new Pipeline
        {
            Mode = PipelineMode.Analysis,
            Nodes = [Node(NodeKind.Source, "one"), Node(NodeKind.Source, "two"), Node(NodeKind.Filter, "red", Text("red")), Node(NodeKind.Filter, "blue", Text("blue")), Node(NodeKind.ShowInTab, "tab")],
            Links = [new("one", "red"), new("two", "blue"), new("red", "tab"), new("blue", "tab")]
        };
        pipeline.Find("one").Database.Limit = 0;
        pipeline.Find("two").Database.Limit = 1; // Only the newest one: green
        Assert.Empty(pipeline.Check());
        using (var runner = new PipelineRunner(pipeline, null, n => new TabOutput(n.Id, n.Title, 0), ""))
        {
            var reads = 0;
            runner.RunAnalysis(node => { reads++; return PipelineRunner.ReadSource(node.Database, Database, "", CancellationToken.None); }, CancellationToken.None);
            Assert.Equal(1, reads);
            Assert.Equal(["red", "red blue"], Read(runner.Tabs[0]));
        }

        pipeline.Find("two").Database.Limit = 0;
        using (var runner = new PipelineRunner(pipeline, null, n => new TabOutput(n.Id, n.Title, 0), ""))
        {
            runner.RunAnalysis(node => PipelineRunner.ReadSource(node.Database, Database, "", CancellationToken.None), CancellationToken.None);
            Assert.Equal(["red", "blue", "red blue"], Read(runner.Tabs[0]));
        }
    }

    [Fact]
    public void DatesAreFilteredByRange()
    {
        var day = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var condition = new ColorCondition { PropertyName = "Timestamp", ComparisonType = ComparisonType.Between, ComparisonValue = "2026-12-01T08:00Z/2026-12-01T09:30Z" };
        bool At(double minutes) => condition.Evaluate(new SyslogMessage { Timestamp = day.AddMinutes(minutes) });
        Assert.Equal((false, true, true, false), (At(479.9), At(480), At(570.9), At(571))); // The last minute is included
        condition.ComparisonValue = "/2026-12-01T09:30Z";
        Assert.Equal((true, false), (At(0), At(600)));
        condition.ComparisonValue = "2026-12-01T09:30Z/";
        Assert.Equal((false, true), (At(0), At(600)));
        foreach (var wrong in new[] { null, "", "/", "2026-12-01", "x/y", "2026-12-02T00:00Z/2026-12-01T00:00Z", "a/b/c" }) Assert.Null(DateRange.Parse(wrong));

        // In the editor, in local time
        var filter = new RuleFilterViewModel(RuleField.All.Single(f => f.Name == "Date"));
        Assert.True(filter.IsDate && !filter.IsText);
        Assert.Contains("Choose a day", filter.Problem);
        (filter.FromDay, filter.FromTime) = (new DateTime(2026, 12, 1), "8");
        Assert.Contains("like 08:30", filter.Problem);
        (filter.FromTime, filter.ToDay, filter.ToTime) = ("8:15", new DateTime(2026, 12, 1), "07:00");
        Assert.Contains("ends before", filter.Problem);
        filter.ToTime = "09:45";
        Assert.Empty(filter.Problem);
        var made = filter.ToCondition();
        Assert.True(made.Evaluate(new SyslogMessage { Timestamp = new DateTime(2026, 12, 1, 9, 45, 30, DateTimeKind.Local).ToUniversalTime() }));
        Assert.False(made.Evaluate(new SyslogMessage { Timestamp = new DateTime(2026, 12, 1, 8, 14, 59, DateTimeKind.Local).ToUniversalTime() }));
        var again = RuleFilterViewModel.From(made);
        Assert.Equal((new DateTime(2026, 12, 1), "08:15", new DateTime(2026, 12, 1), "09:45"), (again.FromDay, again.FromTime, again.ToDay, again.ToTime));
        Assert.Equal("Date from 2026-12-01 08:15 to 2026-12-01 09:45", new ColorRule { Conditions = [made] }.Summary);

        var box = Node(NodeKind.Filter, "f", new ColorCondition { PropertyName = "Timestamp", ComparisonType = ComparisonType.Between, ComparisonValue = "nonsense" });
        Assert.Contains(new Pipeline { Nodes = [box] }.Check(), p => p.Contains("range of dates"));
    }

    [Fact]
    public void ARuleWithAnyFilterIsStored()
    {
        var form = new ColorRuleFormViewModel();
        ColorRule saved = null;
        form.RuleSaved += (_, rule) => saved = rule;
        foreach (var text in new[] { "red", "blue" })
        {
            form.FilterMenu.Single(f => f.Name == "Message").Command.Execute(null);
            form.Filters[^1].Value = text;
        }

        form.Match = ConditionMatch.Any;
        form.SaveRuleCommand.Execute(null);
        Assert.Equal("Message contains \"red\" or Message contains \"blue\"", saved.Summary);
        Database.SaveColorRule(saved);
        var stored = Database.GetAllColorRules().Single();
        Assert.Equal(ConditionMatch.Any, stored.Match);
        Assert.True(stored.Matches(Trace("blue")));
        Assert.Equal(ConditionMatch.Any, RuleDto.From(stored).ToRule().Rule.Match); // Also through the service
        form.LoadRuleForEditing(stored);
        Assert.Equal(ConditionMatch.Any, form.Match);
        form.Reset();
        Assert.Equal(ConditionMatch.All, form.Match);
    }

    [Fact]
    public void TheUnknownSeverityOfBeforeIsNotice()
    {
        var path = TestEnvironment.NewPath(".db");
        using (var database = new DatabaseService(path)) database.SaveMessagesBulk([Trace("odd"), Trace("bad", SyslogSeverity.Error)]);
        using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
        {
            raw.Open();
            using var command = raw.CreateCommand();
            command.CommandText = "UPDATE SyslogMessages SET Severity = -1, SeverityName = 'Unknown' WHERE Message = 'odd'; PRAGMA user_version = 2";
            command.ExecuteNonQuery();
        }

        using (var database = new DatabaseService(path))
        {
            Assert.Equal([SyslogSeverity.Error, SyslogSeverity.Notice], database.GetLastMessages(10).Select(m => m.Severity));
            Assert.Equal("Notice", database.ExecuteQuery("SELECT SeverityName FROM SyslogMessages WHERE Severity = 5", 5).Rows.Single()[0]);
        }

        Assert.Equal(8, SeverityOptionViewModel.Severities(true).Count);

        // A condition of 1.0.1 that also had the unknown one can still be edited
        var filter = RuleFilterViewModel.From(new ColorCondition { PropertyName = "Severity", ComparisonValue = "3", AlternativeValues = ["-1"] });
        Assert.False(filter.IsFixed);
        Assert.Equal(["Error"], filter.Options.Where(o => o.IsChecked).Select(o => o.Name));
        Assert.True(RuleFilterViewModel.From(new ColorCondition { PropertyName = "Severity", ComparisonValue = "-1" }).IsFixed);
    }

    /// <summary>The boxes say what there is from the start, and Clear list only empties the tab.</summary>
    [Fact]
    public async Task TheBoxesCountWhatIsLoadedAndStored()
    {
        await WindowContext.Enter();
        Database.SaveMessagesBulk(Enumerable.Range(0, 5).Select(i => Trace("stored " + i)));
        var main = Main();
        var editor = main.PipelineViewModel;
        string Count(NodeKind kind) => editor.Nodes.Single(n => n.Kind == kind).CountText;
        await main.InitializeAsync();
        await editor.RefreshCountsAsync();
        Assert.Equal(("", "5 in the list", "5 stored"), (Count(NodeKind.Input), Count(NodeKind.ShowInTab), Count(NodeKind.StoreInDb)));

        main.StartListeningCommand.Execute(null);
        Assert.True(main.IsListening, main.StatusMessage);
        await editor.RefreshCountsAsync();
        Assert.Equal(("0 received", "5 in the list", "5 stored"), (Count(NodeKind.Input), Count(NodeKind.ShowInTab), Count(NodeKind.StoreInDb)));
        async Task Send(string text)
        {
            var stored = main.StoredCount;
            using (var udp = new UdpClient()) await udp.SendAsync(Encoding.UTF8.GetBytes($"<14>Oct 11 22:14:15 h app: {text}"), "127.0.0.1", _settings.Current.Udp());
            await Wait.Until(() => { main.Refresh(); return main.StoredCount == stored + 1 && main.Messages.Any(m => m.Message == text); }, "it arrives");
            await editor.RefreshCountsAsync();
        }

        await Send("new");
        Assert.Equal(("1 received", "6 in the list", "6 stored"), (Count(NodeKind.Input), Count(NodeKind.ShowInTab), Count(NodeKind.StoreInDb)));
        main.ClearMessagesCommand.Execute(null);
        await editor.RefreshCountsAsync();
        Assert.Equal(("1 received", "0 in the list", "6 stored"), (Count(NodeKind.Input), Count(NodeKind.ShowInTab), Count(NodeKind.StoreInDb)));
        await Send("after");
        Assert.Equal(("2 received", "1 in the list", "7 stored"), (Count(NodeKind.Input), Count(NodeKind.ShowInTab), Count(NodeKind.StoreInDb)));
        main.Shutdown();
    }

    [Fact]
    public async Task ASourceWithZeroReadsEverything()
    {
        await WindowContext.Enter();
        Database.SaveMessagesBulk(Enumerable.Range(0, 120_500).Select(i => Trace(i.ToString())).ToList());
        var main = Main();
        var editor = main.AnalysisPipelineViewModel;
        var source = editor.Nodes.Single(n => n.IsSource);
        source.DatabaseLimit = 0;
        await ((AsyncRelayCommand)editor.ApplyCommand).ExecuteAsync(null);
        Assert.Equal(0, new SettingsService(_settings.Path).Current.AnalysisPipeline.Find("local").Database.Limit); // It is remembered
        await main.RunAnalysisAsync();
        Assert.Equal((120_500, "120499", "0"), (main.ResultTabs[0].Messages.Count, main.ResultTabs[0].Messages[0].Message, main.ResultTabs[0].Messages[^1].Message));
        Assert.DoesNotContain("newest", main.AnalysisStatus);

        // A tab with a limit says what it leaves out
        editor.Nodes.Single(n => n.IsTab).TabKeep = 1_000;
        await main.RunAnalysisAsync();
        Assert.Equal((1_000, "120499"), (main.ResultTabs[0].Messages.Count, main.ResultTabs[0].Messages[0].Message));
        Assert.Contains("Stored traces shows the newest", main.AnalysisStatus);
        main.Shutdown();

        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => PipelineRunner.ReadSource(new DatabaseOptions { Limit = 0 }, Database, "", stop.Token));
    }

    [Fact]
    public void TheTabsKeepTheirOrder()
    {
        var main = Main();
        string[] Titles() => main.Pages.Select(p => p.Title).ToArray();
        Assert.Equal(["Messages", "Pipeline", "Color Rules", "Settings"], Titles());
        var selected = main.SelectedPage;
        main.MovePage(main.Pages[0], 2);
        Assert.Equal(["Pipeline", "Color Rules", "Messages", "Settings"], Titles());
        Assert.Equal(selected, main.SelectedPage);
        main.MovePage(main.Pages[3], 99); // Already the last one
        main.Mode = PipelineMode.Analysis;
        main.MovePage(main.Pages[^1], 0);
        Assert.Equal("Settings", Titles()[0]);
        main.Mode = PipelineMode.Live;
        Assert.Equal(["Pipeline", "Color Rules", "Messages", "Settings"], Titles()); // Each mode has its own
        main.Shutdown();

        // The next time, with one more tab in the pipeline
        var settings = new SettingsService(_settings.Path);
        var tab = Node(NodeKind.ShowInTab, "errors");
        settings.Current.Pipeline.Nodes.Add(tab);
        settings.Current.Pipeline.Links.Add(new("input", "errors"));
        var again = new MainViewModel(settings, new DatabaseService(TestEnvironment.NewPath(".db")), _dialogs, new FakeService());
        Assert.Equal(["Pipeline", "Color Rules", "Messages", "errors", "Settings"], again.Pages.Select(p => p.Title));
        Assert.Equal("Messages", again.SelectedPage.Title); // It opens with the traces, wherever they are
        again.Shutdown();
    }

    [Fact]
    public void SaveAndDiscardNeedAChange()
    {
        var view = new SettingsViewModel(_settings, _dialogs, new FakeService());
        void Enabled(bool expected) => Assert.Equal((expected, expected), (view.SaveCommand.CanExecute(null), view.RevertCommand.CanExecute(null)));
        Enabled(false);
        view.Model = "other";
        Enabled(true);
        view.Model = "";
        Enabled(false); // Back to what was saved
        foreach (Action change in new Action[] { () => view.StartListeningOnLaunch ^= true, () => view.BaseUrl = "http://localhost:9/v1", () => view.ApiKey = "k", () => view.TemperatureText = "0.", () => view.MaxToolRounds++, () => view.TimeoutSeconds++ })
        {
            change();
            Enabled(true);
            view.RevertCommand.Execute(null);
            Assert.Equal("Changes discarded", view.Status);
            Enabled(false);
        }

        view.TemperatureText = "warm";
        view.SaveCommand.Execute(null);
        Assert.Contains("number", view.Status);
        Enabled(true);
        view.TemperatureText = "0,7";
        view.SaveCommand.Execute(null);
        Assert.Equal((0.7, "Saved"), (_settings.Current.Ai.Temperature, view.Status));
        Enabled(false);
        view.ApiKey = "secret";
        view.SaveCommand.Execute(null);
        Enabled(false);
        view.ClearKeyCommand.Execute(null);
        Enabled(true);
    }

    [Fact]
    public void TracesAreCopiedAsText()
    {
        var one = Trace("first\tline\r\nsecond", SyslogSeverity.Error);
        var two = Trace("=HYPERLINK(1)");
        var end = Environment.NewLine;
        Assert.Equal($"first\tline\r\nsecond{end}=HYPERLINK(1)", TraceText.Messages([one, two]));
        Assert.Equal($"<14>=HYPERLINK(1)", TraceText.Originals([two]));
        Assert.Equal($"Severity\tMessage{end}Error\tfirst line second{end}Info\t'=HYPERLINK(1)", TraceText.Table([one, two], [("Severity", "Severity"), ("Message", "Message")]));
    }
}
