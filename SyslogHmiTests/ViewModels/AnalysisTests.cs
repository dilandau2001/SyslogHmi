#nullable disable
using SyslogHmi.Ai;
using SyslogHmi.Models;
using SyslogHmi.Services;
using SyslogHmi.ViewModels;

namespace SyslogHmiTests.ViewModels;

/// <summary>The two modes of the window, and the analysis pipeline: from stored traces to results, files and other databases.</summary>
public class AnalysisTests : DatabaseTest
{
    private readonly SettingsService _settings = new(TestEnvironment.NewPath(".json"));
    private readonly FakeDialogs _dialogs = new() { Answer = true };

    public AnalysisTests() => _settings.Current.Ports(TestEnvironment.FreePort(), TestEnvironment.FreePort());

    private MainViewModel Main() => new(_settings, Database, _dialogs, new FakeService());

    [Fact]
    public async Task AnalysisReadsSourcesAndFillsResultsFilesAndDatabases()
    {
        await WindowContext.Enter();
        Database.SaveMessagesBulk([Trace("stored info"), Trace("stored error", SyslogSeverity.Error), Trace("stored debug", SyslogSeverity.Debug)]);
        var main = Main();
        await main.InitializeAsync();
        Assert.True(main.IsLive);
        main.ShowAnalysisCommand.Execute(null);
        Assert.Equal(["Stored traces", "SQL Analysis", "AI Chat", "Analysis pipeline", "Color Rules", "Settings"], main.Pages.Select(p => p.Title));
        Assert.Equal(main.ResultTabs[0], main.SelectedTraceTab);
        Assert.True(main.ResultTabs[0].IsResult);
        Assert.False(main.ResultTabs[0].Traces.CanFollow); // Results are not live

        // The default one: the last stored traces
        await main.RunAnalysisAsync();
        Assert.Equal(["stored debug", "stored error", "stored info"], main.ResultTabs[0].Messages.Select(m => m.Message));
        Assert.StartsWith("3 traces read", main.AnalysisStatus);

        // A CSV file too, errors apart in their own tab, and copied to a SQLite file
        var editor = main.AnalysisPipelineViewModel;
        Assert.Equal([NodeKind.Source, NodeKind.Discard, NodeKind.Filter, NodeKind.ShowInTab, NodeKind.StoreInDb, NodeKind.StoreInFile], editor.Palette.Select(p => p.Kind));
        Assert.Equal("Copy to DB", editor.Palette.Single(p => p.Kind == NodeKind.StoreInDb).Name);
        var (local, stored) = (editor.Nodes.Single(n => n.IsSource), editor.Nodes.Single(n => n.IsTab));
        var csv = TestEnvironment.NewPath(".csv");
        File.WriteAllText(csv, "Timestamp,Severity,Hostname,Message\n2026-01-01T00:00:00Z,Error,h,csv error\n");
        var file = editor.AddNode(NodeKind.Source, 40, 300);
        file.DatabaseKind = DatabaseKind.Csv;
        Assert.False(file.CanTest);
        _dialogs.File = csv;
        editor.ChooseDatabaseFileCommand.Execute(null);
        Assert.Equal(csv, file.DatabasePath);
        var errors = editor.AddNode(NodeKind.Filter, 200, 300);
        errors.FilterMenu.First(f => f.Name == "Severity").Command.Execute(null);
        errors.Filters[0].Options.Single(o => o.Name == "Error").IsChecked = true;
        var tab = editor.AddNode(NodeKind.ShowInTab, 400, 300);
        Assert.Equal("Results 1", tab.Title);
        var copy = editor.AddNode(NodeKind.StoreInDb, 400, 400);
        Assert.Equal((DatabaseKind.Sqlite, true), (copy.DatabaseKind, copy.HasFullLimits)); // Not the local one, which receives
        copy.DatabasePath = TestEnvironment.NewPath(".db");
        Assert.True(editor.Connect(file, stored) && editor.Connect(local, errors) && editor.Connect(file, errors) && editor.Connect(errors, tab) && editor.Connect(errors, copy));
        Assert.Empty(editor.Problems);

        // It runs what is on screen, also before Apply
        await main.RunAnalysisAsync();
        Assert.Equal(["Stored traces", "Results 1", "SQL Analysis", "AI Chat", "Analysis pipeline", "Color Rules", "Settings"], main.Pages.Select(p => p.Title));
        Assert.Equal(4, main.ResultTabs[0].Messages.Count);
        Assert.Equal(["csv error", "stored error"], main.ResultTabs[1].Messages.Select(m => m.Message).Order());
        using (var copied = new DatabaseService(copy.DatabasePath)) Assert.Equal(2, copied.GetTotalMessageCount());
        await ((AsyncRelayCommand)editor.ApplyCommand).ExecuteAsync(null);
        Assert.Contains("It runs when you press Run", _dialogs.Questions[^1]);
        Assert.Equal(6, _settings.Current.AnalysisPipeline.Nodes.Count);
        Assert.Equal(PipelineMode.Analysis, _settings.Current.AnalysisPipeline.Mode);

        // SQL Analysis and AI Chat read the local database, or the SQLite file of a Source
        var reader = editor.AddNode(NodeKind.Source, 40, 500);
        (reader.DatabaseKind, reader.DatabasePath, reader.Title) = (DatabaseKind.Sqlite, copy.DatabasePath, "Copies");
        Assert.Contains(editor.Problems, p => p.Contains("copies to the database it reads from"));
        editor.SelectedNode = reader;
        editor.Delete();
        reader = editor.AddNode(NodeKind.Source, 40, 500);
        (reader.DatabaseKind, reader.DatabasePath, reader.Title) = (DatabaseKind.Sqlite, copy.DatabasePath, "Copies");
        editor.SelectedNode = copy;
        editor.Delete();
        Assert.True(editor.Connect(reader, stored));
        Assert.Empty(editor.Problems);
        await ((AsyncRelayCommand)editor.ApplyCommand).ExecuteAsync(null);
        main.ShowPage(PageKind.Sql);
        Assert.True(main.ChoosesSource);
        Assert.Equal(["Local database", "Copies: SQLite file"], main.QueryChoices.Select(c => c.Text));
        main.SelectedQueryChoice = main.QueryChoices[1];
        main.SqlAnalysisViewModel.QueryText = "SELECT COUNT(*) FROM SyslogMessages";
        await main.SqlAnalysisViewModel.ExecuteQueryAsync();
        Assert.Equal(2L, main.SqlAnalysisViewModel.Table[0][0]);
        main.SelectedQueryChoice = main.QueryChoices[0];
        await main.SqlAnalysisViewModel.ExecuteQueryAsync();
        Assert.Equal(3L, main.SqlAnalysisViewModel.Table[0][0]);

        // The reception goes on in Analysis
        main.StartListeningCommand.Execute(null);
        Assert.True(main.IsListening, main.StatusMessage);
        main.ShowPage(PageKind.Pipeline);
        Assert.True(main.IsLive);
        main.ShowLiveCommand.Execute(null);
        Assert.Equal(PageKind.Pipeline, main.CurrentPage);
        main.Shutdown();
    }

    [Fact]
    public async Task AnAnalysisThatCannotRunSaysWhy()
    {
        await WindowContext.Enter();
        var main = Main();
        var editor = main.AnalysisPipelineViewModel;
        var source = editor.Nodes.Single(n => n.IsSource);
        source.DatabaseKind = DatabaseKind.Sqlite;
        Assert.Contains(editor.Problems, p => p.Contains("choose the SQLite file"));
        await main.RunAnalysisAsync();
        Assert.StartsWith("The analysis pipeline cannot run", main.AnalysisStatus);

        source.DatabasePath = Path.Combine(TestEnvironment.NewPath(""), "missing", "x.db");
        await main.RunAnalysisAsync();
        Assert.StartsWith("The analysis stopped", main.AnalysisStatus);
        Assert.Contains("is not there", main.AnalysisStatus);
        Assert.False(File.Exists(source.DatabasePath)); // A source is not made
        Assert.False(main.IsAnalysing);
        Assert.True(main.RunAnalysisCommand.CanExecute(null));

        // A pipeline of the other mode is not opened here
        var live = TestEnvironment.NewPath(".pipeline.json");
        Pipeline.Simple().Save(live);
        _dialogs.File = live;
        editor.OpenCommand.Execute(null);
        Assert.Contains("pipeline of Live", editor.Status);
        main.Shutdown();
    }

    [Fact]
    public void DatabaseBoxesAreChecked()
    {
        Pipeline With(params PipelineNode[] boxes)
        {
            var input = PipelineNode.Create(NodeKind.Input);
            var pipeline = new Pipeline { Nodes = [input, .. boxes] };
            pipeline.Links.AddRange(boxes.Select(b => new PipelineLink(input.Id, b.Id)));
            return pipeline;
        }

        PipelineNode Store(DatabaseKind kind, string path = "", string connection = "", string table = "SyslogMessages")
        {
            var node = PipelineNode.Create(NodeKind.StoreInDb);
            (node.Database.Kind, node.Database.Path, node.Database.Connection, node.Database.Table) = (kind, path, connection, table);
            return node;
        }

        Assert.Empty(With(Store(DatabaseKind.Local), Store(DatabaseKind.Sqlite, @"C:\x.db"), Store(DatabaseKind.SqlServer, connection: "Server=s;Database=d")).Check());
        Assert.Contains("Only one box can store in the local database", With(Store(DatabaseKind.Local), Store(DatabaseKind.Local)).Check());
        Assert.Contains(With(Store(DatabaseKind.Sqlite, @"C:\x.db"), Store(DatabaseKind.Sqlite, @"c:\X.db")).Check(), p => p.StartsWith("Two boxes store in the same database"));
        Assert.Contains(With(Store(DatabaseKind.Sqlite, "x.db")).Check(), p => p.Contains("whole path"));
        Assert.Empty(With(Store(DatabaseKind.Sqlite, @"logs\x.db")).Check(true)); // In the service, inside its Files folder
        Assert.Contains(With(Store(DatabaseKind.Sqlite, @"..\x.db")).Check(true), p => p.Contains("own Files folder"));
        Assert.Contains(With(Store(DatabaseKind.PostgreSql)).Check(), p => p.Contains("connection string"));
        Assert.Contains(With(Store(DatabaseKind.MySql, connection: "Server=s;Password=x")).Check(), p => p.Contains("its own box"));
        Assert.Contains(With(Store(DatabaseKind.MySql, connection: "Server=s;Pwd=x")).Check(), p => p.Contains("its own box"));
        Assert.Contains(With(Store(DatabaseKind.SqlServer, connection: "Server=s", table: "x; DROP TABLE y")).Check(), p => p.Contains("letters, digits"));
        Assert.Contains(With(Store(DatabaseKind.SqlServer, connection: "=;=")).Check(), p => p.Contains("not valid"));

        // Each mode has its own boxes
        var source = PipelineNode.Create(NodeKind.Source);
        var live = With(source);
        Assert.Contains(live.Check(), p => p.Contains("Source"));
        var analysis = Pipeline.Analysis();
        analysis.Nodes.Add(PipelineNode.Create(NodeKind.Resend));
        Assert.Contains(analysis.Check(), p => p.Contains("Resend"));
        Assert.Contains(new Pipeline { Mode = PipelineMode.Analysis }.Check(), p => p.Contains("Source"));

        // A Store in DB box cannot be a CSV file; the limits are only for Store in DB
        var csv = PipelineNode.Create(NodeKind.StoreInDb);
        csv.Database.Kind = DatabaseKind.Csv;
        var json = With(csv, source).ToJson();
        var back = Pipeline.FromJson(json);
        Assert.Equal(DatabaseKind.Local, back.Find(csv.Id).Database.Kind);
        Assert.NotNull(back.Find(csv.Id).Database.Storage);
        Assert.Null(back.Find(source.Id).Database.Storage);
    }

    [Fact]
    public void PasswordsAreNeverWrittenAsTheyAre()
    {
        var store = PipelineNode.Create(NodeKind.StoreInDb);
        (store.Database.Kind, store.Database.Connection, store.Database.Password) = (DatabaseKind.SqlServer, "Server=s;Database=d;User Id=u", "the-secret-1");
        _settings.Current.Pipeline.Nodes.Add(store);
        _settings.Current.Pipeline.Links.Add(new("input", store.Id));
        _settings.Save();
        var text = File.ReadAllText(_settings.Path);
        Assert.DoesNotContain("the-secret-1", text);
        Assert.Contains("ProtectedPassword", text, StringComparison.OrdinalIgnoreCase);
        var loaded = new SettingsService(_settings.Path).Current.Pipeline.Find(store.Id).Database;
        Assert.Equal(("the-secret-1", true), (loaded.Password, loaded.HasPassword));

        // Not in a file of a pipeline, nor in a copy for the web
        var without = _settings.Current.Pipeline.WithoutSecrets();
        Assert.DoesNotContain("the-secret-1", without.ToJson());
        Assert.DoesNotContain("ProtectedPassword", without.ToJson(), StringComparison.OrdinalIgnoreCase);
        Assert.True(without.Find(store.Id).Database.HasPassword);

        // A copy without it takes it back from the same box, if it points to the same server
        without.KeepPasswordsOf(_settings.Current.Pipeline);
        Assert.Equal("the-secret-1", without.Find(store.Id).Database.Password);
        var other = _settings.Current.Pipeline.WithoutSecrets();
        other.Find(store.Id).Database.Connection = "Server=evil;Database=d";
        other.KeepPasswordsOf(_settings.Current.Pipeline);
        Assert.Equal("", other.Find(store.Id).Database.Password);

        // In the editor, an empty password keeps the one it has, until it is forgotten
        var node = new PipelineNodeViewModel(_settings.Current.Pipeline.WithoutSecrets().Find(store.Id)); // As it comes from a service
        Assert.Contains("It has a password", node.PasswordHint);
        node.ForgetPasswordCommand.Execute(null);
        Assert.False(node.ForgetPasswordCommand.CanExecute(null));
        Assert.Contains("Kept encrypted", node.PasswordHint);
        node.DatabasePassword = "new";
        Assert.True(node.ToNode().Database.HasPassword);
    }

    [Fact]
    public void OldSettingsBecomeTheLivePipeline()
    {
        var path = TestEnvironment.NewPath(".json");
        File.WriteAllText(path, """{"TcpPort":1601,"UdpPort":1514,"LocalOnly":true,"MaxVisibleMessages":5000,"AdvancedMode":true,"Storage":{"KeepDays":30}}""");
        var s = new SettingsService(path).Current;
        Assert.Equal((1601, 1514, true, 5000, 30), (s.Tcp(), s.Udp(), s.In().LocalOnly, s.CurrentPipeline().Find("messages").Tab.Keep, s.Limits().KeepDays));
        Assert.Equal((PipelineMode.Live, PipelineMode.Analysis), (s.Pipeline.Mode, s.AnalysisPipeline.Mode));
        Assert.Null(s.Storage);

        // A pipeline of its own stays as it was
        File.WriteAllText(path, """{"TcpPort":1601,"Pipeline":{"Name":"Mine","Nodes":[{"Id":"i","Kind":"Input","Input":{"TcpPort":2601,"UdpPort":2514}}]}}""");
        s = new SettingsService(path).Current;
        Assert.Equal(("Mine", 2601), (s.Pipeline.Name, s.Tcp()));
    }

    [Fact]
    public void TheAiWorksWithTheSqlOfTheDatabase()
    {
        var source = new QuerySource(Database);
        var tools = new TraceTools(source);
        Assert.True(tools.IsSqlite);
        Assert.Equal(4, tools.Definitions().Count);
        Assert.Contains("SQLite", TraceAgent.SystemPrompt(tools));

        source.Database = new ServerTraceDatabase(new DatabaseOptions { Kind = DatabaseKind.PostgreSql, Connection = "Host=nowhere;Database=d", Table = "Logs" });
        Assert.False(tools.IsSqlite);
        Assert.Equal(("PostgreSQL", "Logs"), (source.Dialect, source.Table));
        Assert.Contains("query_traces", Assert.Single(tools.Definitions()).ToJsonString());
        var prompt = TraceAgent.SystemPrompt(tools);
        Assert.Contains("PostgreSQL", prompt);
        Assert.Contains("Table Logs", prompt);
        Assert.StartsWith("Error: with PostgreSQL only query_traces", tools.Run("search_traces", "{}", 1000, CancellationToken.None).Result);
        Assert.Equal(0, source.GetSizeOnDisk());
        Assert.StartsWith("PostgreSQL nowhere/d", source.Place);
        source.Database = null;
        Assert.True(tools.IsSqlite);
    }
}

/// <summary>The About window: its links, and the details to report a problem.</summary>
public class AboutTests
{
    [Fact]
    public void LinksOpenAndDetailsAreCopied()
    {
        var opened = new List<string>();
        string copied = null;
        var about = new AboutViewModel(opened.Add, text => copied = text);
        Assert.Equal(["Source code", "Wiki", "Releases", "Changelog", "Report a problem"], about.Links.Select(l => l.Text));
        foreach (var link in about.Links) link.Open.Execute(null);
        Assert.Equal(about.Links.Select(l => l.Url), opened);
        Assert.All(opened, url => Assert.StartsWith("https://github.com/dilandau2001/SyslogHmi", url));

        about.CopyCommand.Execute(null);
        Assert.Equal(("Copied", about.Details), (about.Status, copied));
        Assert.StartsWith($"DilanSyslogHmi {about.Version}\n.NET ", copied);
        Assert.Equal(AppPaths.DataDirectory, Environment.ExpandEnvironmentVariables(about.DataFolder));
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        Assert.Equal(@"%APPDATA%\SyslogHmi", AboutViewModel.Shorten(Path.Combine(roaming, "SyslogHmi")));
        Assert.Equal(@"D:\Data", AboutViewModel.Shorten(@"D:\Data"));

        // A busy clipboard, or no browser, is told
        about = new AboutViewModel(_ => throw new System.ComponentModel.Win32Exception("no browser"), _ => throw new System.Runtime.InteropServices.COMException("busy"));
        about.CopyCommand.Execute(null);
        Assert.Contains("try again", about.Status);
        about.Links[1].Open.Execute(null);
        Assert.Equal("Could not open https://github.com/dilandau2001/SyslogHmi/wiki: no browser", about.Status);
    }
}
