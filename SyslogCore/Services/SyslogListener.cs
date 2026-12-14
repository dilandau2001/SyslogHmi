using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SyslogHmi.Models;

namespace SyslogHmi.Services
{
    /// <summary>Receives syslog messages over TCP and UDP and hands them over already parsed.</summary>
    public sealed class SyslogListener : IDisposable
    {
        /// <summary>TCP clients served at the same time. One more is closed at once.</summary>
        public const int MaxTcpClients = 500;

        private readonly ISyslogParser _parser;
        private TcpListener _tcpListener;
        private UdpClient _udpClient;
        private CancellationTokenSource _stop;
        private int _clients;

        public SyslogListener() : this(new SyslogParser()) { }

        public SyslogListener(ISyslogParser parser) => _parser = parser ?? throw new ArgumentNullException(nameof(parser));

        /// <summary>Raised for each message, from a background thread.</summary>
        public event Action<SyslogMessage> MessageReceived;

        public bool IsRunning => _stop != null;

        /// <summary>Port in use, also when it was asked for port 0 (any free port).</summary>
        public int TcpPort => ((IPEndPoint)_tcpListener.LocalEndpoint).Port;

        /// <summary>Port in use, also when it was asked for port 0 (any free port).</summary>
        public int UdpPort => ((IPEndPoint)_udpClient.Client.LocalEndPoint!).Port;

        /// <param name="localOnly">Listen only to this computer.</param>
        public void Start(int tcpPort, int udpPort, bool localOnly = false)
        {
            if (IsRunning) throw new InvalidOperationException("Listener is already running");

            var address = localOnly ? IPAddress.Loopback : IPAddress.Any;
            _stop = new CancellationTokenSource();
            try
            {
                _tcpListener = new TcpListener(address, tcpPort);
                _tcpListener.Start();
                _udpClient = new UdpClient(new IPEndPoint(address, udpPort));
                _udpClient.Client.ReceiveBufferSize = 4 * 1024 * 1024; // Bursts: what does not fit here is lost
            }
            catch (SocketException ex)
            {
                var port = _udpClient == null && _tcpListener?.Server.IsBound != true ? $"TCP port {tcpPort}" : $"UDP port {udpPort}";
                Stop(); // If only one of the ports failed, the other must not stay open
                throw new InvalidOperationException($"Could not open {port}: {ex.Message}", ex);
            }

            _ = AcceptTcpAsync(_tcpListener, _stop.Token);
            _ = ReceiveUdpAsync(_udpClient, _stop.Token);
        }

        public void Stop()
        {
            _stop?.Cancel();
            _tcpListener?.Stop();
            _udpClient?.Dispose();
            _stop?.Dispose();
            _stop = null;
            _tcpListener = null;
            _udpClient = null;
        }

        private async Task AcceptTcpAsync(TcpListener listener, CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var client = await listener.AcceptTcpClientAsync(stop).ConfigureAwait(false);
                    if (Interlocked.Increment(ref _clients) > MaxTcpClients)
                    {
                        Interlocked.Decrement(ref _clients);
                        client.Dispose();
                        continue;
                    }

                    _ = ReadClientAsync(client, stop);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
                catch (SocketException ex) { Debug.WriteLine($"TCP accept: {ex.Message}"); } // That client left; the next one may work
                catch (InvalidOperationException) { return; } // Stopped
            }
        }

        private async Task ReadClientAsync(TcpClient client, CancellationToken stop)
        {
            try
            {
                using (client)
                {
                    var sender = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                    await foreach (var text in SyslogFrameReader.ReadAsync(client.GetStream(), stop).ConfigureAwait(false))
                        Publish(text, sender);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
                Debug.WriteLine($"TCP client: {ex.Message}");
            }
            finally
            {
                Interlocked.Decrement(ref _clients);
            }
        }

        private async Task ReceiveUdpAsync(UdpClient udp, CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var packet = await udp.ReceiveAsync(stop).ConfigureAwait(false);
                    Publish(Encoding.UTF8.GetString(packet.Buffer), packet.RemoteEndPoint.Address);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
                catch (SocketException ex) { Debug.WriteLine($"UDP receive: {ex.Message}"); } // One bad packet must not end the reception
            }
        }

        private void Publish(string text, IPAddress sender)
        {
            var message = ToMessage(_parser, text, sender);
            if (message != null) MessageReceived?.Invoke(message);
        }

        /// <summary>
        /// Parses a message. A text that is not syslog is also kept, as RFC 3164 says (user facility, notice
        /// severity), and a message without hostname gets the address it came from.
        /// </summary>
        internal static SyslogMessage ToMessage(ISyslogParser parser, string text, IPAddress sender)
        {
            text = text?.TrimEnd('\0', '\r', '\n');
            if (string.IsNullOrWhiteSpace(text)) return null;

            var message = parser.Parse(text) ?? new SyslogMessage
            {
                Timestamp = DateTime.UtcNow,
                Facility = SyslogFacility.User,
                Severity = SyslogSeverity.Notice,
                Message = text,
                FullMessage = text
            };
            if (string.IsNullOrEmpty(message.Hostname) && sender != null) message.Hostname = sender.ToString();
            message.Compact();
            return message;
        }

        public void Dispose() => Stop();
    }
}
