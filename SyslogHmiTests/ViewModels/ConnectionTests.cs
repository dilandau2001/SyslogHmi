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
        (s.TcpPort, s.UdpPort, s.LocalOnly) = (TestEnvironment.FreePort(), TestEnvironment.FreePort(), true);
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
        (_settings.Current.TcpPort, _settings.Current.UdpPort, _settings.Current.LocalOnly, _settings.Current.StartListeningOnLaunch) = (TestEnvironment.FreePort(), TestEnvironment.FreePort(), true, true);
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
        await Wait.Until(() => main.SettingsViewModel.Usage.Contains("the service at"), "the settings say whose traces they are");
        Assert.False(main.SettingsViewModel.DeleteAllCommand.CanExecute(null));
        Assert.Equal("", main.ConnectionViewModel.Password);
        Assert.DoesNotContain(Password, File.ReadAllText(_settings.Path));

        // How long the traces stay is the one of the service
        var storage = main.SettingsViewModel.Storage;
        await Wait.Until(() => storage is { IsLocal: false, IsReady: true }, "the values of the service arrive");
        Assert.False(storage.ChooseFolderCommand.CanExecute(null));
        Assert.Contains("the service at", storage.Title);
        storage.KeepDays = 400;
        main.SettingsViewModel.SaveCommand.Execute(null);
        await Wait.Until(() => main.SettingsViewModel.Status == "Saved", "they are saved: " + main.SettingsViewModel.Status);
        Assert.Equal((400, 0), (_serviceSettings.Current.Storage.KeepDays, _settings.Current.Storage.KeepDays));
        storage.CleanNowCommand.Execute(null);
        await Wait.Until(() => storage.Summary.Contains("Last cleaning"), "it cleans");

        // Live
        var reception = _service.Services.GetRequiredService<Reception>();
        await Wait.Until(() => reception.IsListening, "the service listens");
        using (var udp = new UdpClient()) await udp.SendAsync(Encoding.UTF8.GetBytes("<11>Oct 11 22:14:15 web1 app: live"), "127.0.0.1", _serviceSettings.Current.UdpPort);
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
        await Wait.Until(() => storage is { IsLocal: true, KeepDays: 0 }, "the own values are back");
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
}
