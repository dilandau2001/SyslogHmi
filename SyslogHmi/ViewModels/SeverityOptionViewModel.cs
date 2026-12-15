using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using SyslogHmi.Models;

namespace SyslogHmi.ViewModels
{
    /// <summary>
    /// A severity or a facility that can be checked.
    /// </summary>
    public class SeverityOptionViewModel : ViewModelBase
    {
        private static readonly Dictionary<SyslogSeverity, string> SeverityHints = new()
        {
            [SyslogSeverity.Emergency] = "the system cannot be used",
            [SyslogSeverity.Alert] = "something has to be done at once",
            [SyslogSeverity.Critical] = "critical condition",
            [SyslogSeverity.Error] = "error condition",
            [SyslogSeverity.Warning] = "warning condition",
            [SyslogSeverity.Notice] = "normal, but worth knowing",
            [SyslogSeverity.Info] = "information",
            [SyslogSeverity.Debug] = "details for developers",
            [SyslogSeverity.Unknown] = "the trace did not say it"
        };

        private static readonly Dictionary<SyslogFacility, string> FacilityHints = new()
        {
            [SyslogFacility.Kernel] = "kernel messages",
            [SyslogFacility.User] = "user programs",
            [SyslogFacility.Mail] = "mail system",
            [SyslogFacility.Daemon] = "system services",
            [SyslogFacility.Auth] = "logins and security",
            [SyslogFacility.Syslog] = "the syslog service itself",
            [SyslogFacility.Lpr] = "printers",
            [SyslogFacility.News] = "network news",
            [SyslogFacility.Uucp] = "UUCP",
            [SyslogFacility.Cron] = "scheduled tasks",
            [SyslogFacility.AuthPriv] = "private logins and security",
            [SyslogFacility.Ftp] = "FTP service",
            [SyslogFacility.Ntp] = "time synchronization",
            [SyslogFacility.LogAudit] = "audit log",
            [SyslogFacility.LogAlert] = "log alerts",
            [SyslogFacility.ClockDaemon] = "clock service",
            [SyslogFacility.Unknown] = "the trace did not say it"
        };

        /// <summary>Name shown, such as "Warning" or "Local0".</summary>
        public string Name { get; init; } = string.Empty;

        /// <summary>Number in the syslog protocol; -1 for unknown.</summary>
        public int Tag { get; init; }

        /// <summary>Number and meaning, for the tooltip.</summary>
        public string Hint { get; init; } = string.Empty;

        public bool IsChecked { get; set => SetProperty(ref field, value); }

        /// <summary>The severities, from worst to least important.</summary>
        public static ObservableCollection<SeverityOptionViewModel> Severities(bool isChecked) =>
            Create<SyslogSeverity>(isChecked, value => SeverityHints[value]);

        /// <summary>The facilities, by number.</summary>
        public static ObservableCollection<SeverityOptionViewModel> Facilities(bool isChecked) =>
            Create<SyslogFacility>(isChecked, value => FacilityHints.GetValueOrDefault(value, "for local use, its meaning depends on your devices"));

        private static ObservableCollection<SeverityOptionViewModel> Create<T>(bool isChecked, Func<T, string> hint) where T : struct, Enum =>
            new(Enum.GetValues<T>().Select(value => (Value: value, Tag: Convert.ToInt32(value)))
                .OrderBy(o => o.Tag < 0 ? int.MaxValue : o.Tag)
                .Select(o => new SeverityOptionViewModel
                {
                    Name = o.Value.ToString(),
                    Tag = o.Tag,
                    Hint = (o.Tag < 0 ? "" : o.Tag + ": ") + hint(o.Value),
                    IsChecked = isChecked
                }));
    }
}
