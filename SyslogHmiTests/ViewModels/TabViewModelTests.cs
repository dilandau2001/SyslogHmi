#nullable disable
using System.Net;
using System.Net.Sockets;
using SyslogHmi.Ai;
using SyslogHmi.Models;
using SyslogHmi.Services;
using SyslogHmi.ViewModels;
using SyslogHmiTests.Ai;

namespace SyslogHmiTests.ViewModels;

public class SqlAnalysisViewModelTests : DatabaseTest
{
    private readonly FakeDialogs _dialogs = new();
    private readonly SqlAnalysisViewModel _sql;

    public SqlAnalysisViewModelTests()
    {
        Database.SaveMessagesBulk([Trace("one", host: "a"), Trace("two", SyslogSeverity.Error, "b")]);
        _sql = new SqlAnalysisViewModel(Database, new ColorRuleViewModel(Database), _dialogs);
    }

    [Fact]
    public async Task TracesAreFilteredAndOnlyTheVisibleOnesExported()
    {
        await WindowContext.Enter();
        await _sql.ExecuteQueryAsync();
        Assert.Equal(2, _sql.Messages.Count);
        _sql.FilterViewModel.HostnameFilter = "b";
        Assert.Single(_sql.FilteredMessages);

        var path = TestEnvironment.NewPath(".log");
        _dialogs.Export = (path, ExportFormat.Text);
        _sql.ExportCommand.Execute(null);
        await Wait.Until(() => _sql.StatusMessage.Contains("exported"), "the export ends");

        Assert.Equal("<14>two", File.ReadAllText(path).Trim());
    }

    [Fact]
    public async Task OtherResultsAreATable()
    {
        await WindowContext.Enter();
        _sql.QueryText = "SELECT Hostname AS X, Hostname AS X, COUNT(*) FROM SyslogMessages GROUP BY Hostname";
        await _sql.ExecuteQueryAsync();

        Assert.True(_sql.IsTable);
        Assert.Equal(2, _sql.Table.Count);
        Assert.Equal(3, _sql.Table.Table!.Columns.Count);
        var path = TestEnvironment.NewPath(".csv");
        _dialogs.Export = (path, ExportFormat.Csv);
        _sql.ExportCommand.Execute(null);
        await Wait.Until(() => _sql.StatusMessage.Contains("exported"), "the export ends");
        Assert.Contains("a,a,1", File.ReadAllText(path));

        _sql.ClearResultsCommand.Execute(null);
        Assert.False(_sql.IsTable);
        Assert.False(_sql.ExportCommand.CanExecute(null));
    }

    [Fact]
    public async Task ErrorsAndCancellationAreShown()
    {
        await WindowContext.Enter();
        _sql.QueryText = "DROP TABLE SyslogMessages";
        await _sql.ExecuteQueryAsync();
        Assert.StartsWith("Error:", _sql.StatusMessage);

        _sql.QueryText = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT COUNT(*) FROM n";
        var running = _sql.ExecuteQueryAsync();
        await Task.Delay(200);
        _sql.CancelQueryCommand.Execute(null);
        await running;
        Assert.Equal("Query cancelled", _sql.StatusMessage);
        Assert.False(_sql.IsExecuting);
    }

    /// <summary>SQLite forgets an interruption that comes before the query starts: it went on for ever.</summary>
    [Fact]
    public async Task AQueryCancelledAsItStartsAlsoStops()
    {
        await WindowContext.Enter();
        const string endless = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT COUNT(*) FROM n";
        _sql.QueryText = endless;
        var running = _sql.ExecuteQueryAsync();
        _sql.CancelQueryCommand.Execute(null);
        await running.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("Query cancelled", _sql.StatusMessage);

        // At any moment of the start
        for (var i = 0; i < 100; i++)
        {
            using var stop = new CancellationTokenSource();
            var query = Task.Run(() => Database.ExecuteQuery(endless, 10, stop.Token));
            Thread.SpinWait(i * 500);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query.WaitAsync(TimeSpan.FromSeconds(30)));
        }

        Assert.Equal(2L, Database.ExecuteQuery("SELECT COUNT(*) FROM SyslogMessages", 1).Rows[0][0]); // And the next ones work
    }

    [Fact]
    public async Task EveryExampleRuns()
    {
        await WindowContext.Enter();
        foreach (var (_, sql) in SqlAnalysisViewModel.ExampleQueries)
        {
            _sql.UseExampleCommand.Execute(sql);
            await _sql.ExecuteQueryAsync();
            Assert.DoesNotContain("Error", _sql.StatusMessage);
            Assert.True(_sql.ResultCount > 0, sql);
        }

        _sql.ResetQueryCommand.Execute(null);
        Assert.Contains("LIMIT 100", _sql.QueryText);
    }
}

public class ChatViewModelTests : DatabaseTest
{
    private readonly SettingsService _settings = new(TestEnvironment.NewPath(".json"));

    private ChatViewModel Chat(FakeModel model) => new(_settings, Database, () => (model, new MemoryStream()));

    [Fact]
    public async Task ShowsTheToolsAndTheAnswer()
    {
        await WindowContext.Enter();
        Database.SaveMessagesBulk([Trace()]);
        var chat = Chat(new FakeModel(FakeModel.Call("query_traces", """{"sql":"SELECT COUNT(*) FROM SyslogMessages"}"""), FakeModel.Say("One")));
        string opened = null;
        chat.OpenQueryRequested += (_, sql) => opened = sql;
        chat.UseSuggestionCommand.Execute("how many?");

        await chat.SendAsync();
        await Wait.Until(() => chat.Entries.Count == 3, "the answer is shown");

        Assert.Equal([ChatRole.User, ChatRole.Tool, ChatRole.Assistant], chat.Entries.Select(e => e.Role));
        Assert.Equal("One", chat.Entries[2].Text);
        chat.OpenQueryCommand.Execute(chat.Entries[1].Sql);
        Assert.StartsWith("SELECT COUNT", opened);
        chat.NewChatCommand.Execute(null);
        Assert.Empty(chat.Entries);
    }

    [Fact]
    public async Task FailureKeepsTheQuestion()
    {
        await WindowContext.Enter();
        var chat = Chat(new FakeModel(FakeModel.Say("x")) { Failure = new ModelException("server down") });
        chat.Question = "hello";
        await chat.SendAsync();
        Assert.Equal((ChatRole.Error, "server down", "hello", false), (chat.Entries[^1].Role, chat.Entries[^1].Text, chat.Question, chat.IsBusy));
    }

    [Fact]
    public void SaysWhenTheTracesLeaveTheComputer()
    {
        var chat = Chat(new FakeModel(FakeModel.Say("x")));
        Assert.DoesNotContain("sent to that server", chat.ServerInfo);
        _settings.Current.Ai.BaseUrl = "https://ai.example.com/v1";
        _settings.Apply();
        Assert.Contains("sent to that server", chat.ServerInfo);
    }
}

public class SettingsViewModelTests : DatabaseTest
{
    private readonly SettingsService _settings = new(TestEnvironment.NewPath(".json"));
    private readonly FakeDialogs _dialogs = new();
    private readonly SettingsViewModel _view;

    public SettingsViewModelTests() => _view = new SettingsViewModel(_settings, _dialogs);

    [Fact]
    public void SavesWhatWasWritten()
    {
        _view.BaseUrl = "localhost:11434";
        _view.Model = " qwen ";
        _view.ApiKey = "sample-key";
        _view.StartListeningOnLaunch = true;
        _view.SaveCommand.Execute(null);

        Assert.Equal("Saved", _view.Status);
        Assert.Equal(("http://localhost:11434/v1", "qwen", true), (_settings.Current.Ai.BaseUrl, _settings.Current.Ai.Model, _settings.Current.StartListeningOnLaunch));
        Assert.Equal("sample-key", SettingsService.Unprotect(_settings.Current.Ai.ProtectedApiKey));
        Assert.Equal(("", true), (_view.ApiKey, _view.HasStoredKey));
    }

    [Fact]
    public void StoredKeyNeverGoesToAnotherServer()
    {
        _view.ApiKey = "sample-key";
        _view.SaveCommand.Execute(null);
        _view.BaseUrl = "https://other.example.com";
        _view.SaveCommand.Execute(null);
        Assert.Equal("", _settings.Current.Ai.ProtectedApiKey);
        Assert.Contains("again", _view.Status);
    }

    [Fact]
    public void WrongAddressIsNotSaved()
    {
        _view.BaseUrl = "ftp://x";
        _view.SaveCommand.Execute(null);
        Assert.Contains("not valid", _view.Status);
        _view.RevertCommand.Execute(null);
        Assert.Equal("http://localhost:1234/v1", _view.BaseUrl);
        _view.BaseUrl = "http://other.example.com";
        Assert.Contains("without encryption", _view.ServerWarning);
    }

    /// <summary>The limits of the local database are properties of its Store in DB box.</summary>
    [Fact]
    public async Task RetentionAsksFirst()
    {
        await WindowContext.Enter();
        var main = new MainViewModel(_settings, Database, _dialogs, new FakeService());
        var editor = main.PipelineViewModel;
        editor.SelectedNode = editor.Nodes.Single(n => n.IsStore);
        var store = editor.SelectedNode;
        Assert.True(store.HasFullLimits && editor.ShowsLocalDatabase);
        store.KeepDays = 7;
        await ((AsyncRelayCommand)editor.ApplyCommand).ExecuteAsync(null);
        Assert.Equal(0, _settings.Current.Limits().KeepDays);
        _dialogs.Answer = true;
        store.Archive = false;
        await ((AsyncRelayCommand)editor.ApplyCommand).ExecuteAsync(null);
        Assert.Equal(7, _settings.Current.Limits().KeepDays);
        Assert.Contains("DELETED", _dialogs.Questions[^1]);

        // It does not tell again if nothing of this changed
        editor.Name = "Other name";
        await ((AsyncRelayCommand)editor.ApplyCommand).ExecuteAsync(null);
        Assert.DoesNotContain("DELETED", _dialogs.Questions[^1]);
        store.Archive = true;
        store.ArchiveFolder = "Logs";
        Assert.Contains(editor.Problems, p => p.Contains("whole path"));
        _dialogs.Folder = @"C:\Logs";
        editor.ChooseArchiveFolderCommand.Execute(null);
        Assert.Empty(editor.Problems);
        await ((AsyncRelayCommand)editor.ApplyCommand).ExecuteAsync(null);
        Assert.Equal(@"C:\Logs", _settings.Current.Limits().ArchiveFolder);
        store.KeepDays = 99;
        editor.RevertCommand.Execute(null);
        Assert.Equal(7, editor.Nodes.Single(n => n.IsStore).KeepDays);
        main.Shutdown();
    }

    [Fact]
    public async Task DeletingEverythingAsksFirst()
    {
        await WindowContext.Enter();
        Database.SaveMessagesBulk([Trace()]);
        var local = new StorageViewModel(_settings, Database, _dialogs, new RetentionService(Database));
        local.DeleteAllCommand.Execute(null);
        await Wait.Until(() => _dialogs.Questions.Count == 1 && local.DeleteAllCommand.CanExecute(null), "it asks");
        Assert.Equal(1, Database.GetTotalMessageCount());

        _dialogs.Answer = true;
        local.DeleteAllCommand.Execute(null);
        await Wait.Until(() => local.Summary.Contains("0 traces"), "they are deleted: " + local.Summary);
    }

    [Fact]
    public async Task TestConnectionSaysWhenNobodyAnswers()
    {
        await WindowContext.Enter();
        using var taken = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        taken.Bind(new IPEndPoint(IPAddress.Loopback, 0)); // Bound but not listening: nobody else can answer there
        _view.BaseUrl = $"http://127.0.0.1:{((IPEndPoint)taken.LocalEndPoint!).Port}";
        _view.TestConnectionCommand.Execute(null);
        await Wait.Until(() => _view.ConnectionStatus.Contains("Is it running?"), "the error is shown");
    }
}

public class MainViewModelTests : DatabaseTest
{
    private readonly SettingsService _settings = new(TestEnvironment.NewPath(".json"));
    private readonly FakeDialogs _dialogs = new();

    private MainViewModel Main(Action<Pipeline> change = null)
    {
        _settings.Current.Ports(FreeTcpPort(), FreeUdpPort());
        change?.Invoke(_settings.Current.Pipeline);
        return new MainViewModel(_settings, Database, _dialogs);
    }

    private static int FreeTcpPort()
    {
        var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        try { return ((IPEndPoint)tcp.LocalEndpoint).Port; }
        finally { tcp.Stop(); }
    }

    private static int FreeUdpPort()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
    }

    [Fact]
    public async Task ReceivesShowsFiltersAndStores()
    {
        await WindowContext.Enter();
        var main = Main();
        main.StartListeningCommand.Execute(null);
        Assert.True(main.IsListening, main.StatusMessage);
        main.SendRandomSyslogCommand.Execute(null);
        await Wait.Until(() => { main.Refresh(); return main.TotalMessagesReceived == 100 && main.FilteredMessages.Count == 100; }, "the 100 traces arrive and are shown");

        main.FilterViewModel.MessageFilter = "nothing has this text";
        Assert.Empty(main.FilteredMessages);
        main.StopListeningCommand.Execute(null);
        Assert.False(main.IsListening);
        Assert.Equal(100, Database.GetTotalMessageCount());

        main.FilterViewModel.ClearFiltersCommand.Execute(null);
        main.SearchStoredCommand.Execute(null);
        await Wait.Until(() => main.SqlAnalysisViewModel.Messages.Count == 100, "the search ends");
        Assert.Equal(PageKind.Sql, main.CurrentPage);
        main.ShowLiveCommand.Execute(null);

        main.ClearMessagesCommand.Execute(null);
        Assert.Empty(main.Messages);
        Assert.Equal(100, Database.GetTotalMessageCount());
        Assert.True(main.Shutdown());
    }

    [Fact]
    public async Task LoadsTheLastTracesAndRemembersTheRest()
    {
        await WindowContext.Enter();
        Database.SaveMessagesBulk(Enumerable.Range(0, 1_500).Select(i => Trace(i.ToString())));
        var main = Main(p => p.Find("messages").Tab.Keep = 1_000);
        await main.InitializeAsync();
        Assert.Equal((1_000, "1499", 1_500L), (main.Messages.Count, main.Messages[0].Message, main.StoredCount));

        main.Traces.Select(main.Messages[0]);
        Assert.Equal("1499", main.Traces.Detail);
        var path = TestEnvironment.NewPath(".csv");
        _dialogs.Export = (path, ExportFormat.Csv);
        main.FilterViewModel.MessageFilter = "1499";
        main.ExportCommand.Execute(null);
        await Wait.Until(() => main.StatusMessage.Contains("1 traces exported"), "the export ends");

        main.Shutdown();
        Assert.Equal("1499", _settings.Current.Filter.Message);
    }

    [Fact]
    public async Task OldTracesAreRemovedWhileItRuns()
    {
        await WindowContext.Enter();
        Database.SaveMessagesBulk([Trace("old", received: DateTime.UtcNow.AddDays(-10)), Trace("new")]);
        var folder = TestEnvironment.NewPath("");
        var main = Main(p => p.LocalDatabase.Database.Storage = new StorageSettings { KeepDays = 5, ArchiveFolder = folder });
        main.Refresh();
        await Wait.Until(() => main.StatusMessage.Contains("1 old traces left"), "the retention runs");
        Assert.Single(Directory.GetFiles(folder));
        main.Shutdown();
    }

    [Fact]
    public void WrongPortsAreExplained()
    {
        var main = Main();
        _settings.Current.In().TcpPort = 0;
        main.StartListeningCommand.Execute(null);
        Assert.Contains("between 1 and 65535", main.StatusMessage);
        Assert.False(main.IsListening);
        main.Shutdown();
    }
}
