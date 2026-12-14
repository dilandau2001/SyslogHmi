#nullable disable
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

    public bool Confirm(string title, string question)
    {
        Questions.Add(question);
        return Answer;
    }
}

internal static class Wait
{
    public static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500; i++)
        {
            if (condition()) return;
            await Task.Delay(20);
        }

        Assert.Fail("It did not happen: " + what);
    }
}
