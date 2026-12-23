#nullable disable
using System.Linq;
using System.Runtime.CompilerServices;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogHmiTests;

/// <summary>Keeps the tests away from the real data of the user.</summary>
internal static class TestEnvironment
{
    /// <summary>A port free in TCP and in UDP: Windows keeps about a thousand that are only free in one of them.</summary>
    public static int FreePort()
    {
        while (true)
        {
            using var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            tcp.Start();
            var port = ((System.Net.IPEndPoint)tcp.LocalEndpoint).Port;
            try
            {
                using var udp = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, port));
                return port;
            }
            catch (System.Net.Sockets.SocketException)
            {
                // Another one
            }
        }
    }

    public static readonly string Folder = Path.Combine(Path.GetTempPath(), "DilanSyslogHmiTests", Guid.NewGuid().ToString("N"));

    [ModuleInitializer]
    internal static void Initialize()
    {
        Directory.CreateDirectory(Folder);
        Environment.SetEnvironmentVariable("DILAN_SYSLOG_DATA", Folder);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(Folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        };
    }

    public static string NewPath(string extension) => Path.Combine(Folder, Guid.NewGuid().ToString("N") + extension);
}

/// <summary>Base of the tests that need a database of their own.</summary>
public abstract class DatabaseTest : IDisposable
{
    protected DatabaseService Database { get; } = new(TestEnvironment.NewPath(".db"));

    public virtual void Dispose()
    {
        Database.Dispose();
        GC.SuppressFinalize(this);
    }

    protected static SyslogMessage Trace(string text = "hello", SyslogSeverity severity = SyslogSeverity.Info, string host = "web1",
        string app = "nginx", SyslogFacility facility = SyslogFacility.User, DateTime? received = null) => new()
    {
        Message = text, FullMessage = "<14>" + text, Severity = severity, Hostname = host, AppName = app, Facility = facility,
        Timestamp = received ?? DateTime.UtcNow, ReceivedTime = received ?? DateTime.UtcNow
    };
}

/// <summary>Answers the questions of the application without showing anything.</summary>
internal sealed class FakeDialogs : IDialogService
{
    public (string, ExportFormat)? Export { get; set; }
    public string Folder { get; set; }
    public string Import { get; set; }
    public bool Answer { get; set; }
    public List<string> Questions { get; } = [];

    public (string Path, ExportFormat Format)? AskExportFile(string filter) => Export;
    public string AskImportFile() => Import;
    public string AskFolder(string title) => Folder;

    /// <summary>The file to open, or where to save one.</summary>
    public string File { get; set; }

    public string AskOpenFile(string title, string filter) => File;
    public string AskSaveFile(string title, string filter, string name) => File;

    public bool Confirm(string title, string question)
    {
        Questions.Add(question);
        return Answer;
    }
}

/// <summary>
/// Runs what follows one piece at a time, as the thread of the window does. Without it, a view model goes on in
/// several threads at once: a test sees the text of a command that has not ended, and the next one is ignored.
/// </summary>
internal sealed class WindowContext : SynchronizationContext, System.Runtime.CompilerServices.INotifyCompletion
{
    private readonly Queue<(SendOrPostCallback Work, object State)> _waiting = [];
    private bool _busy;

    /// <summary>The first line of a test of a view model: await WindowContext.Enter();</summary>
    public static WindowContext Enter() => new();

    public WindowContext GetAwaiter() => this;
    public bool IsCompleted => false;
    public void OnCompleted(Action continuation) => Post(_ => continuation(), null);
    public void GetResult() { }
    public override SynchronizationContext CreateCopy() => this;

    public override void Post(SendOrPostCallback d, object state)
    {
        lock (_waiting)
        {
            _waiting.Enqueue((d, state));
            if (_busy) return;
            _busy = true;
        }

        ThreadPool.UnsafeQueueUserWorkItem(_ => Run(), null);
    }

    private void Run()
    {
        var before = Current;
        SetSynchronizationContext(this);
        try
        {
            while (true)
            {
                (SendOrPostCallback Work, object State) next;
                lock (_waiting)
                {
                    if (!_waiting.TryDequeue(out next))
                    {
                        _busy = false;
                        return;
                    }
                }

                next.Work(next.State);
            }
        }
        finally
        {
            SetSynchronizationContext(before);
        }
    }
}

internal static class Wait
{
    public static async Task Until(Func<bool> condition, string what)
    {
        // Long: the computers of GitHub can be very slow. Only what fails waits for it all
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (condition()) return;
            await Task.Delay(20);
        }

        Assert.Fail("It did not happen: " + what);
    }
}

/// <summary>The ports and limits of the settings, which live in the live pipeline.</summary>
internal static class TestSettings
{
    /// <summary>The live pipeline to start with, on these ports, with the limits it had.</summary>
    public static void Ports(this AppSettings s, int tcp, int udp, bool localOnly = true) =>
        s.Pipeline = Pipeline.Simple(tcp, udp, localOnly, s.Pipeline?.LocalDatabase?.Database.Storage);

    public static InputOptions In(this AppSettings s) => s.CurrentPipeline().Nodes.First(n => n.Kind == NodeKind.Input).Input;
    public static int Tcp(this AppSettings s) => s.In().TcpPort;
    public static int Udp(this AppSettings s) => s.In().UdpPort;

    /// <summary>The limits of the local database.</summary>
    public static StorageSettings Limits(this AppSettings s) => s.CurrentPipeline().LocalDatabase.Database.Storage;

    public static void SetLimits(this AppSettings s, StorageSettings limits) => s.CurrentPipeline().LocalDatabase.Database.Storage = limits;
}
