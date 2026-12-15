#nullable disable
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using SyslogHmi.Models;
using SyslogHmi.Services;
using SyslogService;

namespace SyslogHmiTests.Services;

/// <summary>The real service on free ports, used from outside like a browser does.</summary>
public class WebServiceTests : DatabaseTest, IAsyncLifetime
{
    private const string Password = "only for these tests";
    private readonly SettingsService _settings = new(TestEnvironment.NewPath(".json"));
    private WebApplication _app;
    private HttpClient _client;

    public Task InitializeAsync() => StartAsync(false);

    private async Task StartAsync(bool remote)
    {
        var s = _settings.Current;
        s.Ports(TestEnvironment.FreePort(), TestEnvironment.FreePort());
        s.Web = new WebSettings { Port = TestEnvironment.FreePort(), Remote = remote, PasswordHash = PasswordHash.Create(Password) };
        _app = WebServer.Create(_settings, Database);
        await _app.StartAsync();
        _client = NewClient();
    }

    private HttpClient NewClient(bool header = true)
    {
        var client = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true }) { BaseAddress = new Uri(ServiceInfo.Url(_settings.Current.Web)) };
        if (header) client.DefaultRequestHeaders.Add(ServiceClient.RequiredHeader, "1");
        return client;
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private Task<HttpResponseMessage> LoginAsync(string password = Password) => _client.PostAsJsonAsync("api/login", new { password });

    private async Task<JsonElement> GetAsync(string path)
    {
        var response = await _client.GetAsync("api/" + path);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task TheStorageIsChangedInThePage()
    {
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await _client.GetAsync("api/storage")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync("api/storage", new { keepDays = 1 })).StatusCode);
        await LoginAsync();
        _settings.Current.Limits().ArchiveFolder = TestEnvironment.NewPath("");
        var folder = _settings.Current.Limits().ArchiveFolder;
        Database.SaveMessagesBulk([Trace("old", received: DateTime.UtcNow.AddDays(-10)), Trace("new")]);
        Assert.Equal(0, (await GetAsync("storage")).GetProperty("settings").GetProperty("keepDays").GetInt32());

        var response = await _client.PostAsJsonAsync("api/storage", new { keepDays = 5, maxSizeMb = 1, cleanEveryDays = 7, cleanHour = 4, archive = true, compression = "Fast", archiveFolder = @"C:\Elsewhere" });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var stored = new SettingsService(_settings.Path).Current.Limits();
        Assert.Equal((5, 100, 7, 4, ArchiveCompression.Fast, folder), (stored.KeepDays, stored.MaxSizeMb, stored.CleanEveryDays, stored.CleanHour, stored.Compression, stored.ArchiveFolder));
        await Wait.Until(() => Database.GetTotalMessageCount() == 1, "it cleans with the new values");
        await Wait.Until(() => Directory.GetFiles(folder, "*.gz").Length == 1, "and saves the old traces");

        Database.SaveMessagesBulk([Trace("old", received: DateTime.UtcNow.AddDays(-10))]);
        Assert.True((await _client.PostAsync("api/storage/clean", null)).IsSuccessStatusCode);
        await Wait.Until(() => Database.GetTotalMessageCount() == 1, "it cleans when it is asked");
    }

    [Fact]
    public async Task WithoutThePasswordThereIsOnlyThePage()
    {
        var page = await _client.GetAsync("");
        Assert.Contains("DilanSyslogHmi", await page.Content.ReadAsStringAsync());
        Assert.Contains("script-src 'self'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("app.js")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("settings.json")).StatusCode);

        foreach (var path in new[] { "status", "fields", "traces", "export", "rules", "../api/traces", "API/traces" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync(path.Contains('/') ? path : "api/" + path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync("api/query", new { sql = "SELECT 1" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync("wrong")).StatusCode);

        var login = await LoginAsync();
        var cookie = login.Headers.GetValues("Set-Cookie").Single().ToLowerInvariant();
        Assert.Contains("httponly", cookie);
        Assert.Contains("samesite=strict", cookie);
        await GetAsync("status");

        await _client.PostAsync("api/logout", null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/status")).StatusCode);
    }

    [Fact]
    public async Task PasswordsCannotBeTriedWithoutLimit()
    {
        HttpStatusCode last = 0;
        for (var i = 0; i < 11; i++) last = (await LoginAsync("wrong")).StatusCode;
        Assert.Equal(HttpStatusCode.TooManyRequests, last);
    }

    [Fact]
    public void AttemptsAreCountedByNetwork()
    {
        static string Of(string address) => WebServer.Network(IPAddress.Parse(address));
        Assert.Equal(Of("10.0.0.1"), Of("::ffff:10.0.0.1"));
        Assert.NotEqual(Of("10.0.0.1"), Of("10.0.0.2"));
        Assert.Equal(Of("fd00:1:2:3::1"), Of("fd00:1:2:3:9:9:9:9"));
        Assert.NotEqual(Of("fd00:1:2:3::1"), Of("fd00:1:2:4::1"));
    }

    [Fact]
    public async Task OtherPagesCannotChangeAnything()
    {
        using var other = NewClient(false);
        Assert.Equal(HttpStatusCode.BadRequest, (await other.PostAsJsonAsync("api/login", new { password = Password })).StatusCode);
    }

    [Fact]
    public async Task ReceivesAndShowsTracesWithTheirColors()
    {
        await LoginAsync();
        var rule = new { id = 0, name = "", active = true, background = "#FF0000", foreground = "White", bold = true, italic = false,
            conditions = new[] { new { property = "Hostname", comparison = "Contains", values = new[] { "web" }, caseSensitive = false } } };
        Assert.True((await _client.PostAsJsonAsync("api/rules", rule)).IsSuccessStatusCode);

        var reception = _app.Services.GetRequiredService<Reception>();
        await Wait.Until(() => reception.IsListening, "the service listens");
        using var udp = new UdpClient();
        foreach (var text in new[] { "<11>Oct 11 22:14:15 web1 app: <script>bad</script>", "<14>Oct 11 22:14:16 db1 app: fine" })
            await udp.SendAsync(Encoding.UTF8.GetBytes(text), "127.0.0.1", _settings.Current.Udp());
        await Wait.Until(() => Database.GetTotalMessageCount() == 2, "the traces are stored");

        var traces = await GetAsync("traces");
        Assert.Equal(2, traces.GetArrayLength());
        var web = (await GetAsync("traces?host=WEB&hidden=6")).EnumerateArray().Single();
        Assert.Equal(("web1", "Error", "#FF0000", true), (web.GetProperty("host").GetString(), web.GetProperty("severity").GetString(), web.GetProperty("background").GetString(), web.GetProperty("bold").GetBoolean()));
        Assert.Empty((await GetAsync($"traces?after={traces[0].GetProperty("id")}")).EnumerateArray());
        Assert.Single((await GetAsync($"traces?before={traces[0].GetProperty("id")}")).EnumerateArray());
        Assert.Empty((await GetAsync("traces?facility=16&from=2020-01-01&to=2021-01-01&app=x&message=y")).EnumerateArray());

        var status = await GetAsync("status");
        Assert.Equal((2, 2, ""), (status.GetProperty("received").GetInt32(), status.GetProperty("stored").GetInt32(), status.GetProperty("problem").GetString()));
    }

    [Fact]
    public async Task ImportsExportsAndQueries()
    {
        await LoginAsync();
        Task<HttpResponseMessage> Import(string query, string text) => _client.PostAsync("api/import?" + query, new StringContent(text));

        Assert.True((await Import(@"name=C:\folder\a.csv", "message,host\none,h1\ntwo,h2")).IsSuccessStatusCode);
        Assert.Equal("a.csv", Database.GetLastMessages(1)[0].Source);
        Assert.Equal(HttpStatusCode.Conflict, (await Import("name=a.csv", "message\nthree")).StatusCode);
        Assert.True((await Import("name=a.csv&again=true", "message\nthree")).IsSuccessStatusCode);
        Assert.Contains("no column called Message", await (await Import("name=b.csv", "x\n1")).Content.ReadAsStringAsync());

        var export = await _client.GetAsync("api/export?format=csv&message=two");
        Assert.EndsWith(".csv", export.Content.Headers.ContentDisposition!.FileName);
        Assert.Contains("two", await export.Content.ReadAsStringAsync());
        Assert.Equal("three", JsonDocument.Parse((await _client.GetStringAsync("api/export?format=json&message=three")).TrimStart('\uFEFF')).RootElement.GetProperty("Message").GetString());

        var result = await (await _client.PostAsJsonAsync("api/query", new { sql = "SELECT COUNT(*) AS N, NULL FROM SyslogMessages" })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("3", result.GetProperty("rows")[0][0].GetString());
        var forbidden = await _client.PostAsJsonAsync("api/query", new { sql = "DELETE FROM SyslogMessages" });
        Assert.Equal(HttpStatusCode.BadRequest, forbidden.StatusCode);
        Assert.Contains("Only SELECT", await forbidden.Content.ReadAsStringAsync());
        Assert.Equal(3, Database.GetTotalMessageCount());
    }

    [Fact]
    public async Task RulesAreEditedSortedAndDeleted()
    {
        await LoginAsync();
        async Task<JsonElement> Save(int id, string name, string color = "#000000", string comparison = "Equals", params string[] values)
        {
            var response = await _client.PostAsJsonAsync("api/rules", new { id, name, active = true, background = color, foreground = "#FFFFFF", bold = false, italic = false,
                conditions = new[] { new { property = "Severity", comparison, values, caseSensitive = false } } });
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        var one = (await Save(0, "one", values: ["3", "2"])).GetProperty("id").GetInt32();
        var two = (await Save(0, "", values: "4")).GetProperty("id").GetInt32();
        Assert.Equal("one again", (await Save(one, "one again", values: ["3", "2"])).GetProperty("name").GetString());
        Assert.Equal(["one again", "Severity is Warning"], (await GetAsync("rules")).EnumerateArray().Select(r => r.GetProperty("name").GetString()));

        Assert.Contains("colors", (await Save(0, "x", "red;x", values: "1")).GetProperty("error").GetString());
        Assert.Contains("value for Severity", (await Save(0, "x")).GetProperty("error").GetString());
        Assert.Contains("not valid", (await Save(0, "x", comparison: "RegexMatch", values: "(")).GetProperty("error").GetString());

        await _client.PostAsJsonAsync("api/rules/order", new[] { two, one });
        Assert.Equal(two, (await GetAsync("rules"))[0].GetProperty("id").GetInt32());
        await _client.DeleteAsync($"api/rules/{two}");
        Assert.Equal([one], Database.GetAllColorRules().Select(r => r.Id));
    }

    [Fact]
    public async Task FromOtherComputersItIsEncrypted()
    {
        await ((IAsyncLifetime)this).DisposeAsync();
        await StartAsync(true);
        Assert.StartsWith("https", _client.BaseAddress!.ToString());
        Assert.Contains("secure", (await LoginAsync()).Headers.GetValues("Set-Cookie").Single());
        using var again = Certificate.Load(AppPaths.File("web.pfx")); // The same one after a restart
        Assert.Contains(Dns.GetHostName(), again.Subject);
    }

    [Fact]
    public async Task BusyPortIsToldAndTriedAgain()
    {
        await ((IAsyncLifetime)this).DisposeAsync();
        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        _settings.Current.Ports(((IPEndPoint)other.LocalEndpoint).Port, TestEnvironment.FreePort());
        _settings.Current.Web.Port = TestEnvironment.FreePort();
        _app = WebServer.Create(_settings, Database);
        var reception = _app.Services.GetRequiredService<Reception>();
        reception.RetryDelay = TimeSpan.FromMilliseconds(50);
        await _app.StartAsync();
        await Wait.Until(() => reception.Problem.Contains("Could not open TCP port"), "the problem is told");
        other.Stop();
        await Wait.Until(() => reception.IsListening && reception.Problem == "", "it listens when the port is free");
    }

    [Fact]
    public async Task ThePipelineIsChangedInThePage()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/pipeline")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/tabs")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync("api/pipeline", new { simple = true })).StatusCode);
        await LoginAsync();
        var reception = _app.Services.GetRequiredService<Reception>();
        await Wait.Until(() => reception.IsListening, "it listens");

        var state = await GetAsync("pipeline");
        Assert.Equal("Simple", state.GetProperty("pipeline").GetProperty("name").GetString());
        Assert.Equal("messages", Assert.Single((await GetAsync("tabs")).EnumerateArray()).GetProperty("id").GetString());

        // Two tabs; the second one only with errors
        var pipeline = Pipeline.Simple(_settings.Current.Tcp(), _settings.Current.Udp(), true);
        var errors = PipelineNode.Create(NodeKind.Filter);
        errors.Filter.Conditions.Add(new ColorCondition { PropertyName = "Severity", ComparisonValue = "3" });
        var tab = PipelineNode.Create(NodeKind.ShowInTab);
        tab.Title = "Errors";
        pipeline.Nodes.AddRange([errors, tab]);
        pipeline.Links.AddRange([new("input", errors.Id), new(errors.Id, tab.Id)]);
        var json = JsonSerializer.Deserialize<JsonElement>(pipeline.ToJson());
        var response = await _client.PostAsJsonAsync("api/pipeline", new { pipeline = json, simple = false });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal("Errors", _settings.Current.Pipeline.Find(tab.Id).Title);
        await Wait.Until(() => reception.Tabs.Count == 2, "the service uses it");
        using (var udp = new UdpClient())
        {
            await udp.SendAsync(Encoding.UTF8.GetBytes("<11>Oct 11 22:14:15 h app: an error"), "127.0.0.1", _settings.Current.Udp());
            await udp.SendAsync(Encoding.UTF8.GetBytes("<14>Oct 11 22:14:15 h app: an info"), "127.0.0.1", _settings.Current.Udp());
        }

        await Wait.Until(() => reception.Received == 2, "they arrive");
        var tabs = (await GetAsync("tabs")).EnumerateArray().ToList();
        Assert.Equal(["Messages", "Errors"], tabs.Select(t => t.GetProperty("title").GetString()));
        Assert.Equal(1, tabs[1].GetProperty("last").GetInt64());
        var traces = await GetAsync($"tabs/{tab.Id}?after=0&max=999999");
        Assert.Equal("an error", Assert.Single(traces.GetProperty("traces").EnumerateArray()).GetProperty("message").GetString());
        Assert.Empty((await GetAsync($"tabs/{tab.Id}?after=1")).GetProperty("traces").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("api/tabs/nothing")).StatusCode);
        Assert.Equal(1, (await GetAsync("pipeline")).GetProperty("counts").GetProperty(tab.Id).GetInt64());

        // What the service cannot use is refused, and nothing changes
        var file = PipelineNode.Create(NodeKind.StoreInFile);
        file.File.Folder = @"C:\Windows";
        pipeline.Nodes.Add(file);
        pipeline.Links.Add(new(errors.Id, file.Id));
        response = await _client.PostAsJsonAsync("api/pipeline", new { pipeline = JsonSerializer.Deserialize<JsonElement>(pipeline.ToJson()), simple = false });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("own Files folder", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.DoesNotContain(_settings.Current.Pipeline.Nodes, n => n.Kind == NodeKind.StoreInFile);

        response = await _client.PostAsJsonAsync("api/pipeline", new { simple = true });
        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal("Simple", _settings.Current.Pipeline.Name);
        await Wait.Until(() => reception.Tabs.Count == 1, "back to one tab");
    }
}

public class ServiceInstallTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void SessionsEnd()
    {
        var clock = new Clock();
        var sessions = new Sessions(clock);
        var token = sessions.Open();
        Assert.True(sessions.IsOpen(token));
        Assert.False(sessions.IsOpen(null));
        Assert.False(sessions.IsOpen("other"));
        clock.Now += Sessions.Life + TimeSpan.FromSeconds(1);
        Assert.False(sessions.IsOpen(token));
        sessions.Open();
    }

    [Fact]
    public void PasswordsAreStoredAsAHash()
    {
        var stored = PasswordHash.Create("a long password");
        Assert.DoesNotContain("a long password", stored);
        Assert.True(PasswordHash.Verify("a long password", stored));
        Assert.False(PasswordHash.Verify("another password", stored));
        Assert.False(PasswordHash.Verify("", ""));
        Assert.False(PasswordHash.Verify("x", "1.!.!"));
    }

    /// <summary>What was changed in the web page is not lost with an update.</summary>
    [Fact]
    public void AnUpdateKeepsHowLongTheTracesStay()
    {
        var sent = new AppSettings { Pipeline = Pipeline.Simple(1601, 1514, true, new StorageSettings { KeepDays = 9, ArchiveFolder = @"C:\Mine" }) };
        var stored = new AppSettings();
        Installer.Copy(new InstallRequest(), sent, stored, true);
        Assert.Equal((9, "", 1601), (stored.Limits().KeepDays, stored.Limits().ArchiveFolder, stored.Tcp())); // The folder of the application is not for the service

        sent.Pipeline = Pipeline.Simple(storage: new StorageSettings { KeepDays = 1 });
        Installer.Copy(new InstallRequest { ArchiveFolder = @"C:\Logs" }, sent, stored, false);
        Assert.Equal((9, @"C:\Logs", 1601), (stored.Limits().KeepDays, stored.Limits().ArchiveFolder, stored.Tcp())); // An update keeps its pipeline
        Installer.Copy(new InstallRequest { KeepDays = 20, MaxSizeMb = 300 }, sent, stored, false);
        Assert.Equal((20, 300, @"C:\Logs"), (stored.Limits().KeepDays, stored.Limits().MaxSizeMb, stored.Limits().ArchiveFolder));
    }

    [Fact]
    public void ArgumentsOfTheInstaller()
    {
        var request = Installer.FromArguments(["install", "--tcp", "1601", "--udp", "1514", "--web-port", "80", "--days", "7", "--max-mb", "5000", "--archive", @"C:\Logs", "--remote", "--local-only"], () => "a long password");
        var s = request.Settings;
        Assert.Equal((7, 5000, @"C:\Logs"), (request.KeepDays, request.MaxSizeMb, request.ArchiveFolder));
        Assert.Null(Installer.FromArguments(["install"], () => "").KeepDays);
        Assert.Equal((1601, 1514, 80, true, true), (s.Tcp(), s.Udp(), s.Web.Port, s.Web.Remote, s.In().LocalOnly));
        Assert.True(PasswordHash.Verify("a long password", s.Web.PasswordHash));
        Assert.Equal("", Installer.FromArguments(["install"], () => "").Settings.Web.PasswordHash);

        foreach (var wrong in new[] { new[] { "install", "--tcp", "x" }, ["install", "--tcp"], ["install", "--udp", "70000"], ["install", "--archive", "C:\\"], ["install", "--archive", "Logs"], ["install", "--archive", "\\\\server\\logs"], ["install", "--archive", "C:\\Windows\\Logs"] })
            Assert.Throws<InvalidOperationException>(() => Installer.FromArguments(wrong, () => ""));
        Assert.Throws<InvalidOperationException>(() => Installer.FromArguments(["install"], () => "short"));
    }

    [Fact]
    public void ServiceRunsWithItsOwnAccountAndOpensTheFirewallOnlyIfNeeded()
    {
        var create = Installer.ServiceCommands(@"C:\Program Files\x\s.exe", false).First();
        Assert.Equal("create", create[0]);
        Assert.Contains("\"C:\\Program Files\\x\\s.exe\" run", create);
        Assert.Contains(@"NT SERVICE\DilanSyslogService", create);
        Assert.Equal("config", Installer.ServiceCommands("s.exe", true).First()[0]);

        Assert.False(Installer.NeedsFirewall(new AppSettings { Pipeline = Pipeline.Simple(localOnly: true) }));
        Assert.True(Installer.NeedsFirewall(new AppSettings()));
        Assert.True(Installer.NeedsFirewall(new AppSettings { Pipeline = Pipeline.Simple(localOnly: true), Web = new WebSettings { Remote = true } }));
        Assert.Contains("profile=private,domain", Installer.AddFirewallRule("s.exe"));
    }

    [Fact]
    public void RulesAreCopiedOnce()
    {
        string from = TestEnvironment.NewPath(".db"), to = TestEnvironment.NewPath(".db");
        using (var source = new DatabaseService(from))
            source.SaveColorRule(new ColorRule { Name = "mine", Conditions = [new ColorCondition { PropertyName = "Severity", ComparisonValue = "3" }] });
        Assert.Equal(1, Installer.CopyRules(from, to));
        Assert.Equal(0, Installer.CopyRules(from, to));
        using var target = new DatabaseService(to);
        Assert.Equal("3", Assert.Single(Assert.Single(target.GetAllColorRules()).Conditions).ComparisonValue);
    }
}
