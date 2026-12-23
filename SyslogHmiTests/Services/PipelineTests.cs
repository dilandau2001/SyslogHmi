#nullable disable
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogHmiTests.Services;

public class PipelineTests : DatabaseTest
{
    private static ColorCondition Severity(params SyslogSeverity[] levels) => new()
    {
        PropertyName = "Severity", ComparisonValue = ((int)levels[0]).ToString(), AlternativeValues = levels.Skip(1).Select(l => ((int)l).ToString()).ToList()
    };

    private static ColorCondition Text(string value) => new() { PropertyName = "Message", ComparisonType = ComparisonType.Contains, ComparisonValue = value };

    private static PipelineNode Node(NodeKind kind, string id, string title = null, params ColorCondition[] conditions)
    {
        var node = PipelineNode.Create(kind);
        (node.Id, node.Title) = (id, title ?? id);
        node.Filter?.Conditions.AddRange(conditions);
        return node;
    }

    /// <summary>
    /// input ─┬─ discard debug ─┬─ tab "all"
    ///        │                 └─ db
    ///        └─ filter errors ─┬─ tab "errors"
    ///                          └─ db (the same trace is stored once)
    /// </summary>
    private static Pipeline Sample() => new()
    {
        Name = "sample",
        Nodes =
        [
            Node(NodeKind.Input, "in"), Node(NodeKind.Discard, "nodebug", "No debug", Severity(SyslogSeverity.Debug)),
            Node(NodeKind.Filter, "errors", "Errors", Severity(SyslogSeverity.Error, SyslogSeverity.Critical)),
            Node(NodeKind.ShowInTab, "all", "All"), Node(NodeKind.ShowInTab, "bad", "Bad"), Node(NodeKind.StoreInDb, "db", "DB")
        ],
        Links = [new("in", "nodebug"), new("in", "errors"), new("nodebug", "all"), new("nodebug", "db"), new("errors", "bad"), new("errors", "db")]
    };

    private static PipelineRunner Runner(Pipeline pipeline, List<SyslogMessage> stored) =>
        new(pipeline, stored == null ? null : m => { lock (stored) stored.Add(m); }, n => new TabOutput(n.Id, n.Title, 100), TestEnvironment.NewPath(""));

    private static string[] Read(TabOutput tab) => tab.ReadAfter(0, 1_000, out _).Select(m => m.Message).Reverse().ToArray();

    [Fact]
    public void EachTraceGoesWhereItsBoxesSay()
    {
        var stored = new List<SyslogMessage>();
        using var runner = Runner(Sample(), stored);
        runner.Push("in", Trace("info"));
        runner.Push("in", Trace("debug", SyslogSeverity.Debug));
        runner.Push("in", Trace("error", SyslogSeverity.Error));
        runner.Push("nobody", Trace("lost"));

        var (all, bad) = (runner.Tabs[0], runner.Tabs[1]);
        Assert.Equal(["info", "error"], Read(all));
        Assert.Equal(["error"], Read(bad));
        Assert.Equal(["info", "error"], stored.Select(m => m.Message)); // Once, though two ways arrive there
        Assert.Equal(3, runner.Received);
        Assert.Equal((3, 3, 2, 1, 2), (runner.Counts["in"], runner.Counts["nodebug"], runner.Counts["all"], runner.Counts["bad"], runner.Counts["db"]));

        Assert.True(runner.Reaches(Trace("error", SyslogSeverity.Critical), "bad"));
        Assert.False(runner.Reaches(Trace("debug", SyslogSeverity.Debug), "all"));
        Assert.False(runner.Reaches(Trace("x"), "nothing"));
        Assert.False(runner.AlwaysReaches("all"));
        Assert.True(Runner(Pipeline.Simple(1, 2, false), null).AlwaysReaches("messages"));
        Assert.Equal("TCP:1 and UDP:2 (this computer only)", PipelineRunner.Describe(Pipeline.Simple(1, 2, true)));
    }

    [Fact]
    public void AFilterWithSeveralConditionsNeedsThemAll()
    {
        var pipeline = new Pipeline
        {
            Nodes = [Node(NodeKind.Input, "in"), Node(NodeKind.Filter, "f", null, Severity(SyslogSeverity.Error), Text("disk")), Node(NodeKind.ShowInTab, "t")],
            Links = [new("in", "f"), new("f", "t")]
        };
        using var runner = Runner(pipeline, null);
        runner.Push("in", Trace("disk full", SyslogSeverity.Error));
        runner.Push("in", Trace("disk full", SyslogSeverity.Info));
        runner.Push("in", Trace("other", SyslogSeverity.Error));
        Assert.Equal(["disk full"], Read(runner.Tabs[0]));
    }

    [Fact]
    public void WhatCannotWorkIsExplained()
    {
        Assert.Empty(Sample().Check());
        Assert.Empty(Pipeline.Simple(601, 514, false).Check());
        Assert.Contains("Add an Input: without one no trace arrives", new Pipeline().Check());

        string Problems(Action<Pipeline> change)
        {
            var pipeline = Sample();
            change(pipeline);
            return string.Join(" | ", pipeline.Check());
        }

        Assert.Empty(Problems(p => p.Links.Add(new("errors", "nodebug")))); // Two ways to the same box, not a circle
        Assert.Contains("circle", Problems(p => p.Links.AddRange([new("errors", "nodebug"), new("nodebug", "errors")])));
        Assert.Contains("All has no output", Problems(p => p.Links.Add(new("all", "db"))));
        Assert.Contains("has no input", Problems(p => p.Links.Add(new("errors", "in"))));
        Assert.Contains("does not exist", Problems(p => p.Links.Add(new("errors", "ghost"))));
        Assert.Contains("Bad is not connected", Problems(p => p.Links.RemoveAll(l => l.To == "bad")));
        Assert.Contains("add a condition", Problems(p => p.Find("errors").Filter.Conditions.Clear()));
        Assert.Contains("not a valid regular expression", Problems(p => p.Find("errors").Filter.Conditions.Add(new ColorCondition { PropertyName = "Message", ComparisonType = ComparisonType.RegexMatch, ComparisonValue = "(" })));
        Assert.Contains("Two tabs are called All", Problems(p => p.Find("bad").Title = " ALL "));
        Assert.Contains("write the name of the tab", Problems(p => p.Find("bad").Title = " "));
        Assert.Contains("ports must be", Problems(p => p.Find("in").Input.UdpPort = 70_000));
        Assert.Contains("Two inputs use the TCP port 601", Problems(p =>
        {
            var other = Node(NodeKind.Input, "in2");
            other.Input.UdpPort = 999;
            p.Nodes.Add(other);
        }));

        // Files: a whole path here; only inside its own folder in a service
        Pipeline WithFile(string folder, string name = "a.log")
        {
            var pipeline = Sample();
            var file = Node(NodeKind.StoreInFile, "file", "File");
            (file.File.Folder, file.File.FileName) = (folder, name);
            pipeline.Nodes.Add(file);
            pipeline.Links.Add(new("errors", "file"));
            return pipeline;
        }

        Assert.Empty(WithFile(@"C:\Logs").Check());
        Assert.Empty(WithFile("").Check());
        Assert.Contains("whole path", string.Join("", WithFile("Logs").Check()));
        Assert.Contains("cannot be the name", string.Join("", WithFile("", "a?b").Check()));
        Assert.Contains("write the name of the file", string.Join("", WithFile("", " ").Check()));
        Assert.Empty(WithFile(@"errors\today").Check(true));
        foreach (var outside in new[] { @"C:\Windows", @"\\server\share", @"..\..\Windows", "/etc" })
            Assert.Contains("own Files folder", string.Join("", WithFile(outside).Check(true)));
        var twice = WithFile(@"C:\Logs");
        twice.Nodes.Add(Node(NodeKind.StoreInFile, "file2", "File 2"));
        twice.Find("file2").File.Folder = @"C:\Logs";
        twice.Find("file2").File.FileName = "A.LOG";
        twice.Links.Add(new("in", "file2"));
        Assert.Contains("Two boxes write the same files", string.Join("", twice.Check()));

        // Sending to its own input would never end
        string Resend(string host, int port, ResendProtocol protocol = ResendProtocol.Udp)
        {
            var pipeline = Sample();
            var resend = Node(NodeKind.Resend, "out", "Out");
            (resend.Resend.Host, resend.Resend.Port, resend.Resend.Protocol) = (host, port, protocol);
            pipeline.Nodes.Add(resend);
            pipeline.Links.Add(new("in", "out"));
            return string.Join("", pipeline.Check());
        }

        Assert.Equal("", Resend("logs.example.com", 514));
        Assert.Contains("for ever", Resend("127.0.0.1", 514));
        Assert.Contains("for ever", Resend("LOCALHOST", 601, ResendProtocol.Tcp));
        Assert.Contains("for ever", Resend(Environment.MachineName, 514));
        Assert.Equal("", Resend("127.0.0.1", 601)); // UDP 601 is not an input
        Assert.Contains("write the address", Resend("", 514));
        Assert.Contains("is not an address", Resend("a b", 514));
        Assert.Contains("port must be", Resend("x", 0));
    }

    [Fact]
    public void ItIsSavedAndReadBack()
    {
        var path = TestEnvironment.NewPath(".pipeline.json");
        var pipeline = Sample();
        pipeline.Find("in").X = 123;
        pipeline.Save(path);
        Assert.Contains("\"kind\": \"Discard\"", File.ReadAllText(path));
        var back = Pipeline.Load(path);
        Assert.Equal(pipeline.ToJson(), back.ToJson());
        Assert.Equal(123, back.Find("in").X);
        Assert.Equal(SyslogSeverity.Critical, Enum.Parse<SyslogSeverity>(back.Find("errors").Filter.Conditions[0].AlternativeValues[0]));

        // A file written by hand: what is missing or repeated is corrected, what is not known is left out
        var odd = Pipeline.FromJson("""{"nodes":[{"id":"a","kind":"Input"},{"id":"a","kind":"StoreInFile","input":{"tcpPort":1}},null,{"kind":"Resend","x":-5},{"id":"b","kind":"ShowInTab","tab":{"keepInService":5}}],"links":[{"from":"a","to":"b"},{"from":"a","to":"b"},null]}""");
        Assert.Equal(4, odd.Nodes.Count);
        Assert.Equal(4, odd.Nodes.Select(n => n.Id).Distinct().Count());
        Assert.NotNull(odd.Nodes[0].Input);
        Assert.Null(odd.Nodes[1].Input);
        Assert.Equal("syslog.log", odd.Nodes[1].File.FileName);
        Assert.Equal(("", 0d), (odd.Nodes[2].Resend.Host, odd.Nodes[2].X));
        Assert.Equal(1_000, odd.Nodes[3].Tab.KeepInService);
        Assert.Single(odd.Links);
        Assert.Equal("Pipeline", odd.Name);
        Assert.Throws<JsonException>(() => Pipeline.FromJson("null"));
        Assert.Throws<JsonException>(() => Pipeline.FromJson("{"));

        // The settings keep it, and without one the simple one is used
        var settings = new SettingsService(TestEnvironment.NewPath(".json"));
        Assert.Equal(["input", "messages", "database"], settings.Current.CurrentPipeline().Nodes.Select(n => n.Id));
        settings.Current.Pipeline = pipeline;
        settings.Save();
        Assert.Equal(pipeline.ToJson(), new SettingsService(settings.Path).Current.Pipeline.ToJson());
        Assert.Equal("Store in file", Pipeline.NameOf(NodeKind.StoreInFile));
        Assert.All(Enum.GetValues<NodeKind>(), k => Assert.NotEmpty(Pipeline.HintOf(k)));
    }

    [Fact]
    public void TheTabKeepsTheLastOnesWithNumbers()
    {
        var tab = new TabOutput("t", "T", 3);
        Assert.Empty(tab.ReadAfter(0, 10, out var last));
        Assert.Equal(0, last);
        for (var i = 1; i <= 5; i++) tab.Add(Trace(i.ToString()));
        Assert.Equal(["5", "4", "3"], tab.ReadAfter(0, 10, out last).Select(m => m.Message));
        Assert.Equal(5, last);
        Assert.Equal(["5"], tab.ReadAfter(4, 10, out _).Select(m => m.Message));
        Assert.Equal(["5", "4"], tab.ReadAfter(0, 2, out _).Select(m => m.Message));
        Assert.Empty(tab.ReadAfter(5, 10, out _));

        tab.Resize(5);
        tab.Add(Trace("6"));
        Assert.Equal(["6", "5", "4", "3"], tab.ReadAfter(0, 10, out _).Select(m => m.Message));
        tab.Resize(2);
        Assert.Equal(["6", "5"], tab.ReadAfter(0, 10, out _).Select(m => m.Message));

        var epoch = tab.Epoch;
        tab.Reset([Trace("a"), Trace("b")]);
        Assert.NotEqual(epoch, tab.Epoch);
        Assert.Equal(2, tab.Last);
        Assert.Equal(["b", "a"], tab.ReadAfter(0, 10, out _).Select(m => m.Message));
        tab.AddRange([Trace("c")]);
        Assert.Equal(["c"], tab.ReadAfter(2, 10, out _).Select(m => m.Message));
    }

    /// <summary>A trace that arrives while a tab is filled from the database, before it is stored, was lost.</summary>
    [Fact]
    public void FillingATabKeepsWhatIsNotStoredYet()
    {
        SyslogMessage At(long id, string text, string source = "")
        {
            var trace = Trace(text);
            (trace.Id, trace.Source) = (id, source);
            return trace;
        }

        var tab = new TabOutput("t", "T", 10);
        tab.AddRange([At(7, "stored"), At(8, "deleted"), At(12, "imported and deleted", "a.csv"), At(11, "stored after reading"), At(0, "waiting")]);
        tab.Reset([At(7, "stored"), At(10, "new import", "b.csv")], 10);
        Assert.Equal(["waiting", "stored after reading", "new import", "stored"], tab.ReadAfter(0, 10, out var last).Select(m => m.Message));
        Assert.Equal(4, last);
    }

    [Fact]
    public async Task TwoInputsWithTheirOwnPortsAndTabs()
    {
        var (udp1, udp2) = (TestEnvironment.FreePort(), TestEnvironment.FreePort());
        var pipeline = new Pipeline { Nodes = [Node(NodeKind.Input, "a", "A"), Node(NodeKind.Input, "b", "B"), Node(NodeKind.ShowInTab, "ta"), Node(NodeKind.ShowInTab, "tb")], Links = [new("a", "ta"), new("b", "tb")] };
        (pipeline.Nodes[0].Input.TcpPort, pipeline.Nodes[0].Input.UdpPort, pipeline.Nodes[0].Input.LocalOnly) = (TestEnvironment.FreePort(), udp1, true);
        (pipeline.Nodes[1].Input.TcpPort, pipeline.Nodes[1].Input.UdpPort, pipeline.Nodes[1].Input.LocalOnly) = (TestEnvironment.FreePort(), udp2, true);
        using var runner = Runner(pipeline, null);
        runner.Start();
        runner.Start(); // Nothing more
        Assert.True(runner.IsRunning);
        using (var udp = new UdpClient())
        {
            await udp.SendAsync(Encoding.UTF8.GetBytes("<14>Oct 11 22:14:15 h app: to a"), "127.0.0.1", udp1);
            await udp.SendAsync(Encoding.UTF8.GetBytes("<14>Oct 11 22:14:15 h app: to b"), "127.0.0.1", udp2);
        }

        await Wait.Until(() => runner.Received == 2, "both arrive");
        Assert.Equal(["to a"], Read(runner.Tabs[0]));
        Assert.Equal(["to b"], Read(runner.Tabs[1]));

        // A port that is taken: the other one does not stay open either
        var second = Runner(pipeline.Clone(), null);
        var problem = Assert.Throws<InvalidOperationException>(second.Start);
        Assert.StartsWith("A: Could not open", problem.Message);
        Assert.False(second.IsRunning);
        runner.Stop();
        Assert.False(runner.IsRunning);
        second.Start(); // Now they are free
        second.Stop();
    }

    [Fact]
    public async Task FilesChangeWithTheDayAndTheSize()
    {
        var folder = TestEnvironment.NewPath("");
        var now = new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Local);
        var options = new FileSinkOptions { FileName = "app.log", Rolling = FileRolling.Day, MaxFileMb = 1, KeepFiles = 0, Format = FileFormat.Text, Template = "{Timestamp:HH:mm} {Severity} {Hostname} {Nothing} {Message}" };
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "app-other.log"), "not ours");

        void Write(Action<FileSink> work)
        {
            var sink = new FileSink("File", options, folder, () => now);
            sink.Start();
            work(sink);
            sink.Dispose();
        }

        var trace = Trace("first\nline", SyslogSeverity.Error, received: now.ToUniversalTime());
        Write(sink => sink.Add(trace));
        Assert.Equal("10:00 Error web1 {Nothing} first line" + Environment.NewLine, File.ReadAllText(Path.Combine(folder, "app-20261215.log")));

        // The same day it goes on in the same file; then a new part when it is full
        var big = Trace(new string('x', 600 * 1024));
        Write(sink => { sink.Add(big); sink.Add(big); sink.Add(trace); });
        Assert.True(File.Exists(Path.Combine(folder, "app-20261215_001.log")));
        Assert.EndsWith("first line" + Environment.NewLine, File.ReadAllText(Path.Combine(folder, "app-20261215_001.log")));

        // Another day; only 2 files of this box are kept, and the other file is not touched
        File.SetLastWriteTime(Path.Combine(folder, "app-20261215.log"), now.AddHours(-1));
        now = now.AddDays(1);
        options.KeepFiles = 2;
        Write(sink => sink.Add(trace));
        await Wait.Until(() => Directory.GetFiles(folder).Length == 3, "the oldest leave");
        Assert.Equal(["app-20261215_001.log", "app-20261216.log", "app-other.log"], Directory.GetFiles(folder).Select(Path.GetFileName).Order());

        // By age
        File.SetLastWriteTime(Path.Combine(folder, "app-20261215_001.log"), now.AddDays(-10));
        (options.KeepFiles, options.KeepDays) = (0, 5);
        now = now.AddDays(1);
        Write(sink => sink.Add(trace));
        Assert.False(File.Exists(Path.Combine(folder, "app-20261215_001.log")));
        Assert.True(File.Exists(Path.Combine(folder, "app-other.log")));
    }

    [Theory]
    [InlineData(FileFormat.Original, FileRolling.Never, "data.txt", "data.txt")]
    [InlineData(FileFormat.Csv, FileRolling.Hour, "data", "data-2026121510.csv")]
    [InlineData(FileFormat.JsonLines, FileRolling.Month, "data", "data-202612.jsonl")]
    public void EachFormat(FileFormat format, FileRolling rolling, string name, string expected)
    {
        var folder = TestEnvironment.NewPath("");
        var options = new FileSinkOptions { FileName = name, Rolling = rolling, Format = format, MaxFileMb = 0 };
        for (var run = 0; run < 2; run++)
        {
            var sink = new FileSink("File", options, folder, () => new DateTime(2026, 12, 15, 10, 30, 0));
            sink.Start();
            sink.Add(Trace("=1+1, \"quoted\""));
            sink.Add(Trace("=1+1, \"quoted\""));
            sink.Dispose();
        }

        var lines = File.ReadAllLines(Path.Combine(folder, expected));
        switch (format)
        {
            case FileFormat.Original:
                Assert.Equal(Enumerable.Repeat("<14>=1+1, \"quoted\"", 4), lines);
                break;
            case FileFormat.Csv:
                Assert.Equal(5, lines.Length); // The header once, though several arrive together
                Assert.StartsWith("Id,", lines[0]);
                Assert.Contains("\"'=1+1, \"\"quoted\"\"\"", lines[1]);
                break;
            default:
                Assert.Equal(4, lines.Length);
                Assert.Equal("=1+1, \"quoted\"", JsonDocument.Parse(lines[3]).RootElement.GetProperty("Message").GetString());
                break;
        }
    }

    [Fact]
    public async Task AFolderThatCannotBeWrittenIsTold()
    {
        var file = TestEnvironment.NewPath(".txt");
        File.WriteAllText(file, "a file where the folder should be");
        var sink = new FileSink("Errors file", new FileSinkOptions(), file) { RetryDelay = TimeSpan.FromMilliseconds(50) };
        sink.Start();
        sink.Add(Trace());
        await Wait.Until(() => sink.Problem != null, "the problem is told");
        Assert.StartsWith("Errors file: ", sink.Problem);
        sink.Dispose();
        Assert.Equal(1, sink.Dropped);
    }

    [Fact]
    public async Task TracesAreSentToAnotherServer()
    {
        var (tcp, udp) = (TestEnvironment.FreePort(), TestEnvironment.FreePort());
        var received = new List<SyslogMessage>();
        using var other = new SyslogListener();
        other.MessageReceived += m => { lock (received) received.Add(m); };
        other.Start(tcp, udp, true);

        var pipeline = new Pipeline { Nodes = [Node(NodeKind.Input, "in"), Node(NodeKind.Resend, "u", "By UDP"), Node(NodeKind.Resend, "t", "By TCP")], Links = [new("in", "u"), new("in", "t")] };
        (pipeline.Find("u").Resend.Host, pipeline.Find("u").Resend.Port, pipeline.Find("u").Resend.Format) = ("127.0.0.1", udp, ResendFormat.Rfc3164);
        (pipeline.Find("t").Resend.Host, pipeline.Find("t").Resend.Port, pipeline.Find("t").Resend.Protocol, pipeline.Find("t").Resend.Format) = ("127.0.0.1", tcp, ResendProtocol.Tcp, ResendFormat.Rfc5424);
        (pipeline.Find("in").Input.TcpPort, pipeline.Find("in").Input.UdpPort, pipeline.Find("in").Input.LocalOnly) = (TestEnvironment.FreePort(), TestEnvironment.FreePort(), true);
        using var runner = Runner(pipeline, null);
        runner.Start();
        var trace = Trace("two\nlines", SyslogSeverity.Warning, "my host", "app", SyslogFacility.Local0);
        trace.ProcessId = 42;
        runner.Push("in", trace);
        await Wait.Until(() => { lock (received) return received.Count == 2; }, "both arrive");
        runner.Stop();
        lock (received)
        {
            Assert.All(received, m => Assert.Equal((SyslogSeverity.Warning, SyslogFacility.Local0, "my_host", "app", 42), (m.Severity, m.Facility, m.Hostname, m.AppName, m.ProcessId)));
            Assert.Contains(received, m => m.Message == "two\nlines"); // Octet counting keeps the lines together
        }

        Assert.Equal("<14>original", ResendSink.Format(new SyslogMessage { FullMessage = "<14>original" }, ResendFormat.Original));
        Assert.StartsWith("<14>1 ", ResendSink.Format(new SyslogMessage { Message = "x", Facility = SyslogFacility.User, Severity = SyslogSeverity.Info }, ResendFormat.Original));
        Assert.Contains(" - - - - - x", ResendSink.Format(new SyslogMessage { Message = "x" }, ResendFormat.Rfc5424));
    }

    [Fact]
    public async Task AServerThatDoesNotAnswerIsToldAndTriedAgain()
    {
        var port = TestEnvironment.FreePort();
        var sink = new ResendSink("Out", new ResendOptions { Host = "127.0.0.1", Port = port, Protocol = ResendProtocol.Tcp }) { RetryDelay = TimeSpan.FromMilliseconds(100) };
        sink.Start();
        sink.Add(Trace("waits"));
        await Wait.Until(() => sink.Problem != null, "the problem is told");

        var received = new List<string>();
        using var server = new SyslogListener();
        server.MessageReceived += m => { lock (received) received.Add(m.Message); };
        server.Start(port, TestEnvironment.FreePort(), true);
        await Wait.Until(() => { lock (received) return received.Count == 1; }, "it arrives later");
        await Wait.Until(() => sink.Problem == null, "the problem is gone");
        sink.Dispose();
        Assert.Equal(0, sink.Dropped);
    }

    [Fact]
    public void TheProblemOfABoxIsTheProblemOfThePipeline()
    {
        var file = TestEnvironment.NewPath(".txt");
        File.WriteAllText(file, "a file");
        var pipeline = new Pipeline { Nodes = [Node(NodeKind.Input, "in"), Node(NodeKind.StoreInFile, "f", "Log")], Links = [new("in", "f")] };
        pipeline.Find("f").File.Folder = file;
        using var runner = Runner(pipeline, null);
        Assert.Equal("", runner.Problem);
    }

    [Fact]
    public void TheTemplateTakesEachField()
    {
        var trace = Trace("text", SyslogSeverity.Notice, "h", "a", SyslogFacility.Mail, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        (trace.ProcessId, trace.MessageId, trace.Source) = (7, "ID1", "file.csv");
        var line = FileSink.Template("{received:yyyy} {severity} {facility} {hostname} {appname} {processid} {messageid} {message} {original} {source} {Timestamp:not a format %}")(trace);
        Assert.StartsWith("2026 Notice Mail h a 7 ID1 text <14>text file.csv ", line);
    }
}
