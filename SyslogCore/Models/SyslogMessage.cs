using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using SyslogHmi.Services;

namespace SyslogHmi.Models
{
    /// <summary>
    /// Represents a parsed syslog message with metadata and UI-related visual properties.
    /// Implements INotifyPropertyChanged for the UI to react to visual property updates.
    /// </summary>
    public class SyslogMessage : INotifyPropertyChanged
    {
        /// <summary>
        /// Identifier for this message record (database or in-memory id).
        /// </summary>
        public long Id { get; set; }

        /// <summary>
        /// Original timestamp parsed from the syslog message or assigned on receipt.
        /// </summary>
        public DateTime Timestamp { get; set; }

        /// <summary>
        /// Hostname that sent the message.
        /// </summary>
        public string Hostname { get; set; } = string.Empty;

        /// <summary>
        /// Application or process name extracted from the message.
        /// </summary>
        public string AppName { get; set; } = string.Empty;

        /// <summary>
        /// Process identifier (when available).
        /// </summary>
        public int ProcessId { get; set; }

        /// <summary>
        /// Message identifier (if present in protocol).
        /// </summary>
        public string MessageId { get; set; } = string.Empty;

        /// <summary>
        /// Numeric severity level (0-7).
        /// </summary>
        public SyslogSeverity Severity { get; set; } // 0-7

        /// <summary>
        /// Numeric facility code (0-23).
        /// </summary>
        public SyslogFacility Facility { get; set; } // 0-23

        /// <summary>
        /// Human-friendly severity name (e.g. "Error").
        /// </summary>
        public string SeverityName => Severity.ToString();

        /// <summary>
        /// Human-friendly facility name.
        /// </summary>
        public string FacilityName => Facility.ToString();

        /// <summary>
        /// Short message content.
        /// </summary>
        public string Message { get; set; } = string.Empty;

        /// <summary>
        /// Full original message text.
        /// </summary>
        public string FullMessage
        {
            get => _startsFull ? _full + Message : _full;
            set => (_full, _startsFull) = (value, false);
        }

        private string _full = string.Empty;

        /// <summary>Only the start of the original text is kept: the rest is the message.</summary>
        private bool _startsFull;

        /// <summary>
        /// Takes less memory, about half in a usual trace. Call it once, when the trace is complete: the message cannot
        /// change later.
        /// </summary>
        internal void Compact()
        {
            Hostname = TextPool.Share(Hostname);
            AppName = TextPool.Share(AppName);
            MessageId = TextPool.Share(MessageId);
            Source = TextPool.Share(Source);
            if (_startsFull || string.IsNullOrEmpty(Message) || _full?.EndsWith(Message, StringComparison.Ordinal) != true) return;
            _full = TextPool.Share(_full[..^Message.Length]);
            _startsFull = true;
        }

        /// <summary>
        /// Time the message was received by this application (UTC).
        /// </summary>
        public DateTime ReceivedTime { get; set; }

        // Visual properties that may change after the message is created and therefore need change notifications

        /// <summary>
        /// Background color applied to the message in the UI (friendly name or hex).
        /// </summary>
        public string BackgroundColor
        {
            get;
            set => SetProperty(ref field, value);
        } = "Transparent";

        /// <summary>
        /// Foreground/text color applied to the message in the UI.
        /// </summary>
        public string ForegroundColor
        {
            get;
            set => SetProperty(ref field, value);
        } = "Black";

        /// <summary>The trace is shown in bold.</summary>
        public bool IsBold
        {
            get;
            set => SetProperty(ref field, value);
        }

        /// <summary>The trace is shown in italic.</summary>
        public bool IsItalic
        {
            get;
            set => SetProperty(ref field, value);
        }

        /// <summary>File this trace was imported from; empty if it was received.</summary>
        public string Source { get; set; } = string.Empty;

        /// <summary>
        /// Initializes a new instance of SyslogMessage and sets the ReceivedTime to UtcNow.
        /// </summary>
        public SyslogMessage()
        {
            ReceivedTime = DateTime.UtcNow;
        }

        // -------------------------------------------------------------------------
        // WPF NOTIFICATION: Standard implementation of INotifyPropertyChanged
        // -------------------------------------------------------------------------

        /// <summary>
        /// Occurs when a property value changes. Used by data binding in the UI.
        /// </summary>
        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>
        /// Raises the PropertyChanged event for the specified property name.
        /// </summary>
        protected void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        /// <summary>
        /// Helper to set a backing field and raise PropertyChanged when the value changes.
        /// Returns true when the value actually changed.
        /// </summary>
        protected bool SetProperty<T>(ref T storage, T value, [CallerMemberName] string propertyName = null)
        {
            if (Equals(storage, value)) return false;
            storage = value;
            OnPropertyChanged(propertyName);
            return true;
        }
    }
}
