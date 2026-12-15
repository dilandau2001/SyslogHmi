using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting.WindowsServices;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogService;

/// <summary>The web page and its API. Everything but the page itself and the login needs an open session.</summary>
public static class WebServer
{
    private const int MaxPage = 1_000;
    private const int MaxRows = 100_000;
    private const int MaxExport = 200_000;
    private const long MaxImport = 1024L * 1024 * 1024;

    private static readonly Dictionary<string, string> Files = new()
    {
        ["index.html"] = "text/html; charset=utf-8", ["app.js"] = "text/javascript; charset=utf-8", ["app.css"] = "text/css; charset=utf-8"
    };

    public static WebApplication Create(SettingsService settings, DatabaseService database)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Services.AddWindowsService(o => o.ServiceName = ServiceInfo.Name);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Services.AddSingleton(settings).AddSingleton(database).AddSingleton(TimeProvider.System).AddSingleton<Sessions>();
        builder.Services.AddSingleton(_ => new RetentionService(database));
        builder.Services.AddSingleton<Reception>().AddHostedService(s => s.GetRequiredService<Reception>());
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(25));
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(Network(context.Connection.RemoteIpAddress),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
        });

        var web = settings.Current.Web;
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.AddServerHeader = false;
            if (web.Remote) o.ListenAnyIP(web.Port, l => l.UseHttps(Certificate.Load(AppPaths.File("web.pfx"))));
            else o.ListenLocalhost(web.Port);
        });

        var app = builder.Build();
        app.Use(GuardAsync);
        app.UseRouting();
        app.UseRateLimiter();
        app.MapGet("/", () => Page("index.html"));
        app.MapGet("/{file}", (string file) => Page(file));
        MapSession(app);
        MapTraces(app);
        MapRules(app);
        MapStorage(app);
        MapPipeline(app);
        return app;
    }

    /// <summary>Who tries the password. A computer can choose among the IPv6 addresses of its network, so they count as one.</summary>
    internal static string Network(IPAddress address)
    {
        if (address == null) return "";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.AddressFamily == AddressFamily.InterNetworkV6 ? Convert.ToHexString(address.GetAddressBytes(), 0, 8) : address.ToString();
    }

    private static IResult Page(string file) => Files.TryGetValue(file, out var type)
        ? Results.Stream(typeof(WebServer).Assembly.GetManifestResourceStream("web/" + file)!, type)
        : Results.NotFound();

    private static async Task GuardAsync(HttpContext context, RequestDelegate next)
    {
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers.CacheControl = "no-store";

        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method) && !request.Headers.ContainsKey(ServiceClient.RequiredHeader))
        {
            await FailAsync(context, StatusCodes.Status400BadRequest, "Missing header");
            return;
        }

        if (request.Path.StartsWithSegments("/api") && !request.Path.Equals("/api/login", StringComparison.OrdinalIgnoreCase) &&
            !context.RequestServices.GetRequiredService<Sessions>().IsOpen(request.Cookies[Sessions.Cookie]))
        {
            await FailAsync(context, StatusCodes.Status401Unauthorized, "Enter the password");
            return;
        }

        try
        {
            await next(context);
        }
        // The message is for the user: a query with a mistake, a file without columns...
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException && !context.Response.HasStarted)
        {
            await FailAsync(context, StatusCodes.Status400BadRequest, ex.Message);
        }
    }

    private static Task FailAsync(HttpContext context, int status, string error)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { error });
    }

    private static void MapSession(WebApplication app)
    {
        app.MapPost("/api/login", (LoginRequest login, HttpContext context, SettingsService settings, Sessions sessions) =>
        {
            if (!PasswordHash.Verify(login.Password, settings.Current.Web.PasswordHash))
                return Results.Json(new { error = "That is not the password" }, statusCode: StatusCodes.Status401Unauthorized);
            context.Response.Cookies.Append(Sessions.Cookie, sessions.Open(),
                new CookieOptions { HttpOnly = true, Secure = context.Request.IsHttps, SameSite = SameSiteMode.Strict, Path = "/" });
            return Results.Ok();
        }).RequireRateLimiting("login");

        app.MapPost("/api/logout", (HttpContext context, Sessions sessions) =>
        {
            sessions.Close(context.Request.Cookies[Sessions.Cookie]);
            context.Response.Cookies.Delete(Sessions.Cookie);
        });

        app.MapGet("/api/status", (Reception reception, SettingsService settings, DatabaseService database) =>
        {
            var pipeline = reception.Pipeline ?? settings.Current.CurrentPipeline();
            var input = pipeline.Nodes.FirstOrDefault(n => n.Kind == NodeKind.Input)?.Input ?? new InputOptions();
            return new ServiceStatus(reception.IsListening, reception.Problem, reception.Received, database.GetTotalMessageCount(), database.GetSizeOnDisk(), database.RulesVersion,
                input.TcpPort, input.UdpPort, input.LocalOnly, typeof(WebServer).Assembly.GetName().Version?.ToString(3), PipelineRunner.Describe(pipeline));
        });

        app.MapGet("/api/fields", () => new
        {
            fields = RuleField.All,
            severities = Names<SyslogSeverity>(),
            facilities = Names<SyslogFacility>()
        });
    }

    /// <summary>The values in order, with Unknown at the end.</summary>
    private static IEnumerable<object> Names<T>() where T : struct, Enum => Enum.GetValues<T>()
        .Select(v => (Value: Convert.ToInt32(v), Name: v.ToString())).OrderBy(v => v.Value < 0 ? int.MaxValue : v.Value)
        .Select(v => new { value = v.Value, name = v.Name });

    private static void MapTraces(WebApplication app)
    {
        app.MapGet("/api/traces", (HttpRequest request, DatabaseService database) =>
        {
            var limit = (int)Math.Clamp(Number(request, "limit") ?? 200, 1, MaxPage);
            return Find(database, Filter(request), limit, request.HttpContext.RequestAborted).Select(TraceDto.From);
        });

        app.MapGet("/api/export", (HttpRequest request, DatabaseService database) =>
        {
            var (format, extension, type) = request.Query["format"].ToString() switch
            {
                "json" => (ExportFormat.JsonLines, "jsonl", "application/x-ndjson"),
                "text" => (ExportFormat.Text, "log", "text/plain"),
                _ => (ExportFormat.Csv, "csv", "text/csv")
            };
            var traces = Find(database, Filter(request), MaxExport, request.HttpContext.RequestAborted);
            var path = TemporaryFile();
            ExportService.Export(traces, path, format);
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
            return Results.Stream(file, type, $"syslog_export_{DateTime.Now:yyyyMMdd_HHmmss}.{extension}");
        });

        app.MapPost("/api/import", async (HttpContext context, DatabaseService database, Reception reception, string name, bool again = false) =>
        {
            var source = Path.GetFileName(name ?? "").Trim();
            if (source.Length is 0 or > 200) throw new InvalidDataException("The file needs a name");
            if (!again && database.HasImport(source)) return Results.Conflict(new { error = $"{source} was already imported" });

            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = MaxImport;
            var path = TemporaryFile();
            try
            {
                await using (var file = File.Create(path)) await context.Request.Body.CopyToAsync(file, context.RequestAborted);
                var result = await Task.Run(() => new CsvImporter(database).Import(path, source, context.RequestAborted));
                reception.Refill(); // The live tabs show them too, as the application does
                return Results.Ok(new { message = result.ToString(), result.Traces, result.WithoutDate });
            }
            finally
            {
                File.Delete(path);
            }
        });

        app.MapDelete("/api/imported", (DatabaseService database, Reception reception) =>
        {
            var deleted = database.DeleteImported();
            reception.Refill();
            return deleted;
        });

        app.MapPost("/api/query", (QueryRequest query, HttpContext context, DatabaseService database) =>
        {
            var result = database.ExecuteQuery(query.Sql, query.Limit <= 0 ? MaxPage : Math.Min(query.Limit, MaxRows), context.RequestAborted, TimeSpan.FromSeconds(30));
            return new
            {
                columns = result.Columns,
                rows = result.Rows.Select(r => r.Select(v => query.Typed ? Typed(v) : v is DBNull ? "" : Convert.ToString(v, CultureInfo.InvariantCulture))),
                truncated = result.Truncated
            };
        });
    }

    /// <summary>The value as JSON can write it.</summary>
    private static object Typed(object value) => value switch
    {
        DBNull => null,
        double number when !double.IsFinite(number) => number.ToString(CultureInfo.InvariantCulture),
        _ => value
    };

    private static void MapRules(WebApplication app)
    {
        app.MapGet("/api/rules", (DatabaseService database) => database.GetAllColorRules().Select(RuleDto.From));

        app.MapPost("/api/rules", (RuleDto edited, DatabaseService database) =>
        {
            var (rule, problem) = edited.ToRule();
            if (problem != null) throw new InvalidDataException(problem);
            var rules = database.GetAllColorRules();
            var stored = rules.Find(r => r.Id == rule.Id);
            if (stored == null) rule.Id = 0; // New, or deleted from another page meanwhile
            rule.Priority = stored?.Priority ?? (rules.Count == 0 ? 0 : rules.Max(r => r.Priority) + 1);
            database.SaveColorRule(rule);
            return RuleDto.From(rule);
        });

        app.MapPost("/api/rules/order", (int[] ids, DatabaseService database) => database.SaveColorRuleOrder(ids));

        app.MapDelete("/api/rules/{id:int}", (int id, DatabaseService database) => database.DeleteColorRule(id));
    }

    /// <summary>
    /// How long the traces stay. Who has the password can shorten it, so every change is written in the Windows event
    /// log, and the folder of the archives is only chosen when installing: the page cannot make the service write anywhere.
    /// </summary>
    private static void MapStorage(WebApplication app)
    {
        app.MapGet("/api/storage", (SettingsService settings, RetentionService retention) => retention.GetStatus(settings.Current.LocalStorage));

        // The limits are those of the Store in DB box of the local database, in the pipeline
        app.MapPost("/api/storage", (StorageSettings sent, HttpContext context, SettingsService settings, RetentionService retention, ILogger<RetentionService> logger) =>
        {
            var changed = sent.Sanitized();
            StorageSettings before;
            lock (settings)
            {
                if (settings.Current.CurrentPipeline().LocalDatabase?.Database is not { } local)
                    return Results.Json(new { error = "The pipeline of the service has no Store in DB box for its local database" }, statusCode: StatusCodes.Status409Conflict);
                before = local.Storage;
                changed.ArchiveFolder = before.ArchiveFolder;
                local.Storage = changed;
                settings.Apply();
            }

            logger.LogWarning("{Address} changed how long the traces stay. Before: {Before}. Now: {Now}", context.Connection.RemoteIpAddress, before, changed);
            return Results.Ok(retention.GetStatus(changed));
        });

        app.MapPost("/api/storage/clean", (HttpContext context, RetentionService retention, ILogger<RetentionService> logger) =>
        {
            logger.LogInformation("{Address} asked to clean the old traces now", context.Connection.RemoteIpAddress);
            retention.Ask();
        });
    }

    /// <param name="Passwords">The passwords of the database boxes, by their id: they never travel inside the pipeline.</param>
    private sealed record PipelineChange(Pipeline Pipeline, bool Simple, Dictionary<string, string> Passwords);

    /// <summary>
    /// The way of the traces. Who has the password can change it, so each change is written in the Windows event log,
    /// and its files can only go inside the Files folder of the service.
    /// </summary>
    private static void MapPipeline(WebApplication app)
    {
        static PipelineState State(SettingsService settings, Reception reception) =>
            new(settings.Current.CurrentPipeline().WithoutSecrets(), false, reception.Counts, reception.Problem, Reception.FilesFolder);

        app.MapGet("/api/pipeline", (SettingsService settings, Reception reception) => State(settings, reception));

        app.MapPost("/api/pipeline", (PipelineChange change, HttpContext context, SettingsService settings, Reception reception, ILogger<Reception> logger) =>
        {
            var pipeline = (change.Simple ? Pipeline.Simple() : change.Pipeline ?? new Pipeline()).Sanitized();
            pipeline.Mode = PipelineMode.Live;
            foreach (var (id, password) in change.Passwords ?? [])
                if (pipeline.Find(id)?.Database is { } db) (db.Password, db.HasPassword) = (password ?? "", !string.IsNullOrEmpty(password));
            if (pipeline.Check(true) is { Count: > 0 } problems) return Results.Json(new { error = string.Join("\n", problems) }, statusCode: StatusCodes.Status400BadRequest);
            lock (settings)
            {
                // The page cannot make the service write anywhere: the archives of the local database stay where the installer put them, and the others next to their files
                var archives = settings.Current.CurrentPipeline().LocalDatabase?.Database.Storage?.ArchiveFolder ?? "";
                foreach (var storage in pipeline.Nodes.Where(n => n.Kind == NodeKind.StoreInDb).Select(n => n.Database.Storage).Where(s => s != null))
                    storage.ArchiveFolder = "";
                if (pipeline.LocalDatabase?.Database.Storage is { } local) local.ArchiveFolder = archives;
                pipeline.KeepPasswordsOf(settings.Current.CurrentPipeline()); // Those that were not sent again
                settings.Current.Pipeline = pipeline;
                settings.Apply();
            }

            logger.LogWarning("{Address} changed the pipeline. Now: {Ports}; {Boxes}", context.Connection.RemoteIpAddress,
                PipelineRunner.Describe(pipeline), string.Join(", ", pipeline.Nodes.Select(n => $"{n.Title} ({n.Kind}{(n.Database is { } d ? ", " + d.Kind : "")})")));
            return Results.Ok(State(settings, reception));
        });

        app.MapGet("/api/tabs", (Reception reception) => reception.Tabs.Select(t => new TabInfo(t.NodeId, t.Title, t.Last, t.Epoch)));

        app.MapGet("/api/tabs/{id}", (string id, HttpRequest request, Reception reception, DatabaseService database) =>
        {
            if (reception.Tabs.FirstOrDefault(t => t.NodeId == id) is not { } tab) return Results.NotFound();
            var traces = tab.ReadAfter(Number(request, "after") ?? 0, (int)Math.Clamp(Number(request, "max") ?? 1_000, 1, 20_000), out var last);
            RulePainter.Paint(database.GetAllColorRules(), traces);
            return Results.Ok(new TabTraces(last, traces.Select(TraceDto.From).ToArray()));
        });
    }

    private static List<SyslogMessage> Find(DatabaseService database, TraceFilter filter, int limit, CancellationToken cancellationToken)
    {
        var traces = DatabaseService.ToMessages(database.ExecuteQuery(filter.ToSql(limit), limit, cancellationToken));
        RulePainter.Paint(database.GetAllColorRules(), traces);
        return traces;
    }

    private static TraceFilter Filter(HttpRequest request) => new()
    {
        Hosts = Lines(request, "host"),
        Apps = Lines(request, "app"),
        Messages = Lines(request, "message"),
        HiddenSeverities = Numbers(request, "hidden"),
        Facilities = Numbers(request, "facility"),
        FromUtc = Date(request, "from"),
        ToUtc = Date(request, "to"),
        AfterId = Number(request, "after"),
        BeforeId = Number(request, "before")
    };

    private static string[] Lines(HttpRequest request, string name) =>
        request.Query[name].ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(50).ToArray();

    private static int[] Numbers(HttpRequest request, string name) =>
        request.Query[name].ToString().Split(',').Select(t => int.TryParse(t, out var n) ? n : (int?)null).OfType<int>().ToArray();

    private static long? Number(HttpRequest request, string name) => long.TryParse(request.Query[name], out var number) ? number : null;

    private static DateTime? Date(HttpRequest request, string name) => DateTime.TryParse(request.Query[name], CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ? date : null;

    private static string TemporaryFile() => AppPaths.File($"temp_{Guid.NewGuid():N}");
}
