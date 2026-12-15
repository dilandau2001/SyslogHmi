#nullable disable
using Microsoft.Data.SqlClient;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogHmiTests.Services;

/// <summary>
/// The databases a Store in DB box writes to and a Source reads. SQL Server is tried in LocalDB when the computer has
/// it, in a database made for the test and deleted after it.
/// </summary>
public class TraceDatabaseTests : DatabaseTest
{
    private const string LocalDb = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true;Connect Timeout=60";

    private static SyslogMessage At(string text, SyslogSeverity severity, string host, DateTime received) => Trace(text, severity, host, received: received);

    /// <summary>A database of LocalDB for one test, or null if the computer has no LocalDB.</summary>
    private static string NewSqlServer(out Action drop)
    {
        drop = () => { };
        var name = "DilanSyslogTest_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            using var master = new SqlConnection(LocalDb + ";Database=master");
            master.Open();
            using var create = new SqlCommand($"CREATE DATABASE [{name}]", master);
            create.ExecuteNonQuery();
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            return null;
        }

        drop = () =>
        {
            SqlConnection.ClearAllPools();
            using var master = new SqlConnection(LocalDb + ";Database=master");
            master.Open();
            using var command = new SqlCommand($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]", master);
            command.ExecuteNonQuery();
        };
        return LocalDb + $";Database={name}";
    }

    [Fact]
    public void SqlServerStoresReadsAndForgets()
    {
        var connection = NewSqlServer(out var drop);
        if (connection == null) return; // No LocalDB in this computer
        try
        {
            var options = new DatabaseOptions { Kind = DatabaseKind.SqlServer, Connection = connection, Table = "Traces" };
            using var db = TraceDatabase.Open(options, TestEnvironment.Folder);
            Assert.StartsWith("SQL Server (localdb)", db.Place);
            db.Test();
            var now = DateTime.UtcNow;
            db.Write([At("disk 100% full", SyslogSeverity.Error, "web1", now.AddDays(-10)), At("all_good [ok]", SyslogSeverity.Info, "web2", now), At("ñandú €", SyslogSeverity.Debug, "web1", now)]);
            db.Write([]);
            Assert.Equal(3, db.Count());

            Assert.Equal(["disk 100% full"], db.Read(new TraceFilter { Messages = ["100%"] }, 10).Select(m => m.Message));
            Assert.Equal(["all_good [ok]"], db.Read(new TraceFilter { Messages = ["_good [o"] }, 10).Select(m => m.Message));
            Assert.Equal(["ñandú €", "disk 100% full"], db.Read(new TraceFilter { Hosts = ["WEB1"] }, 10).Select(m => m.Message));
            Assert.Equal(["ñandú €"], db.Read(new TraceFilter { HiddenSeverities = [3, 6] }, 10).Select(m => m.Message));
            Assert.Single(db.Read(new TraceFilter(), 1));
            var old = db.Read(new TraceFilter { ToUtc = now.AddDays(-1) }, 10).Single();
            Assert.Equal((SyslogSeverity.Error, "web1"), (old.Severity, old.Hostname));
            Assert.Equal(DateTimeKind.Utc, old.ReceivedTime.Kind);
            Assert.True(Math.Abs((old.ReceivedTime - now.AddDays(-10)).TotalMilliseconds) < 1, $"{old.ReceivedTime:o} {now.AddDays(-10):o}");

            var result = db.ExecuteQuery("SELECT TOP 5 Hostname, COUNT(*) AS N FROM Traces GROUP BY Hostname ORDER BY N DESC", 100);
            Assert.Equal(["Hostname", "N"], result.Columns);
            Assert.Equal("web1", result.Rows[0][0]);
            Assert.Throws<InvalidOperationException>(() => db.ExecuteQuery("DELETE FROM Traces", 10));
            Assert.Throws<InvalidOperationException>(() => db.ExecuteQuery("SELECT * FROM Nothing", 10));
            Assert.Equal(3, db.Count()); // Nothing was changed

            Assert.Equal(1, ((ServerTraceDatabase)db).DeleteOlderThan(now.AddDays(-5)));
            Assert.Equal(2, db.Count());

            // The same table from a Source box, and from a pipeline that stores in it
            var pipeline = new Pipeline { Mode = PipelineMode.Analysis, Nodes = [PipelineNode.Create(NodeKind.Source), PipelineNode.Create(NodeKind.ShowInTab), PipelineNode.Create(NodeKind.StoreInDb)] };
            (pipeline.Nodes[0].Database.Kind, pipeline.Nodes[0].Database.Connection, pipeline.Nodes[0].Database.Table) = (DatabaseKind.SqlServer, connection, "Traces");
            (pipeline.Nodes[2].Database.Kind, pipeline.Nodes[2].Database.Connection, pipeline.Nodes[2].Database.Table) = (DatabaseKind.SqlServer, connection, "Copy");
            pipeline.Links.AddRange([new(pipeline.Nodes[0].Id, pipeline.Nodes[1].Id), new(pipeline.Nodes[0].Id, pipeline.Nodes[2].Id)]);
            Assert.Empty(pipeline.Check());
            using var runner = new PipelineRunner(pipeline, null, n => new TabOutput(n.Id, n.Title, 100), TestEnvironment.Folder);
            Assert.Equal("", runner.RunAnalysis(n => TraceDatabase.Open(n.Database, "").Read(new TraceFilter(), 100), CancellationToken.None));
            Assert.Equal(["ñandú €", "all_good [ok]"], runner.Tabs[0].ReadAfter(0, 10, out _).Select(m => m.Message)); // Newest above
            using var copy = TraceDatabase.Open(pipeline.Nodes[2].Database, "");
            Assert.Equal(2, copy.Count());
        }
        finally
        {
            drop();
        }
    }

    [Fact]
    public void AServerThatIsNotThereIsExplained()
    {
        var options = new DatabaseOptions { Kind = DatabaseKind.SqlServer, Connection = @"Server=tcp:127.0.0.1,1;Connect Timeout=1;Encrypt=false", Password = "x" };
        using var db = TraceDatabase.Open(options, "");
        Assert.StartsWith("Could not connect to SQL Server tcp:127.0.0.1,1", Assert.Throws<InvalidOperationException>(db.Test).Message);
        Assert.Throws<ArgumentException>(() => TraceDatabase.Open(new DatabaseOptions(), ""));

        // Each server, its own SQL
        foreach (var (kind, expected) in new[] { (DatabaseKind.PostgreSql, "SELECT * FROM T WHERE (Message ILIKE @f0 ESCAPE '!') ORDER BY Id DESC LIMIT 7"), (DatabaseKind.MySql, "SELECT * FROM T WHERE (Message LIKE @f0 ESCAPE '!') ORDER BY Id DESC LIMIT 7"), (DatabaseKind.SqlServer, "SELECT TOP (7) * FROM T WHERE (Message LIKE @f0 ESCAPE '!') ORDER BY Id DESC") })
        {
            var server = new ServerTraceDatabase(new DatabaseOptions { Kind = kind, Connection = "Server=x;Database=y", Table = "T" });
            using var command = new SqlCommand();
            Assert.Equal(expected, server.Select(new TraceFilter { Messages = ["50%_!"] }, 7, command));
            Assert.Equal("%50!%!_!!%", command.Parameters[0].Value);
        }
    }

    [Fact]
    public async Task ASqliteFileWithItsOwnLimits()
    {
        var path = TestEnvironment.NewPath(".db");
        var options = new DatabaseOptions { Kind = DatabaseKind.Sqlite, Path = path, Storage = new StorageSettings { KeepDays = 2, Archive = false, CleanHour = DateTime.Now.Hour } };
        using (var before = new DatabaseService(path)) before.SaveMessagesBulk([At("old", SyslogSeverity.Info, "h", DateTime.UtcNow.AddDays(-30))]);
        var sink = new DatabaseSink("Copy", options, TestEnvironment.Folder);
        sink.Start();
        sink.Add(At("new", SyslogSeverity.Info, "h", DateTime.UtcNow));
        using var db = new DatabaseService(path);
        await Wait.Until(() => sink.Waiting == 0 && db.GetLastMessages(5).Select(m => m.Message).SequenceEqual(["new"]), "it is written and the old one leaves");
        sink.Dispose();
        Assert.Null(sink.Problem);
        Assert.Equal("SQLite", TraceDatabase.Open(new DatabaseOptions { Kind = DatabaseKind.Sqlite, Path = "rel.db" }, TestEnvironment.Folder).Dialect);
    }
}
