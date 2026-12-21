using SyslogHmi.Models;
using SyslogHmi.Extensions;
using System;
using System.Globalization;

namespace SyslogHmi.Services
{
    public sealed class Rfc3164Parser : ISyslogParser
    {
        public SyslogMessage Parse(string rawMessage)
        {
            if (string.IsNullOrWhiteSpace(rawMessage))
                return null;

            if (rawMessage[0] != '<')
                return null;

            var textSpan = rawMessage.AsSpan().Trim();

            if (textSpan.Length < 4)
                return null;

            var priEnd = textSpan.IndexOf('>');
            if (priEnd == -1)
                return null;

            var priSpan = textSpan[1..priEnd];
            if (!int.TryParse(priSpan, out var pri))
                return null;

            if (pri is < 0 or > 191) pri = 13; // user.notice, what the RFC gives to a message without a valid priority (4.3.3)

            var facilityValue = (pri >> 3) & 0x1F;
            var severityValue = pri & 0x07;

            var message = new SyslogMessage
            {
                FullMessage = rawMessage,
                ReceivedTime = DateTime.UtcNow,
                Facility = facilityValue.ToSyslogFacility(),
                Severity = severityValue.ToSyslogSeverity()
            };

            var span = textSpan[(priEnd + 1)..];

            // CHANGED: Changed from 16 to 15. The standard BSD timestamp is exactly 15 characters.
            if (span.Length < 15)
            {
                message.Timestamp = DateTime.UtcNow;
                message.Message = span.ToString();
                return message;
            }

            var timeSpan = span[..15];
            string[] formats = ["MMM dd HH:mm:ss", "MMM  d HH:mm:ss", "MMM d HH:mm:ss"];

            if (!DateTime.TryParseExact(timeSpan, formats, CultureInfo.InvariantCulture, DateTimeStyles.AllowInnerWhite, out var parsedDate))
            {
                // No BSD header: everything after the PRI is the message. Skipping 16 characters here lost the start of the text.
                message.Timestamp = DateTime.UtcNow;
                message.Message = span.ToString();
                return message;
            }

            message.Timestamp = ToUtc(parsedDate, DateTime.Now);

            // Guard against index out of bounds if the string ends exactly after the timestamp
            if (span.Length <= 16)
            {
                return message;
            }

            span = span[16..];

            var spaceIdx = span.IndexOf(' ');
            if (spaceIdx == -1) return message;
            message.Hostname = span[..spaceIdx].ToString();
            span = span[(spaceIdx + 1)..];

            var colonIdx = span.IndexOf(':');
            if (colonIdx != -1)
            {
                var tagSpan = span[..colonIdx];
                var bracketOpen = tagSpan.IndexOf('[');
                var bracketClose = tagSpan.IndexOf(']');

                if (bracketOpen != -1 && bracketClose != -1 && bracketClose > bracketOpen)
                {
                    message.AppName = tagSpan[..bracketOpen].ToString();
                    var pidSpan = tagSpan.Slice(bracketOpen + 1, bracketClose - bracketOpen - 1);
                    if (int.TryParse(pidSpan, out var pid))
                    {
                        message.ProcessId = pid;
                    }
                }
                else
                {
                    message.AppName = tagSpan.ToString();
                }

                if (colonIdx + 1 < span.Length && span[colonIdx + 1] == ' ')
                    message.Message = span[(colonIdx + 2)..].ToString();
                else
                    message.Message = span[(colonIdx + 1)..].ToString();
            }
            else
            {
                message.Message = span.ToString();
            }

            return message;
        }

        /// <summary>
        /// The BSD header has neither year nor time zone: it is taken as local time of the current year, except
        /// around New Year, so a trace of 31 December read on 1 January is not a year ahead.
        /// </summary>
        internal static DateTime ToUtc(DateTime header, DateTime now)
        {
            var year = now.Year;
            if (header.Month == 12 && now.Month == 1) year--;
            else if (header.Month == 1 && now.Month == 12) year++;
            var day = Math.Min(header.Day, DateTime.DaysInMonth(year, header.Month));
            return new DateTime(year, header.Month, day, header.Hour, header.Minute, header.Second, DateTimeKind.Local).ToUniversalTime();
        }
    }
}
