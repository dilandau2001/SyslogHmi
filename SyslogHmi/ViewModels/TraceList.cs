using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using SyslogHmi.Models;

namespace SyslogHmi.ViewModels
{
    /// <summary>
    /// Traces, newest first. It is a circular buffer: adding on top and removing the oldest ones costs the same
    /// with a hundred traces as with a million.
    /// </summary>
    public sealed class TraceList : IReadOnlyList<SyslogMessage>, INotifyPropertyChanged
    {
        private SyslogMessage[] _items = new SyslogMessage[16]; // Its length is a power of 2
        private int _newest;

        public event PropertyChangedEventHandler PropertyChanged;

        public int Count { get; private set; }

        public SyslogMessage this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count, nameof(index));
                return _items[(_newest + index) & (_items.Length - 1)];
            }
        }

        /// <summary>Adds traces on top, newest first.</summary>
        public void Prepend(IReadOnlyList<SyslogMessage> traces)
        {
            Reserve(traces.Count);
            _newest = (_newest - traces.Count) & (_items.Length - 1);
            for (var i = 0; i < traces.Count; i++) _items[(_newest + i) & (_items.Length - 1)] = traces[i];
            SetCount(Count + traces.Count);
        }

        /// <summary>Adds traces older than the ones it has, newest first.</summary>
        public void Append(IReadOnlyList<SyslogMessage> traces)
        {
            Reserve(traces.Count);
            for (var i = 0; i < traces.Count; i++) _items[(_newest + Count + i) & (_items.Length - 1)] = traces[i];
            SetCount(Count + traces.Count);
        }

        /// <summary>Removes the oldest traces until there are at most these.</summary>
        public void TrimTo(int max)
        {
            for (var i = max; i < Count; i++) _items[(_newest + i) & (_items.Length - 1)] = null;
            SetCount(Math.Min(Count, max));
        }

        public void Clear() => ReplaceAll([]);

        public void ReplaceAll(IReadOnlyList<SyslogMessage> traces)
        {
            _items = new SyslogMessage[16];
            (_newest, var before, Count) = (0, Count, 0);
            Reserve(traces.Count);
            for (var i = 0; i < traces.Count; i++) _items[i] = traces[i];
            Count = before;
            SetCount(traces.Count);
        }

        /// <summary>Position of this very trace; -1 if it is not here.</summary>
        public int IndexOf(SyslogMessage trace)
        {
            if (trace == null) return -1;
            for (var i = 0; i < Count; i++)
                if (ReferenceEquals(_items[(_newest + i) & (_items.Length - 1)], trace)) return i;
            return -1;
        }

        private void Reserve(int more)
        {
            if (Count + more <= _items.Length) return;
            var items = new SyslogMessage[System.Numerics.BitOperations.RoundUpToPowerOf2((uint)(Count + more))];
            for (var i = 0; i < Count; i++) items[i] = this[i];
            (_items, _newest) = (items, 0);
        }

        private void SetCount(int count)
        {
            if (Count == count) return;
            Count = count;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
        }

        public IEnumerator<SyslogMessage> GetEnumerator()
        {
            for (var i = 0; i < Count; i++) yield return this[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>A row of the grid: a place in the list, with the trace that is there now.</summary>
    public sealed class TraceRow(TraceRows owner, int index) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        public int Index { get; } = index;
        public SyslogMessage Trace { get; private set; }
        internal TraceRows Owner { get; } = owner;

        /// <summary>The grid is showing this row.</summary>
        internal bool InUse => PropertyChanged != null;

        internal void Show(SyslogMessage trace)
        {
            if (ReferenceEquals(Trace, trace)) return;
            Trace = trace;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Trace)));
        }

        // Rows are created when the grid asks for them, so two objects can be the same place
        public override bool Equals(object obj) => obj is TraceRow row && row.Index == Index && row.Owner == Owner;
        public override int GetHashCode() => Index;
    }

    /// <summary>
    /// What the grid shows of a <see cref="TraceList"/>. The rows are places, not traces: when new traces arrive the
    /// grid keeps its rows and only the few on screen change their content. Telling the grid that everything moved,
    /// as usual, makes it build them again, some 150 ms each time.
    /// </summary>
    /// <param name="paint">Gives a trace the colors of its rule. Only called for the rows on screen.</param>
    public sealed class TraceRows(TraceList list, Action<IReadOnlyList<SyslogMessage>> paint) : IList, INotifyCollectionChanged
    {
        private const int FewRows = 200;
        private const int FewChanges = 50;
        private readonly Dictionary<int, TraceRow> _rows = [];

        public event NotifyCollectionChangedEventHandler CollectionChanged;

        /// <summary>Rows the grid knows about. See <see cref="Update"/>.</summary>
        public int Count { get; private set; }

        public TraceRow this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count, nameof(index));
                if (_rows.TryGetValue(index, out var row)) return row;
                if (_rows.Count > 1_000) RemoveUnused();
                row = new TraceRow(this, index);
                Fill(row);
                return _rows[index] = row;
            }
        }

        /// <summary>Shows what the list has now.</summary>
        /// <param name="exact">
        /// Tell the grid the exact number of rows. Otherwise, with many traces, it waits until they have grown by 5%: while
        /// the newest ones are followed the only difference is a little of the scroll bar.
        /// </param>
        public void Update(bool exact)
        {
            foreach (var row in _rows.Values.Where(r => r.Index < list.Count).ToList()) Fill(row);

            var grown = list.Count - Count;
            if (grown == 0 || (!exact && grown > 0 && Count >= FewRows && grown < Count / 20)) return;
            if (grown is > 0 and <= FewChanges)
            {
                for (var i = 0; i < grown; i++)
                {
                    var index = Count++;
                    CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, this[index], index));
                }

                return;
            }

            Count = list.Count;
            _rows.Clear();
            CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }

        /// <summary>The color rules have changed.</summary>
        public void Repaint()
        {
            RemoveUnused();
            foreach (var row in _rows.Values) paint([row.Trace]);
        }

        private void Fill(TraceRow row)
        {
            var trace = list[row.Index];
            if (ReferenceEquals(row.Trace, trace)) return;
            paint([trace]);
            row.Show(trace);
        }

        private void RemoveUnused()
        {
            foreach (var index in _rows.Where(r => !r.Value.InUse).Select(r => r.Key).ToList()) _rows.Remove(index);
        }

        public int IndexOf(object value) => value is TraceRow row && row.Owner == this && row.Index < Count ? row.Index : -1;
        public bool Contains(object value) => IndexOf(value) >= 0;

        public IEnumerator GetEnumerator()
        {
            for (var i = 0; i < Count; i++) yield return this[i];
        }

        public void CopyTo(Array array, int index)
        {
            for (var i = 0; i < Count; i++) array.SetValue(this[i], index + i);
        }

        public bool IsFixedSize => false;
        public bool IsReadOnly => true;
        public bool IsSynchronized => false;
        public object SyncRoot => this;
        object IList.this[int index] { get => this[index]; set => throw new NotSupportedException(); }
        int IList.Add(object value) => throw new NotSupportedException();
        void IList.Clear() => throw new NotSupportedException();
        void IList.Insert(int index, object value) => throw new NotSupportedException();
        void IList.Remove(object value) => throw new NotSupportedException();
        void IList.RemoveAt(int index) => throw new NotSupportedException();
    }
}
