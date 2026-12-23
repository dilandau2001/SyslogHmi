#nullable disable
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using SyslogHmi.Ai;
using SyslogHmi.Models;
using SyslogHmi.Services;
using SyslogHmi.ViewModels;
using SyslogService;

namespace SyslogHmiTests.ViewModels;

/// <summary>The application connected to a real service on free ports. <c>Database</c> is the one of the application.</summary>
public class ConnectionTests : DatabaseTest, IAsyncLifetime
{
    private const string Password = "only for these tests";
    private readonly DatabaseService _remote = new(TestEnvironment.NewPath(".db"));
    private readonly SettingsService _serviceSettings = new(TestEnvironment.NewPath(".json"));
    private readonly SettingsService _settings = new(TestEnvironment.NewPath(".json"));
    private readonly FakeDialogs _dialogs = new() { Answer = true };
    private WebApplication _service;

    public Task InitializeAsync()
    {
        var s = _serviceSettings.Current;
        s.Ports(TestEnvironment.FreePort(), TestEnvironment.FreePort());
        s.Web = new WebSettings { Port = TestEnvironment.FreePort(), PasswordHash = PasswordHash.Create(Password) };
        Database.SaveMessagesBulk([Trace("own")]);
        Database.SaveColorRule(Rule("own rule"));
        _remote.SaveMessagesBulk([Trace("first", SyslogSeverity.Error), Trace("it's second")]);
        _remote.SaveColorRule(Rule("service rule"));
        return StartServiceAsync();
    }

    private async Task StartServiceAsync()
    {
        _service = WebServer.Create(_serviceSettings, _remote);
        await _service.StartAsync();
    }

    private async Task StopServiceAsync()
    {
        if (_service == null) return;
        await _service.StopAsync();
        await _service.DisposeAsync();
        _service = null;
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await StopServiceAsync();
        _remote.Dispose();
    }

    private static ColorRule Rule(string name) => new()
    {
        Name = name, Format = new ColorFormat("#FFFF0000", "#FFFFFF", true),
        Conditions = [new ColorCondition { PropertyName = "Severity", ComparisonValue = "3", AlternativeValues = ["2"] }]
    };

    private string Url => ServiceInfo.Url(_serviceSettings.Current.Web);
    private ServiceClient Client(string password = Password) => new(ServiceClient.ParseAddress(Url), password);
    private MainViewModel Main() => new(_settings, Database, _dialogs, new FakeService());

    /// <summary>The timer of the window does not run in the tests.</summary>
    private static Task Until(MainViewModel main, Func<bool> condition, string what) => Wait.Until(() =>
    {
        main.Refresh();
        return condition();
    }, what);

    private async Task ConnectAsync(MainViewModel main, string password = Password)
    {
        var before = main.ConnectionViewModel.Client;
        (main.ConnectionViewModel.Address, main.ConnectionViewModel.Password) = (Url, password);
        main.ConnectionViewModel.ConnectCommand.Execute(null);
        await Until(main, () => main.ConnectionViewModel.Client != before && main.StatusMessage.StartsWith("Connected to") && main.Messages.Count > 0, "it connects: " + main.ConnectionViewModel.Status);
    }

    [Theory]
    [InlineData("server", "https://server:8514/")]
    [InlineData(" server:9000 ", "https://server:9000/")]
    [InlineData("https://server:443/page", "https://server/")]
    [InlineData("https://server", "https://server:8514/")]
    [InlineData("localhost", "http://localhost:8514/")]
    [InlineData("https://localhost:1", "https://localhost:1/")]
    [InlineData("[::1]:90", "http://[::1]:90/")]
    [InlineData("http://server", null)]
    [InlineData("ftp://server", null)]
    [InlineData("https://user:word@server", null)]
    [InlineData("", null)]
    [InlineData("a b", null)]
    public void AddressesAreUnderstood(string text, string expected)
    {
        if (expected == null) Assert.Throws<ServiceException>(() => ServiceClient.ParseAddress(text));
        else Assert.Equal(expected, ServiceClient.ParseAddress(text).AbsoluteUri);
    }

    [Fact]
    public void ServiceWorksLikeADatabase()
    {
        using var client = Client();
        Assert.Equal(2, client.Connect().Stored);
        var traces = client.GetLastMessages(10);
        var expected = _remote.GetLastMessages(10);
        Assert.Equal(expected.Select(m => (m.Id, m.Message, m.Timestamp, m.ReceivedTime, m.Severity, m.FullMessage)), traces.Select(m => (m.Id, m.Message, m.Timestamp, m.ReceivedTime, m.Severity, m.FullMessage)));
        Assert.Equal("it's second", Assert.Single(client.GetMessagesAfter(traces[1].Id, 5)).Message);
        Assert.Equal(traces[1].Id, Assert.Single(client.GetMessagesAfter(0, 1)).Id); // The oldest first, so none is missed

        var row = client.ExecuteQuery("SELECT 1, 2.5, 'x', NULL, 9e999", 5).Rows[0];
        Assert.Equal([1L, 2.5, "x", DBNull.Value, "Infinity"], row);
        Assert.True(client.ExecuteQuery("SELECT * FROM SyslogMessages", 1).Truncated);
        Assert.Contains("Only SELECT", Assert.Throws<ServiceException>(() => client.ExecuteQuery("DELETE FROM SyslogMessages", 1)).Message);
        Assert.Throws<ServiceException>(client.DeleteAllMessages);

        // The AI reads the traces of the service too
        Assert.Contains("Top hosts", new TraceTools(client).Run("trace_overview", "{}", 10_000, default).Result);

        var path = TestEnvironment.NewPath(".csv");
        File.WriteAllText(path, "message,timestamp\na,2026-01-01 10:00\nb,no date");
        Assert.False(client.HasImport("it's.csv"));
        Assert.Equal(new ImportResult(2, 1), client.Import(path, "it's.csv", default));
        Assert.True(client.HasImport("it's.csv"));
        Assert.Equal(2, client.DeleteImported());

        var rule = Rule("new");
        client.SaveColorRule(rule);
        Assert.True(rule.Id > 0);
        client.SaveColorRuleOrder([rule.Id, 1]);
        Assert.Equal(["new", "service rule"], client.GetAllColorRules().Select(r => r.Name));
        Assert.Equal(["2"], client.GetAllColorRules()[0].Conditions[0].AlternativeValues);
        client.DeleteColorRule(rule.Id);
        Assert.Single(_remote.GetAllColorRules());
        rule.Conditions.Clear();
        Assert.Contains("Add a filter", Assert.Throws<ServiceException>(() => client.SaveColorRule(rule)).Message);
    }

    [Fact]
    public void QueriesCanBeCancelled()
    {
        using var client = Client();
        client.Connect();
        using var stop = new CancellationTokenSource(300);
        Assert.ThrowsAny<OperationCanceledException>(() =>
            client.ExecuteQuery("WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n) SELECT COUNT(*) FROM n", 1, stop.Token));
    }

    [Fact]
    public async Task WrongPasswordIsSentOnlyOnce()
    {
        await WindowContext.Enter();
        using var client = Client("wrong");
        for (var i = 0; i < 20; i++) Assert.Equal(ServiceProblem.Password, Assert.Throws<ServiceException>(() => client.GetStatus()).Problem);
        using var good = Client(); // The limit of attempts was not reached
        good.Connect();

        await StopServiceAsync();
        Assert.Equal(ServiceProblem.Unreachable, Assert.Throws<ServiceException>(() => good.GetStatus()).Problem);
        await StartServiceAsync(); // Its sessions are gone
        Assert.Equal(2, good.GetStatus().Stored);
    }

    [Fact]
    public async Task WindowShowsTheServiceAndGoesBack()
    {
        await WindowContext.Enter();
        _settings.Current.Ports(TestEnvironment.FreePort(), TestEnvironment.FreePort());
        _settings.Current.StartListeningOnLaunch = true;
        var main = Main();
        await main.InitializeAsync();
        Assert.True(main.IsListening);
        Assert.Equal("This computer", main.ConnectionViewModel.Title);

        _dialogs.Answer = false;
        (main.ConnectionViewModel.Address, main.ConnectionViewModel.Password) = (Url, Password);
        main.ConnectionViewModel.ConnectCommand.Execute(null);
        await Wait.Until(() => main.ConnectionViewModel.Status == "Not connected", "it asks before it stops receiving");
        Assert.True(main.IsListening);
        Assert.False(_settings.Current.Connection.Active);

        _dialogs.Answer = true;
        await ConnectAsync(main);
        Assert.False(main.IsListening);
        Assert.False(main.StartListeningCommand.CanExecute(null));
        Assert.Equal(["it's second", "first"], main.Messages.Select(m => m.Message));
        Assert.Equal("service rule", Assert.Single(main.ColorRuleViewModel.ColorRules).Name);
        Assert.Equal("#FF0000", main.Traces.Rows[1].Trace.BackgroundColor);
        await Wait.Until(() => !main.LocalDatabase.IsLocal && main.LocalDatabase.Summary.Contains("traces"), "the local database is the one of the service: " + main.LocalDatabase.Summary);
        Assert.False(main.LocalDatabase.DeleteAllCommand.CanExecute(null));
        Assert.False(main.LocalDatabase.OpenDataFolderCommand.CanExecute(null));
        Assert.Equal("", main.ConnectionViewModel.Password);
        Assert.DoesNotContain(Password, File.ReadAllText(_settings.Path));

        // How long the traces stay is the one of the Store in DB box of the service
        var editor = main.PipelineViewModel;
        await Wait.Until(() => editor.IsReady && !editor.IsLocal, "the pipeline of the service arrives: " + editor.Status);
        editor.SelectedNode = editor.Nodes.Single(n => n.IsStore);
        Assert.True(editor.ShowsLocalDatabase);
        Assert.False(editor.ChooseArchiveFolderCommand.CanExecute(null));
        editor.SelectedNode.KeepDays = 400;
        await ((AsyncRelayCommand)editor.ApplyCommand).ExecuteAsync(null);
        Assert.Contains("400 days", _dialogs.Questions[^1]);
        Assert.Equal((400, 0), (_serviceSettings.Current.Limits().KeepDays, _settings.Current.Limits().KeepDays));
        await Wait.Until(() => main.LocalDatabase.CleanNowCommand.CanExecute(null), "the command is free");
        main.LocalDatabase.CleanNowCommand.Execute(null);
        await Wait.Until(() =>
        {
            main.LocalDatabase.RefreshCommand.Execute(null); // It asks once by itself, and a slow service may not have ended
            return main.LocalDatabase.Summary.Contains("Last cleaning");
        }, "it cleans");

        // Live
        var reception = _service.Services.GetRequiredService<Reception>();
        await Wait.Until(() => reception.IsListening, "the service listens");
        using (var udp = new UdpClient()) await udp.SendAsync(Encoding.UTF8.GetBytes("<11>Oct 11 22:14:15 web1 app: live"), "127.0.0.1", _serviceSettings.Current.Udp());
        await Until(main, () => main.Messages.Count == 3, "the new trace arrives");
        Assert.Equal(("live", "#FF0000"), (main.FilteredMessages[0].Message, main.Traces.Rows[0].Trace.BackgroundColor));

        // Rules, changed here and from the web page
        main.ColorRuleViewModel.DuplicateRuleCommand.Execute(main.ColorRuleViewModel.ColorRules[0]);
        Assert.Equal("", main.ColorRuleViewModel.Error);
        Assert.Equal(["service rule", "service rule (copy)"], _remote.GetAllColorRules().Select(r => r.Name));
        main.ColorRuleViewModel.MoveRuleUpCommand.Execute(main.ColorRuleViewModel.ColorRules[1]);
        Assert.Equal("service rule (copy)", _remote.GetAllColorRules()[0].Name);
        _remote.DeleteColorRule(_remote.GetAllColorRules()[0].Id);
        await Until(main, () => main.ColorRuleViewModel.ColorRules.Count == 1, "the change of the page arrives");

        // Queries and import
        main.SqlAnalysisViewModel.QueryText = "SELECT COUNT(*) FROM SyslogMessages";
        await main.SqlAnalysisViewModel.ExecuteQueryAsync();
        Assert.Equal(3L, main.SqlAnalysisViewModel.Table[0][0]);
        _dialogs.Import = TestEnvironment.NewPath(".csv");
        File.WriteAllText(_dialogs.Import, "message\nimported");
        main.ImportCommand.Execute(null);
        await Until(main, () => main.StatusMessage.Contains("1 traces imported"), "the file is imported: " + main.StatusMessage);
        Assert.Equal(4, _remote.GetTotalMessageCount());
        Assert.Equal("imported", main.Messages[0].Message);

        // Nothing of the service is left here
        main.ConnectionViewModel.DisconnectCommand.Execute(null);
        await Wait.Until(() => main.Messages.Count == 1, "the own traces are back");
        await Wait.Until(() => main.LocalDatabase.IsLocal && editor.IsLocal && editor.Nodes.Single(n => n.IsStore).KeepDays == 0, "the own values are back");
        Assert.Equal("own", main.Messages[0].Message);
        Assert.Equal("own rule", Assert.Single(main.ColorRuleViewModel.ColorRules).Name);
        Assert.Null(main.SqlAnalysisViewModel.Table);
        Assert.Equal(1, Database.GetTotalMessageCount());
        Assert.False(new SettingsService(_settings.Path).Current.Connection.Active);
        Assert.True(main.StartListeningCommand.CanExecute(null));
        main.Shutdown();
    }

    [Fact]
    public async Task LostConnectionIsToldAndComesBack()
    {
        await WindowContext.Enter();
        var main = Main();
        await ConnectAsync(main);
        main.Shutdown();

        // The next run goes back to the service, and does not show the own traces while it does not answer
        await StopServiceAsync();
        using var database = new DatabaseService(TestEnvironment.NewPath(".db"));
        database.SaveMessagesBulk([Trace("own")]);
        main = new MainViewModel(new SettingsService(_settings.Path), database, _dialogs, new FakeService());
        await main.InitializeAsync();
        await Until(main, () => main.StorageWarning.Contains("No connection"), "the problem is told");
        Assert.True(main.ConnectionViewModel.IsRemote);
        Assert.Empty(main.Messages);

        await StartServiceAsync();
        await Until(main, () => main.Messages.Count == 2 && main.StorageWarning == "", "it connects alone");

        await StopServiceAsync();
        await Until(main, () => main.StorageWarning.Contains("No connection"), "the problem is told again");
        _remote.SaveMessagesBulk([Trace("meanwhile")]);
        await StartServiceAsync();
        await Until(main, () => main.Messages.Count == 3 && main.StorageWarning == "", "nothing is missed");

        // The password changes: only the user can solve it
        await StopServiceAsync();
        _serviceSettings.Current.Web.PasswordHash = PasswordHash.Create("another password");
        await StartServiceAsync();
        await Until(main, () => main.ConnectionViewModel.IsOpen, "the panel opens");
        Assert.Contains("not the password", main.ConnectionViewModel.Status);
        await ConnectAsync(main, "another password");
        Assert.False(main.ConnectionViewModel.IsOpen);
        main.Shutdown();
    }

    [Fact]
    public async Task CertificateIsAcceptedOnceAndItsChangeIsTold()
    {
        await WindowContext.Enter();
        await StopServiceAsync();
        _serviceSettings.Current.Web.Remote = true;
        await StartServiceAsync();
        var main = Main();
        main.ConnectionViewModel.Remember = false;

        _dialogs.Answer = false;
        (main.ConnectionViewModel.Address, main.ConnectionViewModel.Password) = (Url, Password);
        main.ConnectionViewModel.ConnectCommand.Execute(null);
        await Wait.Until(() => main.ConnectionViewModel.Status.Contains("not accepted"), "it asks");
        Assert.Contains("Fingerprint", Assert.Single(_dialogs.Questions));
        Assert.True(main.ConnectionViewModel.IsLocal);

        _dialogs.Answer = true;
        await ConnectAsync(main);
        var stored = _settings.Current.Connection;
        Assert.Equal(64, stored.Certificate.Length);
        Assert.Equal("", stored.ProtectedPassword);
        _dialogs.Questions.Clear();
        await ConnectAsync(main);
        Assert.Empty(_dialogs.Questions);

        stored = _settings.Current.Connection;
        using (var other = new ServiceClient(new Uri(stored.Url), Password, new string('0', 64)))
            Assert.Equal(ServiceProblem.Certificate, Assert.Throws<ServiceException>(() => other.Connect()).Problem);
        stored.Certificate = new string('0', 64);
        await ConnectAsync(main);
        Assert.Contains("HAS CHANGED", Assert.Single(_dialogs.Questions));
        main.Shutdown();

        // Without a remembered password, it is asked for
        main = new MainViewModel(new SettingsService(_settings.Path), new DatabaseService(TestEnvironment.NewPath(".db")), _dialogs, new FakeService());
        await main.InitializeAsync();
        await Until(main, () => main.ConnectionViewModel.IsOpen, "the panel opens");
        Assert.Contains("Write the password", main.ConnectionViewModel.Status);
        main.Shutdown();
    }

    /// <summary>The window changes the pipeline of the service, which the service checks again: whoever has the password can use the page.</summary>
    [Fact]
    public async Task TheWindowEditsThePipelineOfTheService()
    {
        await WindowContext.Enter();
        var main = Main();
        await ConnectAsync(main);
        var editor = main.PipelineViewModel;
        await Wait.Until(() => editor.IsReady && !editor.IsLocal, "the pipeline of the service arrives: " + editor.Status);
        Assert.Equal("Simple", editor.Name);
        Assert.Contains("the service at", editor.Title);
        Assert.Contains("own Files folder", editor.FilesHint);
        Assert.False(editor.ChooseFolderCommand.CanExecute(null));
        Assert.Equal(_serviceSettings.Current.Udp(), editor.Nodes.Single(n => n.IsInput).InputUdp);

        var input = editor.Nodes.Single(n => n.IsInput);
        var errors = editor.AddNode(NodeKind.Filter, 200, 300);
        errors.FilterMenu.First(f => f.Name == "Severity").Command.Execute(null);
        errors.Filters[0].Options.Single(o => o.Name == "Error").IsChecked = true;
        var tab = editor.AddNode(NodeKind.ShowInTab, 400, 300);
        tab.Title = "Errors";
        var file = editor.AddNode(NodeKind.StoreInFile, 400, 400);
        file.FileFolder = @"C:\Elsewhere";
        Assert.True(editor.Connect(input, errors) && editor.Connect(errors, tab) && editor.Connect(errors, file));
        Assert.Contains(editor.Problems, p => p.Contains("own Files folder"));
        var folder = "pipeline-" + Guid.NewGuid().ToString("N");
        file.FileFolder = folder;
        Assert.Empty(editor.Problems);
        editor.Name = "Errors apart";
        await ((AsyncRelayCommand)editor.ApplyCommand).ExecuteAsync(null);
        Assert.Equal("Applied: it is in use now", editor.Status);
        Assert.Contains("event log", _dialogs.Questions[^1]);
        Assert.Equal("Errors apart", _serviceSettings.Current.Pipeline.Name);
        Assert.Equal("Simple", _settings.Current.Pipeline.Name); // The own one does not change

        // The new tab starts with the stored errors, and receives the new ones
        var reception = _service.Services.GetRequiredService<Reception>();
        await Wait.Until(() => reception.IsListening && reception.Tabs.Count == 2, "the service uses it");
        await Until(main, () => main.TraceTabs.Count == 2 && main.TraceTabs[1].Messages.Count == 1, "the window shows the new tab");
        Assert.Equal(["Messages", "Errors"], main.TraceTabs.Select(t => t.Title));
        Assert.Equal("first", main.TraceTabs[1].Messages[0].Message);
        using (var udp = new UdpClient()) await udp.SendAsync(Encoding.UTF8.GetBytes("<11>Oct 11 22:14:15 web1 app: live error"), "127.0.0.1", _serviceSettings.Current.Udp());
        await Until(main, () => main.TraceTabs[1].Messages.Count == 2 && main.Messages.Count == 3, "the error arrives at both tabs");
        await editor.RefreshCountsAsync();
        Assert.Equal("1 traces", editor.Nodes.Single(n => n.IsFile).CountText);
        var written = Path.Combine(Reception.FilesFolder, folder);
        await Wait.Until(() => Directory.Exists(written) && Directory.GetFiles(written).Length == 1, "the service writes the file");

        // The service checks it again, whoever sends it
        using var client = Client();
        client.Connect();
        var bad = client.GetPipeline().Pipeline;
        bad.Nodes.Single(n => n.Kind == NodeKind.StoreInFile).File.Folder = @"..\..\Windows";
        Assert.Contains("own Files folder", Assert.Throws<ServiceException>(() => client.SavePipeline(bad)).Message);

        // An import is shown in the tabs too, as in the application
        var csv = TestEnvironment.NewPath(".csv");
        File.WriteAllText(csv, "Timestamp,Severity,Hostname,Message\n2026-01-01T00:00:00Z,Error,h,imported error\n");
        client.Import(csv, "errors.csv", CancellationToken.None);
        await Until(main, () => main.TraceTabs[1].Messages.Any(m => m.Message == "imported error"), "the import is shown");

        // Back to the simple one
        editor.SimpleCommand.Execute(null);
        await ((AsyncRelayCommand)editor.ApplyCommand).ExecuteAsync(null);
        Assert.Equal("Simple", _serviceSettings.Current.Pipeline.Name);
        await Until(main, () => main.TraceTabs.Count == 1 && reception.Tabs.Count == 1, "one tab again");
        main.Shutdown();
    }
}
