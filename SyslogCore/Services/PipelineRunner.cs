using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using SyslogHmi.Models;

namespace SyslogHmi.Services
{
    /// <summary>
    /// Runs a pipeline: opens the ports of its inputs and takes each trace through the boxes. Filters are decided on the
    /// thread of the network; files and other servers have their own threads, so a slow disk never stops the reception.
    /// A trace that arrives twice at the same box, by two ways or from two Source boxes of the same database, goes into it once.
    /// </summary>
    public sealed class PipelineRunner : IDisposable
    {
        private sealed class Box
        {
            public PipelineNode Node;
            public int[] Next = [];
            public ColorCondition[] Conditions = [];
            public TabOutput Tab;
            public Sink Sink;
            public long Count;
        }

        private const int ReadPart = 50_000;

        [ThreadStatic] private static HashSet<int> _visited;

        private readonly Box[] _boxes;
        private readonly Action<SyslogMessage> _store;
        private readonly List<(PipelineNode Node, SyslogListener Listener)> _listeners = [];
        private readonly Lock _lock = new();
        private long _received;

        /// <param name="store">Stores a trace in the database; null if nobody stores.</param>
        /// <param name="tab">The list of a Show in tab box. A service gives the same one again after a change, so the windows connected to it keep it.</param>
        /// <param name="filesFolder">Where the files of the boxes go when their folder is empty or, in a service, is not a whole path.</param>
        public PipelineRunner(Pipeline pipeline, Action<SyslogMessage> store, Func<PipelineNode, TabOutput> tab, string filesFolder)
        {
            Pipeline = pipeline;
            _store = store;
            _boxes = pipeline.Nodes.Select(n => new Box { Node = n }).ToArray();
            var index = pipeline.Nodes.Select((n, i) => (n.Id, i)).ToDictionary(p => p.Id, p => p.i);
            foreach (var box in _boxes)
            {
                box.Next = pipeline.Links.Where(l => l.From == box.Node.Id && index.ContainsKey(l.To)).Select(l => index[l.To]).Distinct().ToArray();
                box.Conditions = box.Node.Filter?.Conditions.ToArray() ?? [];
                switch (box.Node.Kind)
                {
                    case NodeKind.ShowInTab:
                        box.Tab = tab(box.Node);
                        break;
                    case NodeKind.StoreInFile:
                        var folder = box.Node.File.Folder.Trim();
                        box.Sink = new FileSink(box.Node.Title, box.Node.File, Path.IsPathFullyQualified(folder) ? folder : Path.Combine(filesFolder, folder));
                        break;
                    case NodeKind.Resend:
                        box.Sink = new ResendSink(box.Node.Title, box.Node.Resend);
                        break;
                    case NodeKind.StoreInDb when box.Node.Database.Kind != DatabaseKind.Local:
                        box.Sink = new DatabaseSink(box.Node.Title, box.Node.Database, filesFolder);
                        break;
                }
            }

            Tabs = _boxes.Where(b => b.Tab != null).Select(b => b.Tab).ToList();
        }

        public Pipeline Pipeline { get; }

        /// <summary>The lists of its Show in tab boxes, in the order of the boxes.</summary>
        public IReadOnlyList<TabOutput> Tabs { get; }

        public bool IsRunning { get; private set; }

        /// <summary>Traces received by its inputs.</summary>
        public long Received => Interlocked.Read(ref _received);

        /// <summary>Traces that went into each box, by its id.</summary>
        public Dictionary<string, long> Counts => _boxes.ToDictionary(b => b.Node.Id, b => Interlocked.Read(ref b.Count));

        /// <summary>A box that does not write or send; empty when all is well.</summary>
        public string Problem =>
            _boxes.Where(b => b.Sink != null).Select(b => b.Sink.Problem ?? (b.Sink.Dropped > 0 ? $"{b.Node.Title}: {b.Sink.Dropped} traces lost, it cannot keep up" : null))
                .FirstOrDefault(p => p != null) ?? string.Empty;

        /// <summary>The ports, in words: "TCP:601 and UDP:514".</summary>
        public string Ports => Describe(Pipeline);

        public static string Describe(Pipeline pipeline) => string.Join(", ", pipeline.Nodes.Where(n => n.Kind == NodeKind.Input)
            .Select(n => $"TCP:{n.Input.TcpPort} and UDP:{n.Input.UdpPort}" + (n.Input.LocalOnly ? " (this computer only)" : "")));

        /// <summary>Opens all the inputs. If one fails, none stays open.</summary>
        public void Start()
        {
            lock (_lock)
            {
                if (IsRunning) return;
                foreach (var box in _boxes) box.Sink?.Start();
                try
                {
                    for (var i = 0; i < _boxes.Length; i++)
                    {
                        if (_boxes[i].Node.Kind != NodeKind.Input) continue;
                        var input = new[] { i };
                        var listener = new SyslogListener();
                        listener.MessageReceived += message => Push(input, message);
                        var options = _boxes[i].Node.Input;
                        _listeners.Add((_boxes[i].Node, listener));
                        try { listener.Start(options.TcpPort, options.UdpPort, options.LocalOnly); }
                        catch (InvalidOperationException ex) when (_boxes.Count(b => b.Node.Kind == NodeKind.Input) > 1)
                        {
                            throw new InvalidOperationException($"{_boxes[i].Node.Title}: {ex.Message}", ex);
                        }
                    }
                }
                catch
                {
                    StopAll();
                    throw;
                }

                IsRunning = true;
            }
        }

        /// <summary>Closes the inputs and writes what the files and servers have waiting.</summary>
        public void Stop()
        {
            lock (_lock)
            {
                StopAll();
                IsRunning = false;
            }
        }

        /// <summary>Takes a trace through the pipeline as if it had arrived at an input.</summary>
        public void Push(string inputId, SyslogMessage message) => Push([Array.FindIndex(_boxes, b => b.Node.Id == inputId)], message);

        /// <summary>
        /// Whether a stored trace would arrive at a box. It fills a tab with the traces of the database that would have
        /// gone to it; the input it came from is not known, so all the inputs are tried.
        /// </summary>
        public bool Reaches(SyslogMessage message, string nodeId)
        {
            var target = Array.FindIndex(_boxes, b => b.Node.Id == nodeId);
            var visited = new HashSet<int>();
            bool Walk(int i)
            {
                if (!visited.Add(i)) return false;
                if (i == target) return true;
                return Passes(_boxes[i], message) && _boxes[i].Next.Any(Walk);
            }

            return target >= 0 && _boxes.Select((b, i) => (b, i)).Where(p => p.b.Node.Kind is NodeKind.Input or NodeKind.Source).Any(p => Walk(p.i));
        }

        /// <summary>An input sends to it straight: every trace arrives.</summary>
        public bool AlwaysReaches(string nodeId) => _boxes.Any(b => b.Node.Kind is NodeKind.Input or NodeKind.Source && b.Next.Any(i => _boxes[i].Node.Id == nodeId));

        /// <summary>The traces of a Source box, newest first. The local one is the database in use: of this application or of a service.</summary>
        public static List<SyslogMessage> ReadSource(DatabaseOptions source, ITraceStore local, string filesFolder, CancellationToken cancellationToken)
        {
            switch (source.Kind)
            {
                case DatabaseKind.Local:
                    return ReadNewest(local.GetMessagesBefore, source.Limit, cancellationToken);
                case DatabaseKind.Csv:
                    // Read as an import into a database of its own, which is deleted after
                    var path = TraceDatabase.Existing(TraceDatabase.PathOf(source, filesFolder), true);
                    var temporary = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"DilanSyslog_{Guid.NewGuid():N}.db");
                    try
                    {
                        using var database = new DatabaseService(temporary);
                        database.Import(path, System.IO.Path.GetFileName(path), cancellationToken);
                        return ReadNewest(database.GetMessagesBefore, source.Limit, cancellationToken);
                    }
                    finally
                    {
                        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                        foreach (var file in new[] { temporary, temporary + "-wal", temporary + "-shm" })
                            try { System.IO.File.Delete(file); } catch (System.IO.IOException) { } // Windows deletes the temporary files later
                    }
                default:
                    using (var database = TraceDatabase.Open(source, filesFolder, true))
                        return ReadNewest((id, count) => database.Read(new TraceFilter { BeforeId = id == long.MaxValue ? null : id }, count), source.Limit, cancellationToken);
            }
        }

        /// <summary>The newest traces, in parts: a long read can be cancelled, and no query takes too long.</summary>
        /// <param name="before">The traces before an id, newest first.</param>
        /// <param name="limit">0 is all of them.</param>
        internal static List<SyslogMessage> ReadNewest(Func<long, int, List<SyslogMessage>> before, int limit, CancellationToken cancellationToken)
        {
            if (limit <= 0) limit = int.MaxValue;
            var traces = new List<SyslogMessage>();
            for (var id = long.MaxValue; traces.Count < limit;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var part = before(id, Math.Min(ReadPart, limit - traces.Count));
                if (part == null || part.Count == 0 || part[^1].Id >= id) break;
                traces.AddRange(part);
                id = part[^1].Id;
            }

            return traces;
        }

        /// <summary>
        /// Runs an analysis: reads each Source and takes its traces through the boxes, oldest first, so the tabs show the
        /// newest above. Source boxes of the same database are read once: a trace of two of them is the same trace.
        /// It returns when the files and databases have everything, or with the first problem of a box.
        /// </summary>
        /// <param name="read">The traces of a Source box, newest first.</param>
        public string RunAnalysis(Func<PipelineNode, IReadOnlyList<SyslogMessage>> read, CancellationToken cancellationToken)
        {
            foreach (var box in _boxes.Where(b => b.Sink != null))
            {
                box.Sink.StopWait = TimeSpan.FromHours(1);
                box.Sink.Start();
            }

            try
            {
                int Limit(int i) => _boxes[i].Node.Database.Limit is > 0 and var limit ? limit : int.MaxValue;
                foreach (var group in Enumerable.Range(0, _boxes.Length).Where(i => _boxes[i].Node.Kind == NodeKind.Source).GroupBy(i => _boxes[i].Node.Database.Key))
                {
                    var sources = group.OrderByDescending(Limit).ToArray();
                    var traces = read(_boxes[sources[0]].Node);
                    for (var t = traces.Count - 1; t >= 0; t--)
                    {
                        if ((t & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                        Push(sources.Length == 1 ? sources : sources.Where(i => t < Limit(i)).ToArray(), traces[t]);
                    }
                }
            }
            finally
            {
                StopAll();
            }

            return Problem;
        }

        private void Push(int[] inputs, SyslogMessage message)
        {
            if (inputs.Contains(-1) || message == null) return;
            Interlocked.Increment(ref _received);
            var visited = _visited ??= [];
            visited.Clear();
            var stored = false;
            foreach (var input in inputs) Walk(input);

            void Walk(int i)
            {
                if (!visited.Add(i)) return;
                var box = _boxes[i];
                Interlocked.Increment(ref box.Count);
                switch (box.Node.Kind)
                {
                    case NodeKind.ShowInTab:
                        box.Tab.Add(message);
                        return;
                    case NodeKind.StoreInDb when box.Sink == null:
                        if (!stored) _store?.Invoke(message);
                        stored = true;
                        return;
                    case NodeKind.StoreInFile or NodeKind.Resend or NodeKind.StoreInDb:
                        box.Sink.Add(message);
                        return;
                }

                if (!Passes(box, message)) return;
                foreach (var next in box.Next) Walk(next);
            }
        }

        private static bool Passes(Box box, SyslogMessage message) => box.Node.Kind switch
        {
            NodeKind.Filter => box.Node.Filter.Match.Test(box.Conditions, message),
            NodeKind.Discard => !box.Node.Filter.Match.Test(box.Conditions, message),
            _ => true
        };

        private void StopAll()
        {
            foreach (var (_, listener) in _listeners) listener.Stop();
            _listeners.Clear();
            foreach (var box in _boxes) box.Sink?.Dispose();
        }

        public void Dispose() => Stop();
    }
}
