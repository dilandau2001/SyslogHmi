using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SyslogHmi.Models;

namespace SyslogHmi.Services
{
    /// <summary>
    /// Two queues between the network and the rest: one for the database, written in blocks by its own thread,
    /// and one for the screen, collected by the interface.
    /// </summary>
    public sealed class SyslogQueueManager : IDisposable
    {
        private const int BatchSize = 10_000;

        private readonly Action<IReadOnlyList<SyslogMessage>> _save;
        private readonly int _capacity;
        private readonly bool _forScreen = true;
        private readonly ConcurrentQueue<SyslogMessage> _databaseQueue = new();
        private readonly ConcurrentQueue<SyslogMessage> _uiQueue = new();
        private readonly Lock _stateLock = new();
        private CancellationTokenSource _stop;
        private Task _writer;
        private long _saved;
        private long _dropped;

        /// <param name="database">Where the traces are stored.</param>
        /// <param name="forScreen">Keep them also for <see cref="DequeueUiBatch"/>, which has to be called often.</param>
        public SyslogQueueManager(DatabaseService database, bool forScreen = true) : this(database.SaveMessagesBulk) => _forScreen = forScreen;

        /// <param name="save">Stores one block of traces.</param>
        /// <param name="capacity">Traces waiting at most. It protects the memory if the disk cannot keep up.</param>
        internal SyslogQueueManager(Action<IReadOnlyList<SyslogMessage>> save, int capacity = 1_000_000)
        {
            _save = save;
            _capacity = capacity;
        }

        /// <summary>Traces written to the database since the application started.</summary>
        public long SavedCount => Interlocked.Read(ref _saved);

        /// <summary>Traces lost because the queue was full. Anything other than 0 is shown to the user.</summary>
        public long DroppedCount => Interlocked.Read(ref _dropped);

        /// <summary>Why the last write failed; null when it worked.</summary>
        public string LastError { get; private set; }

        /// <summary>Delay before trying again after a failed write.</summary>
        internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

        public void Start()
        {
            lock (_stateLock)
            {
                if (_writer != null) return;
                _stop = new CancellationTokenSource();
                var token = _stop.Token;
                _writer = Task.Run(() => WriteLoopAsync(token), CancellationToken.None);
            }
        }

        /// <summary>
        /// Stops after writing everything that is waiting. Returns false if it did not finish in time.
        /// </summary>
        public bool Stop(TimeSpan? timeout = null)
        {
            lock (_stateLock)
            {
                if (_writer == null) return _databaseQueue.IsEmpty;
                _stop.Cancel();
                var finished = _writer.Wait(timeout ?? TimeSpan.FromSeconds(15));
                _stop.Dispose();
                _writer = null;
                return finished && _databaseQueue.IsEmpty;
            }
        }

        /// <summary>Entry point of the listener.</summary>
        public void EnqueueMessage(SyslogMessage message)
        {
            if (message == null) return;
            if (_databaseQueue.Count >= _capacity)
            {
                Interlocked.Increment(ref _dropped);
                return;
            }

            _databaseQueue.Enqueue(message);
            if (_forScreen) _uiQueue.Enqueue(message);
        }

        /// <summary>The traces that arrived since the last call, newest first.</summary>
        public List<SyslogMessage> DequeueUiBatch(int max = int.MaxValue)
        {
            var batch = new List<SyslogMessage>();
            while (batch.Count < max && _uiQueue.TryDequeue(out var message)) batch.Add(message);
            batch.Reverse();
            return batch;
        }

        private async Task WriteLoopAsync(CancellationToken stop)
        {
            var batch = new List<SyslogMessage>();
            while (true)
            {
                while (batch.Count < BatchSize && _databaseQueue.TryDequeue(out var message)) batch.Add(message);

                if (batch.Count > 0)
                {
                    try
                    {
                        _save(batch);
                        Interlocked.Add(ref _saved, batch.Count);
                        LastError = null;
                        batch.Clear();
                        continue; // Straight to the next block: there may be more waiting
                    }
                    catch (Exception ex)
                    {
                        // Disk full, file locked... the block is kept and written on the next try
                        LastError = ex.Message;
                        if (stop.IsCancellationRequested)
                        {
                            Interlocked.Add(ref _dropped, batch.Count);
                            return;
                        }
                    }
                }
                else if (stop.IsCancellationRequested) return;

                try { await Task.Delay(batch.Count > 0 ? RetryDelay : TimeSpan.FromMilliseconds(100), stop).ConfigureAwait(false); }
                catch (OperationCanceledException) { /* One more round to write what is left */ }
            }
        }

        /// <summary>Forgets the traces waiting for the screen. Those waiting for the database are still written.</summary>
        public void ClearUiQueue() => _uiQueue.Clear();

        public void Dispose() => Stop();
    }
}
