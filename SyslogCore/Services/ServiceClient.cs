using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using SyslogHmi.Models;

namespace SyslogHmi.Services
{
    /// <summary>Why the service did not do what was asked.</summary>
    public enum ServiceProblem
    {
        /// <summary>The service answered that it cannot do it.</summary>
        Refused,

        /// <summary>The service does not answer; it may later.</summary>
        Unreachable,

        /// <summary>The password is missing or wrong.</summary>
        Password,

        /// <summary>The user has not accepted the certificate of the service.</summary>
        Certificate
    }

    public sealed class ServiceException(ServiceProblem problem, string message, Exception inner = null) : InvalidOperationException(message, inner)
    {
        public ServiceProblem Problem { get; } = problem;
    }

    /// <summary>The traces and rules of a service, in this computer or in another one.</summary>
    /// <remarks>The calls wait for the answer, like those of the database: use them out of the thread of the interface.</remarks>
    public sealed partial class ServiceClient : ITraceStore, IDisposable
    {
        /// <summary>A page of another site cannot send this header, so it cannot change anything with the session of the user.</summary>
        public const string RequiredHeader = "X-Dilan-Syslog";

        internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
        private static readonly TimeSpan Short = TimeSpan.FromSeconds(10);

        private readonly string _password;
        private readonly HttpClient _http;
        private readonly Lock _login = new();
        private ServiceException _blocked;
        private int _session;

        /// <param name="address">See <see cref="ParseAddress"/>.</param>
        /// <param name="certificate">Fingerprint the user accepted for this service; empty if none.</param>
        public ServiceClient(Uri address, string password, string certificate = "")
        {
            Address = address;
            _password = password;
            var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(5) };
            handler.SslOptions.RemoteCertificateValidationCallback = (_, received, _, errors) =>
            {
                if (errors == SslPolicyErrors.None) return true;
                if (received == null) return false;
                var fingerprint = received.GetCertHashString(HashAlgorithmName.SHA256);
                if (fingerprint.Equals(certificate, StringComparison.OrdinalIgnoreCase)) return true;
                UnknownCertificate = fingerprint;
                return false;
            };
            _http = new HttpClient(handler) { BaseAddress = address, Timeout = Timeout.InfiniteTimeSpan };
            _http.DefaultRequestHeaders.Add(RequiredHeader, "1");
        }

        public Uri Address { get; }
        public string Place => "the service at " + Address.Authority;

        /// <summary>Fingerprint of the certificate that was refused; null if none was.</summary>
        public string UnknownCertificate { get; private set; }

        /// <summary>The address the user wrote: "server", "server:8514" or complete.</summary>
        /// <exception cref="ServiceException">It is not an address, or the password would travel without encryption.</exception>
        public static Uri ParseAddress(string text)
        {
            text = text?.Trim() ?? "";
            var hasScheme = text.Contains("://");
            if (!Uri.TryCreate(hasScheme ? text : "https://" + text, UriKind.Absolute, out var uri) || uri.Host.Length == 0 ||
                uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0)
                throw new ServiceException(ServiceProblem.Refused, "Write the address of the service, for example https://server:8514");

            var scheme = !hasScheme && uri.IsLoopback ? "http" : uri.Scheme; // The service of this computer has no encryption unless it is shared
            if (scheme == "http" && !uri.IsLoopback)
                throw new ServiceException(ServiceProblem.Refused, "The password would travel without encryption. Use https, and turn on \"Other computers can open the web page\" in the service");
            var port = WrittenPort().IsMatch(text) ? uri.Port : WebSettings.DefaultPort;
            return new UriBuilder(scheme, uri.Host, port).Uri;
        }

        [GeneratedRegex(@"^(\w+://)?(\[[^\]]*\]|[^/:\[\]]+):\d+(/|\z)")]
        private static partial Regex WrittenPort();

        /// <summary>Checks the address, the certificate and the password.</summary>
        public ServiceStatus Connect()
        {
            LogIn(_session);
            return GetStatus();
        }

        public ServiceStatus GetStatus() => Get<ServiceStatus>("api/status");

        /// <summary>The traces stored after one, newest first. If there are many, the oldest ones: ask again for the rest.</summary>
        public List<SyslogMessage> GetMessagesAfter(long id, int count)
        {
            var messages = DatabaseService.ToMessages(ExecuteQuery($"SELECT * FROM SyslogMessages WHERE Id > {id} ORDER BY Id LIMIT {count}", count));
            messages.Reverse();
            return messages;
        }

        public List<SyslogMessage> GetLastMessages(int count) => GetMessagesBefore(long.MaxValue, count);

        public List<SyslogMessage> GetMessagesBefore(long id, int count) =>
            DatabaseService.ToMessages(ExecuteQuery($"SELECT * FROM SyslogMessages WHERE Id < {id} ORDER BY Id DESC LIMIT {count}", count));

        public long GetTotalMessageCount() => GetStatus().Stored;
        public long GetSizeOnDisk() => GetStatus().Size;

        public QueryResult ExecuteQuery(string sql, int maxRows, CancellationToken cancellationToken = default, TimeSpan? timeout = null)
        {
            var answer = Post<QueryAnswer>("api/query", new QueryRequest(sql, maxRows, true), TimeSpan.FromMinutes(2), cancellationToken);
            return new QueryResult(answer.Columns, answer.Rows.Select(row => Array.ConvertAll(row, ToValue)).ToList(), answer.Truncated);
        }

        private static object ToValue(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Null => DBNull.Value,
            JsonValueKind.Number => value.TryGetInt64(out var whole) ? (object)whole : value.GetDouble(),
            _ => value.ToString()
        };

        /// <summary>How long the service keeps its traces, and what they take.</summary>
        public StorageStatus GetStorage() => Get<StorageStatus>("api/storage");

        /// <summary>The folder of the archives does not change: only who installs the service can choose it.</summary>
        public StorageStatus SaveStorage(StorageSettings settings) => Post<StorageStatus>("api/storage", settings, Short);

        public void CleanStorage() => Send(HttpMethod.Post, "api/storage/clean", null, Short, default).Dispose();

        public PipelineState GetPipeline() => Get<PipelineState>("api/pipeline");

        /// <summary>The service checks it again: a problem comes as an error. The passwords go apart, by the id of their box.</summary>
        public PipelineState SavePipeline(Pipeline pipeline) => Post<PipelineState>("api/pipeline", new
        {
            pipeline = pipeline.WithoutSecrets(),
            simple = false,
            passwords = pipeline.Nodes.Where(n => n.Database is { Password.Length: > 0 }).ToDictionary(n => n.Id, n => n.Database.Password)
        }, Short);

        public List<TabInfo> GetTabs() => Get<List<TabInfo>>("api/tabs");

        /// <summary>The traces of a tab after a number, newest first, and the number of the newest.</summary>
        public (List<SyslogMessage> Traces, long Last) GetTab(string id, long after, int max)
        {
            var answer = Get<TabTraces>($"api/tabs/{Uri.EscapeDataString(id)}?after={after}&max={max}");
            return (answer.Traces.Select(t => t.ToMessage()).ToList(), answer.Last);
        }

        public bool HasImport(string source) =>
            ExecuteQuery($"SELECT EXISTS (SELECT 1 FROM SyslogMessages WHERE Source = {SqlFilter.Literal(source)})", 1).Rows[0][0] is 1L;

        public ImportResult Import(string path, string source, CancellationToken cancellationToken) =>
            Read<ImportResult>(Send(HttpMethod.Post, $"api/import?again=true&name={Uri.EscapeDataString(source)}",
                () => new StreamContent(File.OpenRead(path)), TimeSpan.FromHours(1), cancellationToken));

        public int DeleteImported() => Read<int>(Send(HttpMethod.Delete, "api/imported", null, TimeSpan.FromMinutes(5), default));

        /// <summary>The service does not allow it: whoever has the password could delete what was received.</summary>
        public void DeleteAllMessages() =>
            throw new ServiceException(ServiceProblem.Refused, "The received traces of a service cannot be deleted from another program");

        public List<ColorRule> GetAllColorRules() => Get<RuleDto[]>("api/rules").Select(dto => dto.ToStoredRule()).ToList();

        public void SaveColorRule(ColorRule rule)
        {
            var saved = Post<RuleDto>("api/rules", RuleDto.From(rule), Short);
            rule.Id = saved.Id;
        }

        public void SaveColorRuleOrder(IReadOnlyList<int> ids) => Send(HttpMethod.Post, "api/rules/order", () => Content(ids), Short, default).Dispose();
        public void DeleteColorRule(int ruleId) => Send(HttpMethod.Delete, $"api/rules/{ruleId}", null, Short, default).Dispose();

        private T Get<T>(string path) => Read<T>(Send(HttpMethod.Get, path, null, Short, default));

        private T Post<T>(string path, object body, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            Read<T>(Send(HttpMethod.Post, path, () => Content(body), timeout, cancellationToken));

        private static ByteArrayContent Content(object body)
        {
            var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, Json));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return content;
        }

        private static T Read<T>(HttpResponseMessage response)
        {
            using (response)
            {
                try
                {
                    using var stream = response.Content.ReadAsStream();
                    return JsonSerializer.Deserialize<T>(stream, Json) ?? throw new JsonException();
                }
                catch (JsonException ex)
                {
                    throw new ServiceException(ServiceProblem.Refused, "The answer is not the one of a DilanSyslogHmi service of this version", ex);
                }
            }
        }

        /// <summary>Asks the service, opening the session again if it has ended or the service has restarted.</summary>
        private HttpResponseMessage Send(HttpMethod method, string path, Func<HttpContent> content, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var session = _session;
            if (session == 0)
            {
                LogIn(session);
                session = _session;
            }

            var response = SendOnce(method, path, content, timeout, cancellationToken);
            if (response.StatusCode != HttpStatusCode.Unauthorized) return Check(response);
            response.Dispose();
            LogIn(session);
            return Check(SendOnce(method, path, content, timeout, cancellationToken));
        }

        /// <param name="ended">The session that does not work; if another thread opened a new one meanwhile, there is nothing to do.</param>
        private void LogIn(int ended)
        {
            lock (_login)
            {
                // The service limits the attempts: a wrong password is not sent again
                if (_blocked != null) throw new ServiceException(_blocked.Problem, _blocked.Message);
                if (_session != ended) return;
                try
                {
                    if (string.IsNullOrEmpty(_password)) throw new ServiceException(ServiceProblem.Password, "Write the password of the service");
                    using var response = SendOnce(HttpMethod.Post, "api/login", () => Content(new LoginRequest(_password)), Short, default);
                    if (response.StatusCode == HttpStatusCode.Unauthorized) throw new ServiceException(ServiceProblem.Password, "That is not the password of the service");
                    Check(response);
                    _session++;
                }
                catch (ServiceException ex) when (ex.Problem is ServiceProblem.Password or ServiceProblem.Certificate)
                {
                    _blocked = ex;
                    throw;
                }
            }
        }

        private HttpResponseMessage SendOnce(HttpMethod method, string path, Func<HttpContent> content, TimeSpan timeout, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Content = content?.Invoke();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            try
            {
                return _http.Send(request, HttpCompletionOption.ResponseContentRead, limit.Token);
            }
            catch (HttpRequestException ex) when (ex.InnerException is AuthenticationException && UnknownCertificate != null)
            {
                throw new ServiceException(ServiceProblem.Certificate, "The certificate of the service is not the one you accepted. Connect again to check it", ex);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                throw new ServiceException(ServiceProblem.Unreachable, $"{Address.Authority} does not answer. Check the address, that the service is running and the firewall", ex);
            }
        }

        /// <summary>The answer, if it is a good one; otherwise the error the service explains.</summary>
        private static HttpResponseMessage Check(HttpResponseMessage response)
        {
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    throw new ServiceException(ServiceProblem.Unreachable, "Too many attempts. Wait a minute");
                string error = null;
                try
                {
                    using var stream = response.Content.ReadAsStream();
                    using var json = JsonDocument.Parse(stream);
                    if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var text)) error = text.ToString();
                }
                catch (JsonException) { }

                throw new ServiceException(ServiceProblem.Refused, error ?? $"The service answered with the error {(int)response.StatusCode}");
            }
        }

        public void Dispose() => _http.Dispose();
    }
}
