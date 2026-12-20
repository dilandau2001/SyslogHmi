using System.Collections.Generic;
using System.Linq;

namespace SyslogHmi.Models
{
    /// <summary>A field of the trace a rule can look at.</summary>
    public sealed record RuleField(string Property, string Name, string Hint)
    {
        /// <summary>The fields, in the order of the menu.</summary>
        public static IReadOnlyList<RuleField> All { get; } =
        [
            new(nameof(SyslogMessage.Severity), "Severity", "One or several levels, from Emergency to Debug"),
            new(nameof(SyslogMessage.Facility), "Facility", "One or several types of program: Mail, Auth, Local0..."),
            new(nameof(SyslogMessage.Hostname), "Hostname", "Computer or device that sent the trace. Example: web-server-01"),
            new(nameof(SyslogMessage.AppName), "Application", "Program that wrote the trace. Example: nginx"),
            new(nameof(SyslogMessage.Message), "Message", "Text of the trace. Example: connection refused"),
            new(nameof(SyslogMessage.ProcessId), "Process ID", "Number of the process. Example: 1234"),
            new(nameof(SyslogMessage.MessageId), "Message ID", "MSGID field of RFC 5424. Example: ID47"),
            new(nameof(SyslogMessage.FullMessage), "Original text", "The complete line as it was received, with its header"),
            new(nameof(SyslogMessage.Timestamp), "Date", "Day and time the device wrote in the trace, from one minute to another"),
            new(nameof(SyslogMessage.ReceivedTime), "Received", "Day and time the trace arrived here, from one minute to another")
        ];

        /// <summary>It is a date: it is compared with a range.</summary>
        public bool IsDate => Property is nameof(SyslogMessage.Timestamp) or nameof(SyslogMessage.ReceivedTime);

        /// <summary>The name shown for a property.</summary>
        public static string NameOf(string property) => All.FirstOrDefault(f => f.Property == property)?.Name ?? property;
    }
}
