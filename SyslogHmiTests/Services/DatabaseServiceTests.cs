#nullable disable
using Microsoft.Data.Sqlite;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogHmiTests.Services;

public class DatabaseServiceTests : DatabaseTest
{
    /// <summary>The writes reach the database file without a write of the reception doing it.</summary>
    [Fact]
    public async Task TheLogOfTheWritesIsCopiedApart()
    {
        var path = TestEnvironment.NewPath(".db");
        using var database = new DatabaseService(path);
        var empty = new FileInfo(path).Length;
        database.SaveMessagesBulk(Enumerable.Range(0, 5_000).Select(i => Trace("trace " + i)));
        Assert.True(new FileInfo(path + "-wal").Length > 256 * 1024, "the traces are in the log first");
        await Wait.Until(() => new FileInfo(path).Length > empty + 256 * 1024, "the traces are copied to the file");
        Assert.Equal(5_000, database.GetTotalMessageCount());
    }

    [Fact]
    public void SavedTracesComeBackNewestFirstAndInUtc()
    {
        var when = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var first = Trace("one", received: when);
        Database.SaveMessagesBulk([first, Trace("two")]);

        var stored = Database.GetLastMessages(10);

        Assert.Equal(["two", "one"], stored.Select(m => m.Message));
        Assert.Equal(when, stored[1].ReceivedTime);
        Assert.Equal(DateTimeKind.Utc, stored[1].ReceivedTime.Kind);
        Assert.Equal(first.Id, stored[1].Id);
        Assert.Equal(2, Database.GetTotalMessageCount());
        Assert.True(Database.GetSizeOnDisk() > 0);
    }

    [Theory]
    [InlineData("DELETE FROM SyslogMessages")]
    [InlineData("SELECT 1; DELETE FROM SyslogMessages")]
    [InlineData("WITH x AS (SELECT 1) DELETE FROM SyslogMessages")]
    [InlineData("ATTACH DATABASE 'other.db' AS other")]
    [InlineData("PRAGMA writable_schema=1")]
    [InlineData("/* SELECT */ DROP TABLE SyslogMessages")]
    [InlineData("SELECT nothing FROM nowhere")]
    [InlineData("")]
    public void QueriesThatAreNotOneValidSelectAreRejected(string sql)
    {
        Database.SaveMessagesBulk([Trace()]);

        Assert.Throws<InvalidOperationException>(() => Database.ExecuteQuery(sql, 10));
        Assert.Equal(1, Database.GetTotalMessageCount());
    }

    [Fact]
    public void AggregatesReturnTheirRowsAndAreNotTraces()
    {
        Database.SaveMessagesBulk([Trace(host: "a"), Trace(host: "a"), Trace(host: "b")]);

        var result = Database.ExecuteQuery("SELECT Hostname, COUNT(*) AS N FROM SyslogMessages GROUP BY Hostname ORDER BY N DESC;", 10);

        Assert.Equal(["Hostname", "N"], result.Columns);
        Assert.Equal(["a", 2L], result.Rows[0]);
        Assert.Null(DatabaseService.ToMessages(result));
    }

    [Fact]
    public void CompleteRowsBecomeTraces()
    {
        Database.SaveMessagesBulk([Trace("x", SyslogSeverity.Error, facility: SyslogFacility.Local0)]);

        var trace = Assert.Single(DatabaseService.ToMessages(Database.ExecuteQuery("SELECT * FROM SyslogMessages", 10)));

        Assert.Equal(("x", SyslogSeverity.Error, SyslogFacility.Local0), (trace.Message, trace.Severity, trace.Facility));
    }

    [Fact]
    public void ResultsAreCutAtTheLimit()
    {
        Database.SaveMessagesBulk(Enumerable.Range(0, 5).Select(i => Trace(i.ToString())));

        var result = Database.ExecuteQuery("SELECT * FROM SyslogMessages", 3);

        Assert.Equal(3, result.Rows.Count);
        Assert.True(result.Truncated);
    }

    [Fact]
    public void EndlessQueryIsStoppedByTimeAndByTheUser()
    {
        const string endless = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT COUNT(*) FROM n";

        Assert.Throws<InvalidOperationException>(() => Database.ExecuteQuery(endless, 10, timeout: TimeSpan.FromMilliseconds(200)));
        using var cancel = new CancellationTokenSource(200);
        Assert.ThrowsAny<OperationCanceledException>(() => Database.ExecuteQuery(endless, 10, cancel.Token));
    }

    [Fact]
    public void RulesKeepTheirStyleAndConditions()
    {
        var rule = new ColorRule { Name = "r", Priority = 3, Format = new ColorFormat("#111111", "#222222", true, true) };
        rule.Conditions.Add(new ColorCondition { PropertyName = "Severity", ComparisonValue = "3", AlternativeValues = ["2", "1"], CaseSensitive = true });
        Database.SaveColorRule(rule);
        rule.Name = "renamed";
        Database.SaveColorRule(rule);

        var stored = Assert.Single(Database.GetAllColorRules());

        Assert.Equal(("renamed", 3, true, true), (stored.Name, stored.Priority, stored.Format.IsBold, stored.Format.IsItalic));
        var condition = Assert.Single(stored.Conditions);
        Assert.Equal(["2", "1"], condition.AlternativeValues);
        Assert.True(condition.CaseSensitive);

        Database.DeleteColorRule(stored.Id);
        Assert.Empty(Database.GetAllColorRules());
    }

    [Fact]
    public void DatabaseOfVersion100IsUpdatedOnce()
    {
        var path = TestEnvironment.NewPath(".db");
        using (var old = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            old.Open();
            using var command = old.CreateCommand();
            command.CommandText = """
                CREATE TABLE ColorRules (Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL, MatchType TEXT NOT NULL, MatchValue TEXT, BackgroundColor TEXT, ForegroundColor TEXT, IsActive INTEGER DEFAULT 1, Priority INTEGER DEFAULT 0);
                CREATE TABLE ColorRuleConditions (Id INTEGER PRIMARY KEY AUTOINCREMENT, RuleId INTEGER NOT NULL, PropertyName TEXT NOT NULL, ComparisonType INTEGER NOT NULL, ComparisonValue TEXT, CaseSensitive INTEGER DEFAULT 0, AlternativeValues TEXT, FOREIGN KEY(RuleId) REFERENCES ColorRules(Id));
                INSERT INTO ColorRules (Name, MatchType, BackgroundColor, ForegroundColor) VALUES ('old', '', 'Red', 'White');
                INSERT INTO ColorRuleConditions (RuleId, PropertyName, ComparisonType, ComparisonValue, AlternativeValues) VALUES (1, 'Facility', 0, '8', '15|3');
                """;
            command.ExecuteNonQuery();
        }

        for (var opened = 0; opened < 2; opened++)
        {
            using var database = new DatabaseService(path);
            var condition = Assert.Single(Assert.Single(database.GetAllColorRules()).Conditions);
            Assert.Equal("16", condition.ComparisonValue);
            Assert.Equal(["23", "3"], condition.AlternativeValues);
        }
    }

    [Fact]
    public void DeleteAllLeavesNothing()
    {
        Database.SaveMessagesBulk([Trace()]);
        Database.DeleteAllMessages();
        Assert.Equal(0, Database.GetTotalMessageCount());
    }
}
