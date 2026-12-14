using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using SyslogHmi.Models;

namespace SyslogHmi.Ai
{
    /// <summary>One tool the model wants to run.</summary>
    public sealed record ToolCall(string Id, string Name, string Arguments);

    /// <summary>Complete answer of the model to one request.</summary>
    public sealed record ChatReply(string Text, IReadOnlyList<ToolCall> ToolCalls, string FinishReason);

    /// <summary>The model server answered with an error, or could not be reached.</summary>
    public sealed class ModelException(string message, Exception inner = null) : Exception(message, inner);

    /// <summary>What the agent needs from a model.</summary>
    public interface IChatModel
    {
        /// <summary>Sends the conversation and returns the answer. The text also goes to <paramref name="onText"/> as it arrives.</summary>
        Task<ChatReply> CompleteAsync(JsonArray messages, JsonArray tools, Action<string> onText, CancellationToken cancellationToken);

        /// <summary>Tokens the model takes in one request; 0 when the server does not say.</summary>
        Task<int> ContextLengthAsync(CancellationToken cancellationToken);
    }

    /// <summary>
    /// Client of a server with the OpenAI chat API: LM Studio, Ollama, vLLM, llama.cpp or a company server.
    /// </summary>
    public sealed class ChatClient : IChatModel, IDisposable
    {
        private readonly HttpClient _http;
        private readonly string _base;
        private readonly double _temperature;
        private readonly TimeSpan _silence;
        private string _model;

        public ChatClient(AiSettings settings, string apiKey, HttpMessageHandler handler = null)
        {
            _base = NormalizeUrl(settings.BaseUrl);
            _model = settings.Model?.Trim();
            _temperature = settings.Temperature;
            _silence = TimeSpan.FromSeconds(settings.TimeoutSeconds);

            // No redirects: the key and the traces only go to the address the user wrote.
            // A server on this computer is reached directly, even if Windows has a proxy.
            _http = new HttpClient(handler ?? new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = !new Uri(_base).IsLoopback,
                ConnectTimeout = TimeSpan.FromSeconds(10)
            });
            _http.Timeout = Timeout.InfiniteTimeSpan; // A local model may take minutes; the silence is what is limited
            if (!string.IsNullOrEmpty(apiKey)) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        /// <summary>The address to which /chat/completions is added. Without a path, /v1 is assumed.</summary>
        public static string NormalizeUrl(string url)
        {
            url = (url ?? string.Empty).Trim().TrimEnd('/');
            if (url.Length > 0 && !url.Contains("://")) url = "http://" + url;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                throw new ModelException("The address of the model server is not valid. Example: http://localhost:1234/v1");
            return uri.AbsolutePath.Length <= 1 ? url + "/v1" : url;
        }

        /// <summary>True when the server is another computer.</summary>
        public static bool IsRemote(string url)
        {
            try { return !new Uri(NormalizeUrl(url)).IsLoopback; }
            catch (ModelException) { return false; }
        }

        /// <summary>True when the traces would travel to another computer without encryption.</summary>
        public static bool IsExposed(string url) =>
            IsRemote(url) && NormalizeUrl(url).StartsWith("http://", StringComparison.OrdinalIgnoreCase);

        /// <summary>Models the server offers. Embedding models are left out: they cannot chat.</summary>
        public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken)
        {
            var list = await GetAsync(_base + "/models", cancellationToken).ConfigureAwait(false);
            return Entries(list).Select(m => Text(m["id"]))
                .Where(id => id.Length > 0 && !id.Contains("embed", StringComparison.OrdinalIgnoreCase)).ToList();
        }

        public async Task<int> ContextLengthAsync(CancellationToken cancellationToken)
        {
            var model = await ModelAsync(cancellationToken).ConfigureAwait(false);
            var root = new Uri(_base).GetLeftPart(UriPartial.Authority);

            // LM Studio says the context it loaded the model with in its own API; the others, if at all, in the list of models
            foreach (var url in new[] { root + "/api/v0/models", _base + "/models" })
            {
                JsonNode list;
                try { list = await GetAsync(url, cancellationToken).ConfigureAwait(false); }
                catch (ModelException) { continue; }
                var entry = Entries(list).FirstOrDefault(m => Text(m["id"]) == model);
                foreach (var name in new[] { "loaded_context_length", "context_length", "max_model_len", "context_window" })
                    if (entry?[name] is JsonValue value && value.TryGetValue<int>(out var length) && length > 0) return length;
            }

            return 0;
        }

        public async Task<ChatReply> CompleteAsync(JsonArray messages, JsonArray tools, Action<string> onText, CancellationToken cancellationToken)
        {
            var body = new JsonObject
            {
                ["model"] = await ModelAsync(cancellationToken).ConfigureAwait(false),
                ["temperature"] = _temperature,
                ["stream"] = true,
                ["messages"] = messages.DeepClone()
            };
            if (tools is { Count: > 0 }) body["tools"] = tools.DeepClone();

            using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            silence.CancelAfter(_silence);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, _base + "/chat/completions");
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, silence.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw await ErrorAsync(response, silence.Token).ConfigureAwait(false);

                var builder = new ReplyBuilder(onText);
                if (response.Content.Headers.ContentType?.MediaType == "application/json")
                {
                    // A server that ignores "stream" and answers in one piece
                    builder.Add(Parse(await response.Content.ReadAsStringAsync(silence.Token).ConfigureAwait(false)));
                    return builder.Build();
                }

                using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(silence.Token).ConfigureAwait(false), Encoding.UTF8);
                while (await reader.ReadLineAsync(silence.Token).ConfigureAwait(false) is { } line)
                {
                    silence.CancelAfter(_silence);
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    var data = line[5..].Trim();
                    if (data == "[DONE]") break;
                    builder.Add(Parse(data));
                }

                return builder.Build();
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ModelException($"The model server sent nothing for {_silence.TotalSeconds:0} seconds. Try a smaller model, or raise the limit in Settings.");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                throw Unreachable(ex);
            }
        }

        private async Task<string> ModelAsync(CancellationToken cancellationToken)
        {
            if (!string.IsNullOrEmpty(_model)) return _model;
            var models = await ListModelsAsync(cancellationToken).ConfigureAwait(false);
            return _model = models.FirstOrDefault()
                            ?? throw new ModelException("The server has no model loaded. Load one (in LM Studio: Developer > Load model) and try again.");
        }

        private async Task<JsonNode> GetAsync(string url, CancellationToken cancellationToken)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                using var response = await _http.GetAsync(url, limit.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw await ErrorAsync(response, limit.Token).ConfigureAwait(false);
                return Parse(await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false))
                       ?? throw new ModelException("The server did not answer with JSON. Check that the address is the one of an OpenAI-compatible API.");
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested) { throw Unreachable(ex); }
            catch (HttpRequestException ex) { throw Unreachable(ex); }
        }

        private ModelException Unreachable(Exception ex) =>
            new($"Could not talk to the model server at {_base}. Is it running? (In LM Studio: Developer > Start server.)", ex);

        private static async Task<ModelException> ErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var message = ErrorText((Parse(text) as JsonObject)?["error"]);
            return new ModelException($"The model server answered {(int)response.StatusCode}: {(message.Length > 0 ? message : response.ReasonPhrase)}");
        }

        private static string ErrorText(JsonNode error) => error is JsonObject detail ? Text(detail["message"]) : Text(error);

        private static IEnumerable<JsonObject> Entries(JsonNode list) => ((list as JsonObject)?["data"] as JsonArray ?? []).OfType<JsonObject>();

        private static JsonNode Parse(string text)
        {
            try { return JsonNode.Parse(text); }
            catch (JsonException) { return null; }
        }

        internal static string Text(JsonNode node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

        public void Dispose() => _http.Dispose();

        /// <summary>Puts together the pieces of a streamed answer.</summary>
        private sealed class ReplyBuilder(Action<string> onText)
        {
            private readonly StringBuilder _text = new();
            private readonly SortedDictionary<int, (string Id, string Name, StringBuilder Arguments)> _calls = [];
            private string _finish = string.Empty;

            public void Add(JsonNode item)
            {
                if (item is not JsonObject data) return;
                if (data["error"] is { } error) throw new ModelException("The model server failed: " + ErrorText(error));
                if ((data["choices"] as JsonArray)?.FirstOrDefault() is not JsonObject choice) return;
                if (Text(choice["finish_reason"]) is { Length: > 0 } finish) _finish = finish;
                if ((choice["delta"] ?? choice["message"]) is not JsonObject delta) return;

                var text = Text(delta["content"]);
                if (text.Length > 0)
                {
                    _text.Append(text);
                    onText?.Invoke(text);
                }

                foreach (var part in (delta["tool_calls"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var index = part["index"] is JsonValue number && number.TryGetValue<int>(out var i) ? i : _calls.Count;
                    if (!_calls.TryGetValue(index, out var call)) call = (string.Empty, string.Empty, new StringBuilder());
                    var function = part["function"] as JsonObject;
                    if (Text(part["id"]) is { Length: > 0 } id) call.Id = id;
                    if (Text(function?["name"]) is { Length: > 0 } name) call.Name = name;
                    call.Arguments.Append(Text(function?["arguments"]));
                    _calls[index] = call;
                }
            }

            public ChatReply Build() => new(_text.ToString(),
                _calls.Select(c => new ToolCall(c.Value.Id.Length > 0 ? c.Value.Id : "call_" + c.Key, c.Value.Name, c.Value.Arguments.ToString())).ToList(),
                _finish);
        }
    }
}
