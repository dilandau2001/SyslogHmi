using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SyslogHmi.Models;

namespace SyslogHmi.Services
{
    /// <summary>
    /// The live traces of a Show in tab box. The window takes what arrived since the last time; a service keeps the last
    /// ones for the windows and pages that connect to it. Each trace gets a number, so nobody receives one twice.
    /// </summary>
    public sealed class TabOutput
    {
        private readonly Lock _lock = new();
        private readonly bool _grows;
        private SyslogMessage[] _ring;
        private long _last;
        private int _count; // Traces held, the last ones

        /// <param name="capacity">Most traces it holds; 0 is no limit.</param>
        public TabOutput(string nodeId, string title, int capacity)
        {
            NodeId = nodeId;
            Title = title;
            _grows = capacity <= 0;
            _ring = new SyslogMessage[_grows ? 1_024 : capacity];
        }

        public string NodeId { get; }
        public string Title { get; internal set; }

        /// <summary>Changes when the numbers start again: who reads the tab has to read it all again.</summary>
        public string Epoch { get; private set; } = Guid.NewGuid().ToString("N");

        /// <summary>Number of the last trace.</summary>
        public long Last
        {
            get { lock (_lock) return _last; }
        }

        public int Capacity
        {
            get { lock (_lock) return _ring.Length; }
        }

        public void Add(SyslogMessage message)
        {
            lock (_lock) Put(message);
        }

        private void Put(SyslogMessage message)
        {
            if (_grows && _count == _ring.Length) Resize(_ring.Length * 2);
            _ring[++_last % _ring.Length] = message;
            _count = Math.Min(_count + 1, _ring.Length);
        }

        /// <summary>Puts traces that arrived before, oldest first, as if they had come now. For the history of a tab.</summary>
        public void AddRange(IEnumerable<SyslogMessage> oldestFirst)
        {
            lock (_lock)
                foreach (var message in oldestFirst) Put(message);
        }

        /// <summary>The traces after a number, newest first, and the number of the newest. What no longer fits is lost.</summary>
        public List<SyslogMessage> ReadAfter(long after, int max, out long last)
        {
            lock (_lock)
            {
                last = _last;
                var first = Math.Max(Math.Max(after, _last - _count), _last - max) + 1;
                var result = new List<SyslogMessage>((int)Math.Max(0, _last - first + 1));
                for (var number = _last; number >= first; number--) result.Add(_ring[number % _ring.Length]);
                return result;
            }
        }

        /// <summary>Keeps the last traces in a new size.</summary>
        internal void Resize(int capacity)
        {
            capacity = Math.Max(capacity, 1);
            lock (_lock)
            {
                if (capacity == _ring.Length) return;
                var ring = new SyslogMessage[capacity];
                _count = Math.Min(_count, capacity);
                for (var number = _last - _count + 1; number <= _last; number++) ring[number % capacity] = _ring[number % _ring.Length];
                _ring = ring;
            }
        }

        /// <summary>Other traces, oldest first, from number 1. For a tab that has to start again, after an import.</summary>
        public void Reset(IEnumerable<SyslogMessage> oldestFirst) => Reset(oldestFirst, long.MaxValue);

        /// <summary>
        /// The same, with what was read from the database while traces kept arriving: the received ones that were not
        /// stored yet when it was read stay, after the others.
        /// </summary>
        /// <param name="lastId">The newest trace there was in the database.</param>
        public void Reset(IEnumerable<SyslogMessage> oldestFirst, long lastId)
        {
            lock (_lock)
            {
                var waiting = new List<SyslogMessage>();
                for (var number = _last - _count + 1; number <= _last && lastId < long.MaxValue; number++)
                {
                    // The id is 0 until it is stored. The ones with a source are imported: they are never waiting
                    var message = _ring[number % _ring.Length];
                    if ((message.Id == 0 || message.Id > lastId) && string.IsNullOrEmpty(message.Source)) waiting.Add(message);
                }

                Array.Clear(_ring);
                (_last, _count) = (0, 0);
                Epoch = Guid.NewGuid().ToString("N");
                foreach (var message in oldestFirst) Put(message);
                foreach (var message in waiting) Put(message);
            }
        }
    }

    /// <summary>A box at the end of the pipeline that writes or sends on its own thread, so the reception never waits for it.</summary>
    internal abstract class Sink : IDisposable
    {
        private const int Capacity = 500_000;
        private readonly ConcurrentQueue<SyslogMessage> _queue = new();
        private readonly CancellationTokenSource _stop = new();
        private Task _loop;
        private long _dropped;
        private int _count;

        protected Sink(string title) => Title = title;

        public string Title { get; }

        /// <summary>What does not work now; null when all is well.</summary>
        public string Problem { get; protected set; }

        public long Dropped => Interlocked.Read(ref _dropped);

        internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>How long <see cref="Dispose"/> waits for what is left. An analysis waits until all is written.</summary>
        internal TimeSpan StopWait { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>Traces waiting to be written.</summary>
        public int Waiting => Volatile.Read(ref _count);

        public void Start() => _loop = Task.Run(LoopAsync);

        public void Add(SyslogMessage message)
        {
            if (Interlocked.Increment(ref _count) > Capacity)
            {
                Interlocked.Decrement(ref _count);
                Interlocked.Increment(ref _dropped);
                return;
            }

            _queue.Enqueue(message);
        }

        /// <summary>Writes what is waiting, a few seconds at most.</summary>
        public void Dispose()
        {
            _stop.Cancel();
            try { _loop?.Wait(StopWait); }
            catch (AggregateException) { }
            Close();
            Interlocked.Add(ref _dropped, Math.Max(0, Interlocked.Exchange(ref _count, 0))); // What could not be written in time
        }

        /// <summary>Writes or sends a block. If it throws, the same block is tried again later.</summary>
        protected abstract void Write(List<SyslogMessage> batch);

        protected virtual void Close() { }

        /// <summary>Work of its own between blocks, such as taking out old traces. It does not stop the writing if it fails.</summary>
        protected virtual void Idle() { }

        private async Task LoopAsync()
        {
            var batch = new List<SyslogMessage>();
            while (true)
            {
                try { Idle(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { Problem = $"{Title}: {ex.Message}"; }
                while (batch.Count < 5_000 && _queue.TryDequeue(out var message))
                {
                    batch.Add(message);
                    Interlocked.Decrement(ref _count);
                }

                if (batch.Count > 0)
                {
                    try
                    {
                        Write(batch);
                        Problem = null;
                        batch.Clear();
                        continue;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SocketException or ObjectDisposedException or InvalidOperationException)
                    {
                        Problem = $"{Title}: {ex.Message}";
                        if (_stop.IsCancellationRequested)
                        {
                            Interlocked.Add(ref _dropped, batch.Count);
                            return;
                        }
                    }
                }
                else if (_stop.IsCancellationRequested) return;

                try { await Task.Delay(batch.Count > 0 ? RetryDelay : TimeSpan.FromMilliseconds(200), _stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (batch.Count > 0)
                {
                    Interlocked.Add(ref _dropped, batch.Count); // One more round for what is waiting, not for what fails
                    return;
                }
                catch (OperationCanceledException) { }
            }
        }
    }

    /// <summary>A Store in DB box with a database of its own: a SQLite file or a server, with its limits.</summary>
    internal sealed class DatabaseSink : Sink
    {
        private readonly DatabaseOptions _options;
        private readonly Func<DateTime> _utcNow;
        private RetentionService _retention;
        private DateTime _nextClean;

        public DatabaseSink(string title, DatabaseOptions options, string filesFolder, Func<DateTime> utcNow = null) : base(title)
        {
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
            Database = TraceDatabase.Open(options, filesFolder);
            _options = options;
            _storage = options.Storage?.Sanitized();
            if (_storage is { ArchiveFolder.Length: 0 } && Database is SqliteTraceDatabase file) // Its archives next to it, apart from those of other files
                _storage.ArchiveFolder = Path.Combine(Path.GetDirectoryName(file.FilePath) ?? "", Path.GetFileNameWithoutExtension(file.FilePath) + " archive");
        }

        private readonly StorageSettings _storage;

        public TraceDatabase Database { get; }

        protected override void Write(List<SyslogMessage> batch) => Database.Write(batch);

        protected override void Idle()
        {
            var storage = _storage;
            if (storage == null || _options.Kind == DatabaseKind.Local) return;
            if (Database is SqliteTraceDatabase sqlite)
            {
                // The same limits and archives as the local database
                if (!storage.HasLimit && !storage.HasArchiveLimit) return;
                _retention ??= new RetentionService(sqlite.Database);
                _ = _retention.RunIfDueAsync(storage);
                if (_retention.Problem is { Length: > 0 } problem) Problem = $"{Title}: {problem}";
                return;
            }

            if (storage.KeepDays <= 0 || _utcNow() < _nextClean) return;
            _nextClean = _utcNow().AddHours(1); // A server: every hour, the traces past their days
            ((ServerTraceDatabase)Database).DeleteOlderThan(_utcNow().AddDays(-storage.KeepDays));
        }

        protected override void Close()
        {
            _retention?.Stop();
            Database.Dispose();
        }
    }

    /// <summary>Text files that change each hour, day or month, and when they get too big, like the file sink of Serilog.</summary>
    internal sealed class FileSink : Sink
    {
        private readonly FileSinkOptions _options;
        private readonly string _folder;
        private readonly string _base;
        private readonly string _extension;
        private readonly Func<DateTime> _now;
        private readonly Func<SyslogMessage, string> _line;
        private readonly Regex _ownFiles;
        private StreamWriter _writer;
        private string _period;
        private int _part;

        /// <param name="folder">Folder of the files, already checked.</param>
        public FileSink(string title, FileSinkOptions options, string folder, Func<DateTime> now = null) : base(title)
        {
            _options = options;
            _folder = folder;
            _now = now ?? (() => DateTime.Now);
            var name = options.FileName.Trim();
            _extension = Path.GetExtension(name);
            _base = name[..^_extension.Length];
            if (_extension.Length == 0) _extension = options.Format switch { FileFormat.Csv => ".csv", FileFormat.JsonLines => ".jsonl", _ => ".log" };
            _ownFiles = new Regex("^" + Regex.Escape(_base) + @"(-\d{6,10})?(_\d{3,})?" + Regex.Escape(_extension) + "$", RegexOptions.IgnoreCase);
            _line = options.Format == FileFormat.Text ? Template(options.Template) : null;
        }

        /// <summary>Where the traces go now.</summary>
        public string CurrentPath { get; private set; }

        private long _size; // Of the current file, what is still in memory included

        protected override void Write(List<SyslogMessage> batch)
        {
            var text = new StringWriter(CultureInfo.InvariantCulture) { NewLine = Environment.NewLine };
            foreach (var message in batch)
            {
                Open();
                text.GetStringBuilder().Clear();
                if (_line != null) text.WriteLine(_line(message));
                else if (_options.Format == FileFormat.Original) text.WriteLine(string.IsNullOrEmpty(message.FullMessage) ? message.Message : message.FullMessage);
                else ExportService.WriteOne(text, message, _options.Format == FileFormat.Csv ? ExportFormat.Csv : ExportFormat.JsonLines, _size == 0);
                var line = text.ToString();
                _writer.Write(line);
                _size += Encoding.UTF8.GetByteCount(line); // The writer keeps some in memory: its stream does not know them yet
                if (_options.MaxFileMb > 0 && _size >= _options.MaxFileMb * 1024L * 1024L) Roll(_part + 1);
            }

            _writer?.Flush();
        }

        protected override void Close()
        {
            _writer?.Dispose();
            _writer = null;
        }

        private void Open()
        {
            var period = _options.Rolling switch
            {
                FileRolling.Hour => _now().ToString("yyyyMMddHH", CultureInfo.InvariantCulture),
                FileRolling.Day => _now().ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                FileRolling.Month => _now().ToString("yyyyMM", CultureInfo.InvariantCulture),
                _ => string.Empty
            };
            if (_writer != null && period == _period) return;
            _period = period;
            Directory.CreateDirectory(_folder);

            // After a restart, it goes on with the last part of this period
            var parts = Directory.EnumerateFiles(_folder, _base + "*" + _extension).Select(Path.GetFileName).Where(n => _ownFiles.Match(n) is { Success: true } m && m.Groups[1].Value.TrimStart('-') == period)
                .Select(n => _ownFiles.Match(n).Groups[2].Value is { Length: > 0 } p ? int.Parse(p[1..], CultureInfo.InvariantCulture) : 0).DefaultIfEmpty(0).Max();
            Roll(parts);
            if (_options.MaxFileMb > 0 && _size >= _options.MaxFileMb * 1024L * 1024L) Roll(parts + 1);
        }

        private void Roll(int part)
        {
            _writer?.Dispose();
            _part = part;
            CurrentPath = Path.Combine(_folder, _base + (_period.Length > 0 ? "-" + _period : "") + (part > 0 ? $"_{part:000}" : "") + _extension);
            var stream = new FileStream(CurrentPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            _writer = new StreamWriter(stream, new UTF8Encoding(false), 64 * 1024);
            _size = stream.Length;
            DeleteOld();
        }

        /// <summary>Only the files of this box: others in the same folder are never touched.</summary>
        private void DeleteOld()
        {
            if (_options.KeepFiles == 0 && _options.KeepDays == 0) return;
            var files = new DirectoryInfo(_folder).EnumerateFiles(_base + "*" + _extension).Where(f => _ownFiles.IsMatch(f.Name) && !f.FullName.Equals(CurrentPath, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            var limit = _now().ToUniversalTime().AddDays(-_options.KeepDays);
            for (var i = 0; i < files.Count; i++)
            {
                if ((_options.KeepFiles == 0 || i < _options.KeepFiles - 1) && (_options.KeepDays == 0 || files[i].LastWriteTimeUtc >= limit)) continue;
                try { files[i].Delete(); }
                catch (IOException) { } // Open in another program: next time
            }
        }

        /// <summary>Turns "{Timestamp:HH:mm} {Message}" into a function, once.</summary>
        internal static Func<SyslogMessage, string> Template(string template)
        {
            var parts = new List<Func<SyslogMessage, string>>();
            var at = 0;
            foreach (Match token in Regex.Matches(template, @"\{(\w+)(?::([^}]*))?\}"))
            {
                var text = template[at..token.Index];
                if (text.Length > 0) parts.Add(_ => text);
                at = token.Index + token.Length;
                var format = token.Groups[2].Success ? token.Groups[2].Value : null;
                Func<SyslogMessage, string> field = token.Groups[1].Value.ToLowerInvariant() switch
                {
                    "timestamp" => m => Time(m.Timestamp, format),
                    "received" => m => Time(m.ReceivedTime, format),
                    "severity" => m => m.SeverityName,
                    "facility" => m => m.FacilityName,
                    "hostname" => m => m.Hostname,
                    "appname" => m => m.AppName,
                    "processid" => m => m.ProcessId.ToString(CultureInfo.InvariantCulture),
                    "messageid" => m => m.MessageId,
                    "message" => m => m.Message,
                    "original" => m => m.FullMessage,
                    "source" => m => m.Source,
                    _ => null
                };
                var raw = token.Value;
                parts.Add(field ?? (_ => raw));
            }

            var rest = template[at..];
            if (rest.Length > 0) parts.Add(_ => rest);
            return m => string.Concat(parts.Select(p => p(m))).Replace("\r", "").Replace('\n', ' ');
        }

        private static string Time(DateTime time, string format)
        {
            var local = time.Kind == DateTimeKind.Utc ? time.ToLocalTime() : time;
            try { return local.ToString(format ?? "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture); }
            catch (FormatException) { return local.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture); }
        }
    }

    /// <summary>Sends the traces to another syslog server, by UDP or by TCP with octet counting (RFC 6587).</summary>
    internal sealed class ResendSink : Sink
    {
        private readonly ResendOptions _options;
        private UdpClient _udp;
        private TcpClient _tcp;
        private Stream _stream;

        public ResendSink(string title, ResendOptions options) : base(title) => _options = options;

        protected override void Write(List<SyslogMessage> batch)
        {
            if (_options.Protocol == ResendProtocol.Udp)
            {
                _udp ??= Connect(new UdpClient(), u => u.Connect(_options.Host, _options.Port));
                foreach (var message in batch)
                {
                    var bytes = Encoding.UTF8.GetBytes(Format(message, _options.Format));
                    _udp.Send(bytes, Math.Min(bytes.Length, 65_000));
                }

                return;
            }

            try
            {
                if (_stream == null)
                {
                    _tcp = Connect(new TcpClient { NoDelay = false, SendTimeout = 10_000 }, t => t.Connect(_options.Host, _options.Port));
                    _stream = new BufferedStream(_tcp.GetStream(), 64 * 1024);
                }

                foreach (var message in batch)
                {
                    var bytes = Encoding.UTF8.GetBytes(Format(message, _options.Format));
                    var length = Encoding.ASCII.GetBytes(bytes.Length.ToString(CultureInfo.InvariantCulture) + " ");
                    _stream.Write(length);
                    _stream.Write(bytes);
                }

                _stream.Flush();
            }
            catch
            {
                Close(); // A new connection next time
                throw;
            }
        }

        protected override void Close()
        {
            _stream?.Dispose();
            _tcp?.Dispose();
            _udp?.Dispose();
            (_stream, _tcp, _udp) = (null, null, null);
        }

        private static T Connect<T>(T client, Action<T> connect) where T : IDisposable
        {
            try
            {
                connect(client);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        internal static string Format(SyslogMessage m, ResendFormat format)
        {
            static string Field(string value) => string.IsNullOrWhiteSpace(value) ? "-" : value.Replace(' ', '_');
            var priority = (int)m.Facility * 8 + (int)m.Severity;
            var time = m.Timestamp == default ? m.ReceivedTime : m.Timestamp;
            if (time.Kind == DateTimeKind.Unspecified) time = DateTime.SpecifyKind(time, DateTimeKind.Utc);
            switch (format)
            {
                case ResendFormat.Original when !string.IsNullOrEmpty(m.FullMessage):
                    return m.FullMessage;
                case ResendFormat.Rfc3164:
                    var local = time.ToLocalTime();
                    var tag = Field(m.AppName) + (m.ProcessId > 0 ? $"[{m.ProcessId}]" : "");
                    return $"<{priority}>{local.ToString("MMM", CultureInfo.InvariantCulture)} {local.Day,2} {local:HH:mm:ss} {Field(m.Hostname)} {tag}: {m.Message}";
                default:
                    var pid = m.ProcessId > 0 ? m.ProcessId.ToString(CultureInfo.InvariantCulture) : "-";
                    return $"<{priority}>1 {time.ToUniversalTime():yyyy-MM-ddTHH:mm:ss.fffZ} {Field(m.Hostname)} {Field(m.AppName)} {pid} {Field(m.MessageId)} - {m.Message}";
            }
        }
    }
}
