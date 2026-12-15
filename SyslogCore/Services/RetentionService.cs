using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SyslogHmi.Models;

namespace SyslogHmi.Services
{
    /// <summary>What one cleaning did.</summary>
    /// <param name="Removed">Traces that left the database.</param>
    /// <param name="Archives">Files written with them.</param>
    /// <param name="Deleted">Old files deleted.</param>
    /// <param name="Problem">Why it did not finish; empty if it did.</param>
    public sealed record CleanupReport(DateTime AtUtc, long Removed, int Archives, int Deleted, string Problem);

    /// <summary>What the traces take and what will happen to them.</summary>
    /// <param name="Folder">Folder of the archives in use.</param>
    /// <param name="Summary">The same, written for the user.</param>
    public sealed record StorageStatus(StorageSettings Settings, string Folder, long Traces, long Size, long DiskFree, DateTime? OldestUtc,
        int Archives, long ArchivesSize, bool Running, CleanupReport Last, DateTime? NextUtc, string[] Summary);

    /// <summary>
    /// Removes the old traces, saving them to a file first if asked to. It is made to run for years next to the
    /// reception: it works in small steps, so it never keeps the database busy for long, and if it is cut half way
    /// it goes on the next time without losing or repeating any trace.
    /// </summary>
    public sealed partial class RetentionService(DatabaseService database, Func<DateTime> utcNow = null)
    {
        internal const string LastNote = "LastCleanup";
        internal const string PendingNote = "PendingDelete";
        private const int DeleteStep = 2_000;
        private const long Megabyte = 1024 * 1024;

        /// <summary>When it is too big, it goes down to this part of the limit, not to do it again at once.</summary>
        private const double SizeAfter = 0.9;

        private const long LowDisk = 2048 * Megabyte;
        private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(10);

        private readonly Func<DateTime> _utcNow = utcNow ?? (() => DateTime.UtcNow);
        private readonly CancellationTokenSource _stop = new();
        private Task<CleanupReport> _work = Task.FromResult<CleanupReport>(null);
        private DateTime _nextCheck = DateTime.MinValue;
        private volatile bool _asked;
        private CleanupReport _last;
        private bool _lastRead;
        private string _diskProblem = string.Empty;

        /// <summary>Traces that are archived but not deleted yet.</summary>
        private sealed record Pending(string File, DateTime BeforeUtc, long LastId);

        private sealed record ArchiveFile(string Path, DateTime Day, int Part, long Size, DateTime WrittenUtc);

        public bool IsRunning => !_work.IsCompleted;

        /// <summary>What the user has to solve; empty when all is well.</summary>
        public string Problem => _last?.Problem is { Length: > 0 } problem ? problem : _diskProblem;

        private CleanupReport Last
        {
            get
            {
                if (_lastRead) return _last;
                _last = Read<CleanupReport>(LastNote);
                _lastRead = true;
                return _last;
            }
        }

        /// <summary>Folder of the archives for these settings.</summary>
        public static string ArchiveFolder(StorageSettings settings) =>
            string.IsNullOrWhiteSpace(settings.ArchiveFolder) ? AppPaths.File("Archive") : settings.ArchiveFolder;

        /// <summary>The next check cleans, whatever the hour.</summary>
        public void Ask()
        {
            _asked = true;
            _nextCheck = DateTime.MinValue;
        }

        /// <summary>
        /// Cleans if it is time to, out of the calling thread. Call it often: most times it does nothing.
        /// Null if there was nothing to do. A problem is told in the report, not as an exception.
        /// </summary>
        public Task<CleanupReport> RunIfDueAsync(StorageSettings settings)
        {
            var now = _utcNow();
            var checkedInTheFuture = _nextCheck > now + RetryInterval; // Somebody has put the clock back
            if (IsRunning || _stop.IsCancellationRequested || (now < _nextCheck && !checkedInTheFuture)) return Task.FromResult<CleanupReport>(null);
            _nextCheck = now + CheckInterval;
            return _work = Task.Run(() => RunIfDue(settings));
        }

        private CleanupReport RunIfDue(StorageSettings settings)
        {
            var asked = _asked;
            _asked = false;
            try
            {
                CheckDisk(settings);
                var due = asked || _utcNow() >= Next(settings) || Read<Pending>(PendingNote) != null;
                return due || IsTooBig(settings) ? Run(settings, due) : null;
            }
            catch (OperationCanceledException)
            {
                return null; // It goes on in the next run
            }
            catch (Exception ex)
            {
                _nextCheck = _utcNow() + RetryInterval;
                var report = new CleanupReport(_utcNow(), 0, 0, 0, $"The old traces could not be archived or deleted, and were kept: {ex.Message}");
                _last = report;
                _lastRead = true;
                return report;
            }
        }

        /// <summary>When the next cleaning is, or <see cref="DateTime.MinValue"/> if it is late.</summary>
        internal DateTime Next(StorageSettings settings)
        {
            if (Last is not { Problem: "" } last || last.AtUtc > _utcNow().AddDays(1)) return DateTime.MinValue;
            var local = last.AtUtc.ToLocalTime();
            var next = local.Date.AddHours(settings.CleanHour);
            if (settings.CleanEveryDays > 1 || next <= local) next = next.AddDays(settings.CleanEveryDays);
            return next.ToUniversalTime();
        }

        /// <summary>Cleans now.</summary>
        /// <param name="everything">Also by days; otherwise only what is needed to go back to the size.</param>
        internal CleanupReport Run(StorageSettings settings, bool everything = true)
        {
            var folder = ArchiveFolder(settings);
            DeleteUnfinished(folder);
            long removed = FinishPending();
            var archives = 0;

            void RemoveBefore(DateTime cutoffUtc)
            {
                // One file for each day
                while (database.GetOldestReceived() is { } oldest && oldest < cutoffUtc)
                {
                    var dayEnd = oldest.ToLocalTime().Date.AddDays(1).ToUniversalTime();
                    var before = dayEnd < cutoffUtc && dayEnd > oldest ? dayEnd : cutoffUtc;
                    var count = RemoveSlice(settings, folder, oldest, before);
                    if (count == 0) break;
                    removed += count;
                    if (settings.Archive) archives++;
                }
            }

            if (everything && settings.KeepDays > 0) RemoveBefore(_utcNow().ToLocalTime().Date.AddDays(-settings.KeepDays).ToUniversalTime());

            if (IsTooBig(settings))
            {
                var share = 1 - SizeAfter * settings.MaxSizeMb * Megabyte / database.GetUsedSize();
                var position = (long)(database.GetTotalMessageCount() * share);
                if (database.GetReceivedAt(position) is { } date) RemoveBefore(date.AddTicks(1));
            }

            var deleted = DeleteArchives(settings, folder);
            if (removed > 0 || everything) database.ReturnSpace(settings.MaxSizeMb * Megabyte, _stop.Token);

            var report = new CleanupReport(_utcNow(), removed, archives, deleted, string.Empty);
            if (everything || Last == null) database.SetNote(LastNote, JsonSerializer.Serialize(report));
            else report = report with { AtUtc = Last.AtUtc }; // The one by days is still where it was
            _last = report;
            _lastRead = true;
            return report;
        }

        private bool IsTooBig(StorageSettings settings) => settings.MaxSizeMb > 0 && database.GetUsedSize() > settings.MaxSizeMb * Megabyte;

        /// <summary>Takes out the traces received before a moment, all of the same day.</summary>
        private long RemoveSlice(StorageSettings settings, string folder, DateTime day, DateTime beforeUtc)
        {
            var slice = new Pending(null, beforeUtc, database.GetLastId());
            if (!settings.Archive) return Delete(slice);

            // Nothing is deleted until the file is complete and on the disk
            var path = WriteArchive(settings, folder, day, slice);
            slice = slice with { File = path };
            database.SetNote(PendingNote, JsonSerializer.Serialize(slice));
            File.Move(path + ".tmp", path);
            var count = Delete(slice);
            database.SetNote(PendingNote, null);
            return count;
        }

        /// <summary>If the last run was cut after saving a file, deletes what is in it.</summary>
        private long FinishPending()
        {
            if (Read<Pending>(PendingNote) is not { } pending) return 0;
            var count = File.Exists(pending.File) ? Delete(pending) : 0;
            database.SetNote(PendingNote, null);
            return count;
        }

        private long Delete(Pending slice)
        {
            long removed = 0;
            while (true)
            {
                _stop.Token.ThrowIfCancellationRequested();
                var count = database.DeleteReceivedBefore(slice.BeforeUtc, slice.LastId, DeleteStep);
                removed += count;
                if (count < DeleteStep) return removed;
                Thread.Sleep(5); // The reception goes first
            }
        }

        private string WriteArchive(StorageSettings settings, string folder, DateTime dayUtc, Pending slice)
        {
            Directory.CreateDirectory(folder);
            var name = Path.Combine(folder, $"syslog_{dayUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
            var path = Enumerable.Range(1, int.MaxValue).Select(part => name + (part == 1 ? "" : $"_{part}"))
                .First(n => !File.Exists(n + ".csv") && !File.Exists(n + ".csv.gz")) + (settings.Compression == ArchiveCompression.None ? ".csv" : ".csv.gz");
            using var file = File.Create(path + ".tmp");
            if (settings.Compression == ArchiveCompression.None) Write(file);
            else
            {
                using var zip = new GZipStream(file, settings.Compression == ArchiveCompression.Fast ? CompressionLevel.Fastest : CompressionLevel.Optimal, true);
                Write(zip);
            }

            file.Flush(true); // On the disk, not only in the memory of Windows
            return path;

            void Write(Stream content)
            {
                using var writer = new StreamWriter(content, new UTF8Encoding(true), 64 * 1024, true);
                ExportService.Write(database.ReadReceivedBefore(slice.BeforeUtc, slice.LastId).Select(message =>
                {
                    _stop.Token.ThrowIfCancellationRequested();
                    return message;
                }), writer, ExportFormat.Csv);
            }
        }

        private static List<ArchiveFile> ListArchives(string folder) => !Directory.Exists(folder) ? [] :
            new DirectoryInfo(folder).EnumerateFiles("syslog_*").Select(ToArchive).Where(a => a != null).OrderBy(a => a.Day).ThenBy(a => a.Part).ToList();

        /// <summary>Null if this class did not write it: anything else in the folder belongs to the user.</summary>
        private static ArchiveFile ToArchive(FileInfo file)
        {
            var name = ArchiveName().Match(file.Name);
            return name.Success && DateTime.TryParseExact(name.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                ? new ArchiveFile(file.FullName, day, name.Groups[2].Success ? int.Parse(name.Groups[2].Value) : 1, file.Length, file.LastWriteTimeUtc)
                : null;
        }

        [GeneratedRegex(@"^syslog_(\d{4}-\d\d-\d\d)(?:_(\d{1,6}))?\.csv(?:\.gz)?\z")]
        private static partial Regex ArchiveName();

        private int DeleteArchives(StorageSettings settings, string folder)
        {
            if (!settings.HasArchiveLimit) return 0;
            var archives = ListArchives(folder);
            var size = archives.Sum(a => a.Size);
            var deleted = 0;
            foreach (var archive in archives)
            {
                var old = settings.KeepArchivesDays > 0 && archive.WrittenUtc < _utcNow().AddDays(-settings.KeepArchivesDays);
                var tooBig = settings.MaxArchivesMb > 0 && size > settings.MaxArchivesMb * Megabyte;
                if (!old && !tooBig) continue;
                File.Delete(archive.Path);
                size -= archive.Size;
                deleted++;
            }

            return deleted;
        }

        /// <summary>Half files of a run that was cut. Their traces are still in the database.</summary>
        private static void DeleteUnfinished(string folder)
        {
            if (!Directory.Exists(folder)) return;
            foreach (var file in Directory.EnumerateFiles(folder, "syslog_*.csv*.tmp")) File.Delete(file);
        }

        private void CheckDisk(StorageSettings settings)
        {
            var low = new[] { database.Folder, ArchiveFolder(settings) }.Select(f => (Folder: f, Free: FreeSpace(f))).FirstOrDefault(d => d.Free is >= 0 and < LowDisk);
            _diskProblem = low.Folder == null ? string.Empty
                : $"Only {Megabytes(low.Free)} free on the disk of {low.Folder}. When it is full, the traces that arrive will be lost";
        }

        private static long FreeSpace(string folder)
        {
            try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace; }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return -1; } // A network folder
        }

        /// <summary>It reads the disk: call it out of the thread of the interface.</summary>
        public StorageStatus GetStatus(StorageSettings settings)
        {
            var folder = ArchiveFolder(settings);
            List<ArchiveFile> archives;
            try { archives = ListArchives(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { archives = []; }

            var next = settings.HasLimit || settings.HasArchiveLimit ? Next(settings) : (DateTime?)null;
            if (next < _utcNow()) next = _utcNow();
            var status = new StorageStatus(settings, folder, database.GetTotalMessageCount(), database.GetSizeOnDisk(), FreeSpace(database.Folder), database.GetOldestReceived(),
                archives.Count, archives.Sum(a => a.Size), IsRunning, Last, next, []);
            return status with { Summary = Describe(status, database.GetUsedSize()).ToArray() };
        }

        private IEnumerable<string> Describe(StorageStatus s, long used)
        {
            static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
            static string Date(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

            yield return $"{Number(s.Traces)} traces, {Megabytes(s.Size)} on disk" + (s.DiskFree >= 0 ? $"; {Megabytes(s.DiskFree)} free" : "");
            if (s.OldestUtc is { } oldest)
            {
                var text = $"The oldest one is from {Date(oldest)}";
                var days = (_utcNow() - oldest).TotalDays;
                if (days >= 1)
                {
                    var perDay = used / days;
                    text += $". They take about {Megabytes(perDay)} a day";
                    if (s.Settings.KeepDays > 0) text += $", so {s.Settings.KeepDays} days need about {Megabytes(perDay * s.Settings.KeepDays)}";
                    else if (s.Settings.MaxSizeMb == 0 && s.DiskFree >= 0 && perDay >= 1 && s.DiskFree / perDay < 3650) text += $": at this rate the disk will be full in {Number((long)(s.DiskFree / perDay))} days";
                }

                yield return text;
            }

            if (!s.Settings.HasLimit) yield return "Nothing limits them: they are kept for ever";
            if (s.Archives > 0) yield return $"{Number(s.Archives)} files with older traces, {Megabytes(s.ArchivesSize)}, in {s.Folder}";
            if (s.Running) yield return "Cleaning now...";
            else if (s.Last is { Problem.Length: > 0 }) yield return s.Last.Problem;
            else if (s.NextUtc is { } next)
                yield return (s.Last == null ? "" : $"Last cleaning: {Date(s.Last.AtUtc)}, {Number(s.Last.Removed)} traces removed. ") + $"Next one: {Date(next)}";
        }

        private static string Megabytes(double bytes) => bytes >= 1024 * Megabyte
            ? (bytes / Megabyte / 1024).ToString("N1", CultureInfo.InvariantCulture) + " GB"
            : (bytes / Megabyte).ToString("N1", CultureInfo.InvariantCulture) + " MB";

        private T Read<T>(string note) where T : class
        {
            try { return database.GetNote(note) is { } text ? JsonSerializer.Deserialize<T>(text) : null; }
            catch (JsonException) { return null; }
        }

        /// <summary>Stops at the next step, and waits for it. The next run goes on from there.</summary>
        public void Stop()
        {
            _stop.Cancel();
            _work.Wait(TimeSpan.FromSeconds(15));
        }
    }
}
