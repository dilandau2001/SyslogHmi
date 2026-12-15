#nullable disable
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using SyslogHmi.Ai;
using SyslogHmi.Models;

namespace SyslogHmiTests.Ai;

/// <summary>A model that answers what the test wrote.</summary>
internal sealed class FakeModel(params ChatReply[] replies) : IChatModel
{
    private readonly Queue<ChatReply> _replies = new(replies);

    /// <summary>What was sent in each request, and whether it offered tools.</summary>
    public List<(JsonArray Messages, bool Tools)> Requests { get; } = [];
    public int Context { get; init; } = 8_192;
    public Exception Failure { get; set; }

    public static ChatReply Say(string text) => new(text, [], "stop");
    public static ChatReply Call(string name, string arguments) => new("", [new ToolCall("c1", name, arguments)], "tool_calls");

    public Task<ChatReply> CompleteAsync(JsonArray messages, JsonArray tools, Action<string> onText, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Failure != null) throw Failure;
        Requests.Add(((JsonArray)messages.DeepClone(), tools != null));
        var reply = _replies.Count > 1 ? _replies.Dequeue() : _replies.Peek();
        if (reply.Text.Length > 0) onText(reply.Text);
        return Task.FromResult(reply);
    }

    public Task<int> ContextLengthAsync(CancellationToken cancellationToken) => Task.FromResult(Context);
}

internal sealed class Observer : IAgentObserver
{
    public string Text { get; private set; } = "";
    public List<(string Name, string Sql, string Result)> Tools { get; } = [];
    public void OnText(string text) => Text += text;
    public void OnTool(string name, string arguments, string sql, string result) => Tools.Add((name, sql, result));
}

public class TraceAgentTests : DatabaseTest
{
    private readonly Observer _observer = new();

    private Task<string> Ask(FakeModel model, int rounds = 5) =>
        new TraceAgent(model, new TraceTools(Database), rounds).AskAsync("how many?", _observer, CancellationToken.None);

    [Fact]
    public async Task RunsTheToolAndAnswersWithItsResult()
    {
        Database.SaveMessagesBulk([Trace(), Trace()]);
        var model = new FakeModel(FakeModel.Call("query_traces", """{"sql":"SELECT COUNT(*) AS N FROM SyslogMessages"}"""), FakeModel.Say("There are 2"));

        Assert.Equal("There are 2", await Ask(model));

        var tool = Assert.Single(_observer.Tools);
        Assert.Contains("COUNT(*)", tool.Sql);
        Assert.Contains("2", tool.Result);
        Assert.Equal("tool", (string)model.Requests[1].Messages[^1]["role"]);
    }

    [Fact]
    public async Task LastRoundOffersNoTools()
    {
        var model = new FakeModel(FakeModel.Call("read_trace", """{"id":1}"""), FakeModel.Call("read_trace", """{"id":2}"""), FakeModel.Say("enough"));

        Assert.Equal("enough", await Ask(model, 2));
        Assert.Equal([true, true, false], model.Requests.Select(r => r.Tools));
    }

    [Fact]
    public async Task RepeatedCallsStop()
    {
        var model = new FakeModel(FakeModel.Call("trace_overview", "{}"));
        await Assert.ThrowsAsync<ModelException>(() => Ask(model, 50));
        Assert.True(model.Requests.Count < 10);
    }

    [Fact]
    public async Task EmptyAnswerGetsOneReminder()
    {
        var model = new FakeModel(FakeModel.Say(""), FakeModel.Say("now yes"));
        Assert.Equal("now yes", await Ask(model));
        Assert.Contains("Answer my question now", (string)model.Requests[1].Messages[^1]["content"]);
    }

    [Fact]
    public async Task FailedQuestionLeavesTheConversationAsItWas()
    {
        var model = new FakeModel(FakeModel.Say("first"));
        var agent = new TraceAgent(model, new TraceTools(Database), 5);
        await agent.AskAsync("one", _observer, CancellationToken.None);
        model.Failure = new ModelException("down");

        await Assert.ThrowsAsync<ModelException>(() => agent.AskAsync("two", _observer, CancellationToken.None));

        Assert.Equal(2, agent.History.Count);
    }

    [Fact]
    public async Task LongConversationIsCutToFitTheModel()
    {
        var model = new FakeModel(FakeModel.Say(new string('x', 2_000))) { Context = 2_048 };
        var agent = new TraceAgent(model, new TraceTools(Database), 5);
        for (var i = 0; i < 8; i++) await agent.AskAsync("question " + i, _observer, CancellationToken.None);

        var last = model.Requests[^1].Messages;
        Assert.True(last.Count < 8);
        Assert.Equal("user", (string)last[1]["role"]);
        Assert.Equal("question 7", (string)last[^1]["content"]);
    }
}

public class TraceToolsTests : DatabaseTest
{
    private string Run(string name, string arguments, int max = 10_000) => new TraceTools(Database).Run(name, arguments, max, CancellationToken.None).Result;

    public TraceToolsTests() => Database.SaveMessagesBulk(
    [
        Trace("disk 100% full", SyslogSeverity.Critical, "db1", "kernel"), Trace("all fine", SyslogSeverity.Info, "web1"),
        Trace("it's old", SyslogSeverity.Error, "web2", received: DateTime.UtcNow.AddDays(-3))
    ]);

    [Fact]
    public void SearchCombinesItsFilters()
    {
        Assert.Contains("disk 100% full", Run("search_traces", """{"text":"100%","host":"DB","max_severity":"3"}"""));
        Assert.Contains("it's old", Run("search_traces", """{"text":"it's"}"""));
        Assert.Equal("No rows.", Run("search_traces", """{"text":"it's","last_hours":24}"""));
        Assert.DoesNotContain("all fine", Run("search_traces", """{"max_severity":3}"""));
    }

    [Fact]
    public void OverviewAndReadTrace()
    {
        Assert.Contains("db1", Run("trace_overview", ""));
        var text = Run("read_trace", """{"id":2,"context":1}""");
        Assert.Contains("<14>all fine", text);
        Assert.Contains("disk 100% full", text);
    }

    [Theory]
    [InlineData("query_traces", """{"sql":"DELETE FROM SyslogMessages"}""")]
    [InlineData("query_traces", "{}")]
    [InlineData("query_traces", "not json")]
    [InlineData("query_traces", "[1]")]
    [InlineData("read_trace", "{}")]
    [InlineData("format_disk", "{}")]
    public void MistakesOfTheModelComeBackAsText(string name, string arguments)
    {
        Assert.StartsWith("Error:", Run(name, arguments));
        Assert.Equal(3, Database.GetTotalMessageCount());
    }

    [Fact]
    public void LongResultsAreCut()
    {
        Database.SaveMessagesBulk(Enumerable.Range(0, 300).Select(_ => Trace(new string('y', 500))));
        var text = Run("query_traces", """{"sql":"SELECT * FROM SyslogMessages ORDER BY Id DESC"}""", 3_000);
        Assert.True(text.Length < 3_300);
        Assert.Contains("[Cut:", text);
    }
}

public class ChatClientTests
{
    private sealed class Server(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(string Url, string Key, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.Parameter, body));
            return answer(request, body);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Stream(params string[] data) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(string.Concat(data.Select(d => $"data: {d}\n\n")) + "data: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
    };

    private static ChatClient Client(Server server, string model = "m") => new(new AiSettings { Model = model }, "sample-key", server);

    [Fact]
    public async Task PutsTogetherTextAndToolCallsOfAStream()
    {
        var server = new Server((_, _) => Stream(
            """{"choices":[{"delta":{"content":"Hel"}}]}""", """{"choices":[{"delta":{"content":"lo"}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"a","function":{"name":"read_trace","arguments":"{\"id\""}}]}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":":1}"}}]},"finish_reason":"tool_calls"}]}"""));
        var seen = "";

        var reply = await Client(server).CompleteAsync([], TraceTools.Definitions(), t => seen += t, CancellationToken.None);

        Assert.Equal(("Hello", "Hello", "tool_calls"), (reply.Text, seen, reply.FinishReason));
        Assert.Equal(new ToolCall("a", "read_trace", "{\"id\":1}"), Assert.Single(reply.ToolCalls));
        Assert.Equal(("http://localhost:1234/v1/chat/completions", "sample-key"), (server.Requests[0].Url, server.Requests[0].Key));
        Assert.Contains("query_traces", server.Requests[0].Body);
    }

    [Fact]
    public async Task AcceptsAnAnswerInOnePieceAndTheFirstModel()
    {
        var server = new Server((r, _) => r.Method == HttpMethod.Get
            ? Json("""{"data":[{"id":"text-embed"},{"id":"qwen","loaded_context_length":16384}]}""")
            : Json("""{"choices":[{"message":{"content":"hi"}}]}"""));
        using var client = Client(server, "");

        Assert.Equal(["qwen"], await client.ListModelsAsync(CancellationToken.None));
        Assert.Equal(16384, await client.ContextLengthAsync(CancellationToken.None));
        Assert.Equal("hi", (await client.CompleteAsync([], null, null, CancellationToken.None)).Text);
        Assert.Contains("\"qwen\"", server.Requests[^1].Body);
    }

    [Fact]
    public async Task ErrorsSayWhatHappened()
    {
        async Task<string> Fail(Server server, string model = "m") =>
            (await Assert.ThrowsAsync<ModelException>(() => Client(server, model).CompleteAsync([], null, null, CancellationToken.None))).Message;

        Assert.Contains("too long", await Fail(new Server((_, _) => Json("""{"error":{"message":"too long"}}""", HttpStatusCode.BadRequest))));
        Assert.Contains("crashed", await Fail(new Server((_, _) => Stream("""{"error":"crashed"}"""))));
        Assert.Contains("Is it running?", await Fail(new Server((_, _) => throw new HttpRequestException())));
        Assert.Contains("no model loaded", await Fail(new Server((_, _) => Json("""{"data":[]}""")), ""));
    }

    [Theory]
    [InlineData("localhost:1234", "http://localhost:1234/v1", false, false)]
    [InlineData("http://127.0.0.1:11434/v1/", "http://127.0.0.1:11434/v1", false, false)]
    [InlineData("https://ai.example.com/api", "https://ai.example.com/api", true, false)]
    [InlineData("http://ai.example.com", "http://ai.example.com/v1", true, true)]
    public void AddressesAreUnderstood(string written, string expected, bool remote, bool exposed)
    {
        Assert.Equal(expected, ChatClient.NormalizeUrl(written));
        Assert.Equal((remote, exposed), (ChatClient.IsRemote(written), ChatClient.IsExposed(written)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("file:///c:/x")]
    public void OtherAddressesAreRejected(string written) => Assert.Throws<ModelException>(() => ChatClient.NormalizeUrl(written));
}
