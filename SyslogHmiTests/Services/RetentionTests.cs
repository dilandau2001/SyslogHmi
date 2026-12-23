#nullable disable
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogHmiTests.Services;

public class RetentionTests : DatabaseTest
{
    private readonly StorageSettings _settings = new() { KeepDays = 30, ArchiveFolder = TestEnvironment.NewPath("") };
    private readonly RetentionService _retention;
    private DateTime _now = DateTime.Today.AddHours(12).ToUniversalTime();

    public RetentionTests() => _retention = New();

    private RetentionService New() => new(Database, () => _now);

    /// <summary>A moment some days ago, at noon of this computer.</summary>
    private DateTime Ago(int days, int minutes = 0) => DateTime.Today.AddDays(-days).AddHours(12).AddMinutes(minutes).ToUniversalTime();

    private string[] Archives() => Directory.Exists(_settings.ArchiveFolder) ? Directory.GetFiles(_settings.ArchiveFolder).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray() : [];
    private string[] Stored() => Database.GetLastMessages(1_000).Select(m => m.Message).Order().ToArray();
    private static string NameOf(int days, string extension = ".csv.gz") => $"syslog_{DateTime.Today.AddDays(-days):yyyy-MM-dd}{extension}";
    private static string Big(int i) => $"{i} {new string((char)('a' + i % 26), 900)}";

    [Fact]
    public void EachOldDayGoesToItsFileAndCanComeBack()
    {
        Database.SaveMessagesBulk([Trace("=1+1", received: Ago(40)), Trace("a, \"b\"\nc", received: Ago(40, 5)), Trace("later", received: Ago(39)), Trace("30 days", received: Ago(30)), Trace("new")]);

        var report = _retention.Run(_settings);

        Assert.Equal((3, 2, 0, ""), (report.Removed, report.Archives, report.Deleted, report.Problem));
        Assert.Equal(["30 days", "new"], Stored());
        Assert.Equal([NameOf(40), NameOf(39)], Archives());
        Assert.Equal(2, Database.GetTotalMessageCount());

        using var other = new DatabaseService(TestEnvironment.NewPath(".db"));
        Assert.Equal(2, new CsvImporter(other).Import(Path.Combine(_settings.ArchiveFolder, NameOf(40)), "back").Traces);
        Assert.Equal(["=1+1", "a, \"b\"\nc"], other.GetLastMessages(5).Select(m => m.Message).Order());
        Assert.Equal(Ago(40), other.GetLastMessages(5).Min(m => m.Timestamp));

        // Nothing is repeated, and a day that already has a file gets another one
        Assert.Equal(0, _retention.Run(_settings).Removed);
        Database.SaveMessagesBulk([Trace("late", received: Ago(40))]);
        _settings.Compression = ArchiveCompression.None;
        _retention.Run(_settings);
        Assert.Contains(NameOf(40, "_2.csv"), Archives());
        Assert.Contains("late", File.ReadAllText(Path.Combine(_settings.ArchiveFolder, NameOf(40, "_2.csv"))));
    }

    [Fact]
    public void WithoutArchiveOrWithoutLimits()
    {
        Database.SaveMessagesBulk([Trace("old", received: Ago(40)), Trace("new")]);
        Assert.Equal(0, _retention.Run(new StorageSettings()).Removed);
        _settings.Archive = false;
        Assert.Equal((1, 0), (_retention.Run(_settings).Removed, Archives().Length));
        Assert.Equal(["new"], Stored());
    }

    [Fact]
    public async Task NothingIsDeletedWhenTheArchiveFailsAndItIsTold()
    {
        Database.SaveMessagesBulk([Trace("old", received: Ago(40)), Trace("new")]);
        File.WriteAllText(_settings.ArchiveFolder, "a file where the folder should be");
        var report = await _retention.RunIfDueAsync(_settings);
        Assert.Contains("were kept", report.Problem);
        Assert.Equal((report.Problem, 2), (_retention.Problem, Stored().Length));
        Assert.Contains(report.Problem, _retention.GetStatus(_settings).Summary);

        // It tries again alone
        File.Delete(_settings.ArchiveFolder);
        Assert.Null(await _retention.RunIfDueAsync(_settings));
        _now += TimeSpan.FromMinutes(11);
        Assert.Equal(1, (await _retention.RunIfDueAsync(_settings)).Removed);
        Assert.DoesNotContain("were kept", _retention.Problem);
    }

    [Fact]
    public void ACutBetweenSavingAndDeletingRepeatsNothing()
    {
        Database.SaveMessagesBulk([Trace("old 1", received: Ago(40)), Trace("old 2", received: Ago(40))]);
        _retention.Run(_settings);
        Database.SaveMessagesBulk([Trace("old 1", received: Ago(40)), Trace("old 2", received: Ago(40))]);
        var last = Database.GetLastId();

        // The file was complete, and one of its traces was deleted before the power went off
        var pending = JsonSerializer.Serialize(new { File = Path.Combine(_settings.ArchiveFolder, NameOf(40)), BeforeUtc = Ago(39), LastId = last });
        Database.SetNote(RetentionService.PendingNote, pending);
        Assert.Equal(1, Database.DeleteReceivedBefore(Ago(39), last, 1));
        Database.SaveMessagesBulk([Trace("not in the file", received: Ago(40))]);

        var report = New().Run(_settings);
        Assert.Equal((2, 1), (report.Removed, report.Archives));
        Assert.Contains("_2.csv", Archives()[1]);
        Assert.Null(Database.GetNote(RetentionService.PendingNote));

        // The file was not complete: the traces are still here, and they are saved again
        Database.SaveMessagesBulk([Trace("again", received: Ago(41))]);
        Database.SetNote(RetentionService.PendingNote, JsonSerializer.Serialize(new { File = Path.Combine(_settings.ArchiveFolder, NameOf(41)), BeforeUtc = Ago(39), LastId = last + 9 }));
        File.WriteAllText(Path.Combine(_settings.ArchiveFolder, NameOf(41) + ".tmp"), "half");
        Assert.Equal((1, 1), (New().Run(_settings) is var r ? r.Removed : 0, r.Archives));
        Assert.DoesNotContain(Archives(), a => a.EndsWith(".tmp"));
        Assert.Contains(NameOf(41), Archives());
    }

    /// <summary>Some computers start with the clock years back. Its traces must not take the others with them.</summary>
    [Fact]
    public void AWrongClockOnlyTakesItsOwnTraces()
    {
        Database.SaveMessagesBulk([Trace("good 1")]);
        Database.SaveMessagesBulk([Trace("wrong clock", received: new DateTime(2015, 1, 1, 0, 0, 0, DateTimeKind.Utc))]);
        Database.SaveMessagesBulk([Trace("good 2")]);
        Assert.Equal(1, _retention.Run(_settings).Removed);
        Assert.Equal(["good 1", "good 2"], Stored());
    }

    [Fact]
    public async Task TheSizeIsKeptWithoutWaitingForTheHour()
    {
        for (var day = 0; day < 10; day++) Database.SaveMessagesBulk(Enumerable.Range(0, 300).Select(i => Trace(Big(day * 1000 + i), received: Ago(20 - day, i))));
        var settings = new StorageSettings { MaxSizeMb = 100, ArchiveFolder = _settings.ArchiveFolder };
        Assert.Equal(0, (await _retention.RunIfDueAsync(settings)).Removed);

        settings.MaxSizeMb = 4; // Smaller than the page accepts, to be quick
        var before = Database.GetUsedSize();
        Assert.True(before > 5 << 20);
        Assert.Null(await _retention.RunIfDueAsync(settings)); // It looks once a minute
        _now += TimeSpan.FromMinutes(2);
        var report = await _retention.RunIfDueAsync(settings);

        Assert.InRange(Database.GetUsedSize(), 3 << 20, 4 << 20);
        Assert.Equal(3_000, report.Removed + Database.GetTotalMessageCount());
        Assert.Equal(Ago(11, 299), Database.GetLastMessages(1)[0].ReceivedTime); // The last ones stay
        Assert.Equal(report.Archives, Archives().Length);
        Assert.Equal(NameOf(20), Archives()[0]);
        _now += TimeSpan.FromMinutes(2);
        Assert.Null(await _retention.RunIfDueAsync(settings));

        // Thousands of traces with the same date of arrival, as an import leaves them, leave together
        Database.SaveMessagesBulk(Enumerable.Range(0, 3_000).Select(i => Trace(Big(i), received: Ago(60))));
        _now += TimeSpan.FromMinutes(2);
        await _retention.RunIfDueAsync(settings);
        Assert.DoesNotContain(Database.GetLastMessages(10_000), m => m.ReceivedTime == Ago(60));
    }

    [Fact]
    public void TheFileShrinksLittleByLittle()
    {
        Database.SaveMessagesBulk(Enumerable.Range(0, 60_000).Select(i => Trace(Big(i), received: Ago(40))));
        Database.SaveMessagesBulk([Trace("new")]);
        _settings.Archive = false;
        _retention.Run(_settings);
        Database.Dispose(); // Closing takes the log to the file
        using var again = new DatabaseService(Database.Path);
        Assert.Equal("new", Assert.Single(again.GetLastMessages(5)).Message);
        Assert.True(again.GetSizeOnDisk() < 30 << 20, again.GetSizeOnDisk().ToString());
        Assert.Equal(1, again.GetTotalMessageCount());
    }

    [Fact]
    public void ADatabaseOfAnOlderVersionShrinksToo()
    {
        var path = TestEnvironment.NewPath(".db");
        using (var old = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            old.Open();
            using var command = old.CreateCommand();
            command.CommandText = "CREATE TABLE Other (X); ";
            command.ExecuteNonQuery();
        }

        using var database = new DatabaseService(path);
        Assert.Equal(0L, database.ExecuteQuery("SELECT auto_vacuum FROM pragma_auto_vacuum", 1).Rows[0][0]);
        database.SaveMessagesBulk(Enumerable.Range(0, 5_000).Select(i => Trace(Big(i), received: Ago(40))));
        new RetentionService(database, () => _now).Run(new StorageSettings { KeepDays = 5, MaxSizeMb = 2, Archive = false });
        Assert.Equal(2L, database.ExecuteQuery("SELECT auto_vacuum FROM pragma_auto_vacuum", 1).Rows[0][0]);
        Assert.Equal(0, database.GetTotalMessageCount());
        Assert.True(database.ExecuteQuery("SELECT page_count FROM pragma_page_count", 1).Rows[0][0] is < 100L);
    }

    [Fact]
    public async Task TheReceptionGoesOnWhileItCleans()
    {
        Database.SaveMessagesBulk(Enumerable.Range(0, 60_000).Select(i => Trace("old " + i, received: Ago(40))));
        var work = _retention.RunIfDueAsync(_settings);
        Assert.True(_retention.IsRunning);
        var worst = TimeSpan.Zero;
        var arrived = 0;
        var all = System.Diagnostics.Stopwatch.StartNew();
        while (!work.IsCompleted)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Database.SaveMessagesBulk([Trace("new")]);
            arrived++;
            if (watch.Elapsed > worst) worst = watch.Elapsed;
            await Task.Delay(1);
        }

        Assert.Equal((60_000, ""), ((await work).Removed, (await work).Problem));
        Assert.True(arrived > 5);
        // In a slow computer everything takes longer, but the reception never waits for most of the cleaning
        Assert.True(worst < TimeSpan.FromSeconds(2) || worst < all.Elapsed / 2, $"{worst} of {all.Elapsed}");
        Assert.Equal(arrived, Database.GetTotalMessageCount());
    }

    [Fact]
    public async Task StoppingLeavesEverythingForTheNextRun()
    {
        Database.SaveMessagesBulk(Enumerable.Range(0, 60_000).Select(i => Trace("old " + i, received: Ago(40))));
        var work = _retention.RunIfDueAsync(_settings);
        _retention.Stop();
        Assert.Null(await work);
        Assert.Null(await _retention.RunIfDueAsync(_settings));

        Assert.NotNull(await New().RunIfDueAsync(_settings));
        Assert.Equal(0, Database.GetTotalMessageCount());
        Assert.Equal([NameOf(40)], Archives());
        using var other = new DatabaseService(TestEnvironment.NewPath(".db"));
        Assert.Equal(60_000, new CsvImporter(other).Import(Path.Combine(_settings.ArchiveFolder, NameOf(40)), "back").Traces);
    }

    [Fact]
    public void OldFilesAreDeletedAndOnlyThose()
    {
        Directory.CreateDirectory(_settings.ArchiveFolder);
        void Write(string name, int days, int megabytes = 1)
        {
            var path = Path.Combine(_settings.ArchiveFolder, name);
            File.WriteAllBytes(path, new byte[megabytes << 20]);
            File.SetLastWriteTimeUtc(path, _now.AddDays(-days));
        }

        Write("syslog_2020-01-01.csv.gz", 100);
        Write("syslog_2020-01-01_2.csv.gz", 10);
        Write("syslog_2020-01-01_10.csv", 10);
        Write("syslog_2020-01-02.csv.gz", 10);
        Write("syslog_2020-13-41.csv", 900);
        Write("syslog_of the user.csv", 900);
        Write("syslog_2020-01-01.csv.gz.bak", 900);

        Assert.Equal(0, _retention.Run(_settings).Deleted);
        _settings.KeepArchivesDays = 50;
        Assert.Equal(1, _retention.Run(_settings).Deleted);
        _settings.MaxArchivesMb = 2;
        Assert.Equal(1, _retention.Run(_settings).Deleted);
        Assert.Equal(["syslog_2020-01-01.csv.gz.bak", "syslog_2020-01-01_10.csv", "syslog_2020-01-02.csv.gz", "syslog_2020-13-41.csv", "syslog_of the user.csv"], Archives());
        Assert.Equal(2, _retention.GetStatus(_settings).Archives);
    }

    [Fact]
    public async Task ItCleansAtItsHour()
    {
        _settings.CleanHour = 3;
        Assert.Equal(DateTime.MinValue, _retention.Next(_settings)); // Never done
        Assert.NotNull(await _retention.RunIfDueAsync(_settings));
        Assert.Equal(DateTime.Today.AddDays(1).AddHours(3), _retention.Next(_settings).ToLocalTime());
        Assert.Equal(DateTime.Today.AddDays(1).AddHours(3), New().Next(_settings).ToLocalTime()); // Also after starting again
        _settings.CleanHour = 18;
        Assert.Equal(DateTime.Today.AddHours(18), _retention.Next(_settings).ToLocalTime());
        _settings.CleanEveryDays = 7;
        Assert.Equal(DateTime.Today.AddDays(7).AddHours(18), _retention.Next(_settings).ToLocalTime());

        _now += TimeSpan.FromDays(6);
        Assert.Null(await _retention.RunIfDueAsync(_settings));
        _retention.Ask();
        Assert.NotNull(await _retention.RunIfDueAsync(_settings));
        _now += TimeSpan.FromDays(8);
        Assert.NotNull(await _retention.RunIfDueAsync(_settings));

        _now -= TimeSpan.FromDays(300); // The clock was wrong and has been corrected
        Assert.NotNull(await _retention.RunIfDueAsync(_settings));
    }

    [Fact]
    public void TheStatusExplainsWhatTheTracesTake()
    {
        string Text(StorageSettings s) => string.Join(" / ", _retention.GetStatus(s).Summary);
        Assert.Contains("kept for ever", Text(new StorageSettings()));
        Database.SaveMessagesBulk(Enumerable.Range(0, 3_000).Select(i => Trace(Big(i), received: Ago(10))));
        Assert.Contains("a day, so 30 days need about", Text(_settings));
        Assert.Contains("3,000 traces", Text(_settings));
        _retention.Run(_settings);
        Assert.Contains("Last cleaning", Text(_settings));
        Assert.Contains("Next one", Text(_settings));
    }

    /// <summary>With a thousand traces each second, a number of 32 bits ends in 25 days.</summary>
    [Fact]
    public void TheNumberOfTheTracesDoesNotEnd()
    {
        Database.SaveMessagesBulk([Trace("first")]);
        Database.Dispose();
        using (var direct = new SqliteConnection($"Data Source={Database.Path};Pooling=False"))
        {
            direct.Open();
            using var command = direct.CreateCommand();
            command.CommandText = "UPDATE sqlite_sequence SET seq = 5000000000 WHERE name = 'SyslogMessages'";
            command.ExecuteNonQuery();
        }

        using var database = new DatabaseService(Database.Path);
        var trace = Trace("many later");
        database.SaveMessagesBulk([trace]);
        Assert.Equal(5_000_000_001, trace.Id);
        Assert.Equal(5_000_000_001, database.GetLastMessages(1)[0].Id);
        Assert.Equal(5_000_000_001, DatabaseService.ToMessages(database.ExecuteQuery("SELECT * FROM SyslogMessages ORDER BY Id DESC", 1))[0].Id);
        Assert.Equal("first", Assert.Single(database.GetMessagesBefore(5_000_000_001, 5)).Message);
    }

    [Fact]
    public void ValuesOutOfRangeAreCorrected()
    {
        var s = new StorageSettings { KeepDays = -1, MaxSizeMb = 5, CleanEveryDays = 0, CleanHour = 99, Compression = (ArchiveCompression)9, ArchiveFolder = null, KeepArchivesDays = int.MaxValue, MaxArchivesMb = -3 }.Sanitized();
        Assert.Equal((0, 100, 1, 23, ArchiveCompression.Best, "", 36_500, 0), (s.KeepDays, s.MaxSizeMb, s.CleanEveryDays, s.CleanHour, s.Compression, s.ArchiveFolder, s.KeepArchivesDays, s.MaxArchivesMb));
        Assert.Contains("for ever", new StorageSettings().Describe("x"));
        Assert.Contains("DELETED without", new StorageSettings { KeepDays = 1, Archive = false }.Describe("x"));
        Assert.Contains("100 MB", s.Describe("x"));
    }
}
