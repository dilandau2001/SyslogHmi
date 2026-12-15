using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace SyslogHmi.Services
{
    /// <summary>
    /// Splits a TCP stream in messages with the two framings of RFC 6587: one message per line, and octet
    /// counting ("57 &lt;34&gt;1 ..."), which rsyslog and syslog-ng also use and may contain line breaks.
    /// </summary>
    public static class SyslogFrameReader
    {
        /// <summary>Longest message accepted. The rest is cut, so one client cannot fill the memory.</summary>
        public const int MaxMessageBytes = 64 * 1024;

        public static async IAsyncEnumerable<string> ReadAsync(Stream stream, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var chunk = ArrayPool<byte>.Shared.Rent(8192);
            var message = new MemoryStream();
            try
            {
                long length = 0;       // Octet counting: digits read so far, then bytes left
                var state = State.Start;
                int read;
                while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    for (var i = 0; i < read; i++)
                    {
                        var value = chunk[i];
                        switch (state)
                        {
                            case State.Start when value is (byte)'\n' or (byte)'\r' or 0:
                                break;
                            case State.Start when value is >= (byte)'1' and <= (byte)'9':
                                state = State.Length;
                                length = value - '0';
                                message.WriteByte(value);
                                break;
                            case State.Start:
                                state = State.Line;
                                Append(message, value);
                                break;

                            case State.Length when value is >= (byte)'0' and <= (byte)'9' && message.Length < 9:
                                length = length * 10 + value - '0';
                                message.WriteByte(value);
                                break;
                            case State.Length when value == (byte)' ':
                                state = State.Counted;
                                message.SetLength(0);
                                break;
                            case State.Length: // It was a line that starts with a number
                                state = State.Line;
                                goto case State.Line;

                            case State.Counted:
                                // "2026 started" is a line, not a message of 2026 bytes: a counted message starts with its PRI
                                if (message.Length == 0 && value != (byte)'<')
                                {
                                    message.Write(Encoding.ASCII.GetBytes(length + " "));
                                    state = State.Line;
                                    goto case State.Line;
                                }

                                Append(message, value);
                                if (--length == 0)
                                {
                                    yield return Take(message);
                                    state = State.Start;
                                }

                                break;

                            case State.Line:
                                if (value is (byte)'\n' or 0)
                                {
                                    yield return Take(message);
                                    state = State.Start;
                                }
                                else Append(message, value);

                                break;
                        }
                    }
                }

                if (message.Length > 0) yield return Take(message);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }
        }

        private enum State { Start, Length, Counted, Line }

        private static void Append(MemoryStream message, byte value)
        {
            if (message.Length < MaxMessageBytes) message.WriteByte(value);
        }

        private static string Take(MemoryStream message)
        {
            var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length).TrimEnd('\r', '\n');
            message.SetLength(0);
            return text;
        }
    }
}
