#nullable disable
using System.Text.Json;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogHmiTests.Services;

public class SettingsServiceTests
{
    private readonly string _path = TestEnvironment.NewPath(".json");

    [Fact]
    public void SettingsSurviveARestart()
    {
        var settings = new SettingsService(_path);
        settings.Current.Columns["Messages"] = [new ColumnSettings { Name = "Facility", Visible = false, Width = 90, DisplayIndex = 2 }];
        settings.Current.Filter.Facilities = [16, 4];
        settings.Save();

        var again = new SettingsService(_path).Current;

        var column = Assert.Single(again.Columns["Messages"]);
        Assert.Equal(("Facility", false, 90d, 2), (column.Name, column.Visible, column.Width, column.DisplayIndex));
        Assert.Equal([16, 4], again.Filter.Facilities);
    }

    [Fact]
    public void DamagedFileIsKeptAsideAndDefaultsAreUsed()
    {
        File.WriteAllText(_path, "{ nope");
        Assert.Equal(514, new SettingsService(_path).Current.Udp());
        Assert.True(File.Exists(_path + ".bad"));
    }

    [Fact]
    public void ImpossibleValuesAreCorrected()
    {
        File.WriteAllText(_path, """{"TcpPort":99999,"MaxVisibleMessages":-1,"Storage":{"KeepDays":-5,"ArchiveFolder":null},"Ai":null,"Filter":null,"Columns":null,"Window":null}""");
        var s = new SettingsService(_path).Current;
        Assert.Equal((601, 1000, 0), (s.Tcp(), s.CurrentPipeline().Find("messages").Tab.Keep, s.Limits().KeepDays)); // Old settings go to the pipeline
        Assert.Null(s.TcpPort);
        Assert.NotNull(s.Ai);
        Assert.NotNull(s.Filter.Facilities);
    }

    [Fact]
    public void SecretsAreStoredEncrypted()
    {
        var stored = SettingsService.Protect("sample-value");
        Assert.DoesNotContain("sample-value", stored);
        Assert.Equal("sample-value", SettingsService.Unprotect(stored));
        Assert.Equal("", SettingsService.Unprotect("damaged"));
        Assert.Equal("", SettingsService.Protect(""));
    }
}

public class ExportServiceTests : DatabaseTest
{
    private static string Export(ExportFormat format, params SyslogMessage[] messages)
    {
        var path = TestEnvironment.NewPath(".txt");
        ExportService.Export(messages, path, format);
        return File.ReadAllText(path);
    }

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("two\nlines", "\"two\nlines\"")]
    [InlineData("plain", "plain")]
    public void CsvFieldsAreQuotedAndFormulasDisarmed(string text, string expected) => Assert.Equal(expected, ExportService.Field(text, ","));

    [Fact]
    public void NumbersAreWrittenAsTheyAre()
    {
        Assert.Equal("-1", ExportService.Field(-1L, ","));
        Assert.Equal("", ExportService.Field(DBNull.Value, ","));
    }

    [Fact]
    public void EveryFormatHasTheTraces()
    {
        Assert.Equal(3, Export(ExportFormat.Csv, Trace("a"), Trace("b")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal("ñandú", JsonDocument.Parse(Export(ExportFormat.JsonLines, Trace("ñandú"))).RootElement.GetProperty("Message").GetString());
        Assert.Equal("<14>a", Export(ExportFormat.Text, Trace("a")).Trim());
        Assert.StartsWith("Id", Export(ExportFormat.CsvExcel, Trace("a")));
    }

    [Fact]
    public void FailedExportKeepsThePreviousFile()
    {
        var path = TestEnvironment.NewPath(".csv");
        File.WriteAllText(path, "good");
        IEnumerable<SyslogMessage> Broken() { yield return Trace(); throw new InvalidDataException(); }

        Assert.Throws<InvalidDataException>(() => ExportService.Export(Broken(), path, ExportFormat.Csv));

        Assert.Equal("good", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".tmp"));
    }
}

public class SyslogQueueManagerTests : DatabaseTest
{
    [Fact]
    public void StopWritesEverythingThatIsWaiting()
    {
        var queue = new SyslogQueueManager(Database);
        queue.Start();
        for (var i = 0; i < 25_000; i++) queue.EnqueueMessage(Trace(i.ToString()));

        Assert.True(queue.Stop());

        Assert.Equal(25_000, Database.GetTotalMessageCount());
        Assert.Equal(25_000, queue.SavedCount);
        Assert.Equal("24999", queue.DequeueUiBatch()[0].Message); // Newest first
    }

    [Fact]
    public async Task FailedWriteIsTriedAgain()
    {
        var fail = true;
        var saved = new List<SyslogMessage>();
        var queue = new SyslogQueueManager(batch => { if (fail) throw new IOException("disk full"); saved.AddRange(batch); }) { RetryDelay = TimeSpan.FromMilliseconds(10) };
        queue.Start();
        queue.EnqueueMessage(Trace());
        await Wait.Until(() => queue.LastError == "disk full", "the error is told");
        fail = false;
        await Wait.Until(() => queue.SavedCount == 1, "the trace is saved");

        Assert.Null(queue.LastError);
        Assert.True(queue.Stop());
        Assert.Single(saved);
    }

    [Fact]
    public void WhatDoesNotFitIsCounted()
    {
        var queue = new SyslogQueueManager(_ => { }, 2);
        for (var i = 0; i < 5; i++) queue.EnqueueMessage(Trace());
        queue.EnqueueMessage(null);
        Assert.Equal(3, queue.DroppedCount);
        queue.ClearUiQueue();
        Assert.Empty(queue.DequeueUiBatch());
    }
}
