#nullable disable
using System.Text;
using Microsoft.Data.Sqlite;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogHmiTests.Services;

public class CsvImportTests : DatabaseTest
{
    private ImportResult Import(string text, string name = "file.csv", Encoding encoding = null)
    {
        var path = TestEnvironment.NewPath(".csv");
        File.WriteAllText(path, text, encoding ?? new UTF8Encoding(false));
        return new CsvImporter(Database).Import(path, name);
    }

    private SyslogMessage ImportOne(string text, Encoding encoding = null)
    {
        Assert.Equal(1, Import(text, encoding: encoding).Traces);
        return Database.GetLastMessages(1)[0];
    }

    [Theory]
    [InlineData(ExportFormat.Csv)]
    [InlineData(ExportFormat.CsvExcel)]
    public void WhatIsExportedComesBackTheSame(ExportFormat format)
    {
        var date = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var original = Trace("=1+1, \"quoted\"; ñ\nsecond line", SyslogSeverity.Error, "web,1", "ng;inx", SyslogFacility.Local3, date);
        (original.ProcessId, original.MessageId) = (42, "ID7");
        var path = TestEnvironment.NewPath(".csv");
        ExportService.Export([original], path, format);

        Assert.Equal(new ImportResult(1, 0), new CsvImporter(Database).Import(path, "other.csv"));

        var back = Database.GetLastMessages(1)[0];
        Assert.Equal((original.Message, original.FullMessage, original.Hostname, original.AppName), (back.Message, back.FullMessage, back.Hostname, back.AppName));
        Assert.Equal((42, "ID7", SyslogSeverity.Error, SyslogFacility.Local3), (back.ProcessId, back.MessageId, back.Severity, back.Facility));
        Assert.Equal((date, "other.csv"), (back.Timestamp, back.Source));
        Assert.True(DateTime.UtcNow - back.ReceivedTime < TimeSpan.FromMinutes(1)); // It arrived now: the retention must not remove it
    }

    [Fact]
    public void FilesOfOtherProgramsAreUnderstood()
    {
        var kiwi = ImportOne("Date\tTime\tPriority\tHostname\tMessage\n2026-03-04\t05:06:07\tLocal7.Warning\t10.0.0.1\tlink down");
        Assert.Equal((SyslogSeverity.Warning, SyslogFacility.Local7, "10.0.0.1", "link down"), (kiwi.Severity, kiwi.Facility, kiwi.Hostname, kiwi.Message));
        Assert.Equal(new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Local).ToUniversalTime(), kiwi.Timestamp);

        var excel = ImportOne("sep=;\r\n@timestamp;Level;Computer;Program;msg\r\n2026-03-04T05:06:07+02:00;err;pc1;\"app\";\"a; b\"\r\n");
        Assert.Equal((SyslogSeverity.Error, "pc1", "app", "a; b"), (excel.Severity, excel.Hostname, excel.AppName, excel.Message));
        Assert.Equal(new DateTime(2026, 3, 4, 3, 6, 7, DateTimeKind.Utc), excel.Timestamp);

        var ansi = ImportOne("Fecha,Equipo,Mensaje\n1772600767,servidor,conexión perdida", Encoding.Latin1);
        Assert.Equal(("conexión perdida", SyslogSeverity.Unknown, 2026), (ansi.Message, ansi.Severity, ansi.Timestamp.Year));

        var raw = ImportOne("raw\n<34>Oct 11 22:14:15 mymachine su: failed");
        Assert.Equal(("mymachine", SyslogSeverity.Critical, SyslogFacility.Auth), (raw.Hostname, raw.Severity, raw.Facility));
    }

    [Fact]
    public void DatesThatCannotBeReadAreTold()
    {
        var result = Import("timestamp,message\nyesterday,a\n2026-01-01 10:00:00,b\n,\n\n2026-01-01 10:00:00,c,extra");
        Assert.Equal(new ImportResult(3, 1), result);
        Assert.Contains("1 had no date", result.ToString());
    }

    [Fact]
    public void FileWithoutMessagesIsExplained()
    {
        Assert.Contains("It has: one, two", Assert.Throws<InvalidDataException>(() => Import("one,two\n1,2")).Message);
        Assert.Contains("empty", Assert.Throws<InvalidDataException>(() => Import("")).Message);
        Assert.Equal(0, Database.GetTotalMessageCount());
    }

    [Fact]
    public void FailedImportLeavesNothing()
    {
        Database.SaveMessagesBulk([Trace("received")]);
        Import("message\nfirst import", "same.csv");
        var text = new StringBuilder("message\n");
        for (var i = 0; i < 10_001; i++) text.Append("line ").Append(i).Append('\n');
        text.Append('"').Append('x', CsvReader.MaxField + 1).Append("\n\n");

        Assert.Throws<InvalidDataException>(() => Import(text.ToString(), "same.csv"));

        Assert.Equal(["first import", "received"], Database.GetLastMessages(10).Select(m => m.Message));
    }

    [Fact]
    public void ImportedTracesAreDeletedApart()
    {
        Database.SaveMessagesBulk([Trace("received")]);
        Import("message\na\nb", "x.csv");
        Assert.True(Database.HasImport("x.csv"));
        Assert.False(Database.HasImport("y.csv"));
        Assert.Equal(2, Database.DeleteImported());
        Assert.Equal("received", Assert.Single(Database.GetLastMessages(10)).Message);
    }

    /// <summary>The database as version 1.0.1 left it before the imports, and as 1.0.0 did.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void OlderDatabasesGetTheNewColumn(int version)
    {
        var path = TestEnvironment.NewPath(".db");
        using (var old = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            old.Open();
            using var command = old.CreateCommand();
            command.CommandText = $"""
                CREATE TABLE SyslogMessages (Id INTEGER PRIMARY KEY AUTOINCREMENT, Timestamp TEXT NOT NULL, Hostname TEXT, AppName TEXT, ProcessId INTEGER, MessageId TEXT,
                  Severity INTEGER, Facility INTEGER, SeverityName TEXT, FacilityName TEXT, Message TEXT, FullMessage TEXT, ReceivedTime TEXT NOT NULL);
                INSERT INTO SyslogMessages VALUES (1, '2026-01-01T00:00:00Z', 'h', 'a', 1, '', 3, 1, 'Error', 'User', 'kept', 'kept', '2026-01-01T00:00:00Z');
                PRAGMA user_version = {version};
                """;
            command.ExecuteNonQuery();
        }

        using var database = new DatabaseService(path);
        database.SaveMessagesBulk([new SyslogMessage { Message = "new", Source = "s.csv" }]);
        Assert.Equal([("new", "s.csv"), ("kept", "")], database.GetLastMessages(5).Select(m => (m.Message, m.Source)));
        using var again = new DatabaseService(path);
        Assert.Equal(2, again.GetTotalMessageCount());
    }
}
