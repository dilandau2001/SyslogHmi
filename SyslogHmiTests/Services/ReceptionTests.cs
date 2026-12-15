#nullable disable
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogHmiTests.Services;

public class SyslogFrameReaderTests
{
    private static async Task<List<string>> Read(string text)
    {
        var result = new List<string>();
        await foreach (var message in SyslogFrameReader.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)))) result.Add(message);
        return result;
    }

    [Fact]
    public async Task LinesAreSeparateMessages() => Assert.Equal(["<13>a", "<13>b", "<13>c"], await Read("<13>a\r\n\n<13>b\n<13>c"));

    [Fact]
    public async Task CountedMessagesMayHaveLineBreaks() => Assert.Equal(["<13>a\nb", "<14>c"], await Read("7 <13>a\nb5 <14>c"));

    [Fact]
    public async Task LineThatStartsWithANumberIsALine() => Assert.Equal(["2026 started", "42", "7x"], await Read("2026 started\n42\n7x\n"));

    [Fact]
    public async Task HugeMessageIsCut()
    {
        var messages = await Read(new string('x', SyslogFrameReader.MaxMessageBytes + 5_000) + "\nnext");
        Assert.Equal(SyslogFrameReader.MaxMessageBytes, messages[0].Length);
        Assert.Equal("next", messages[1]);
    }
}

public class SyslogListenerTests
{
    [Fact]
    public async Task ReceivesByTcpAndUdp()
    {
        using var listener = new SyslogListener();
        var received = new ConcurrentQueue<SyslogMessage>();
        listener.MessageReceived += received.Enqueue;
        listener.Start(0, 0, true);
        Assert.Throws<InvalidOperationException>(() => listener.Start(0, 0, true));

        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, listener.TcpPort);
            await tcp.GetStream().WriteAsync("<13>by tcp\n"u8.ToArray());
        }

        using (var udp = new UdpClient()) await udp.SendAsync("not syslog"u8.ToArray(), new IPEndPoint(IPAddress.Loopback, listener.UdpPort));

        await Wait.Until(() => received.Count == 2, "both traces arrive");
        Assert.Contains(received, m => m.Message == "by tcp" && m.Hostname == "127.0.0.1");
        Assert.Contains(received, m => m.Message == "not syslog" && m.Severity == SyslogSeverity.Notice);
        listener.Stop();
        Assert.False(listener.IsRunning);
    }

    [Fact]
    public void WhenUdpPortIsTakenTheTcpPortIsReleased()
    {
        using var taken = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var tcpPort = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        using var listener = new SyslogListener();

        var error = Assert.Throws<InvalidOperationException>(() => listener.Start(tcpPort, ((IPEndPoint)taken.Client.LocalEndPoint!).Port, true));

        Assert.Contains("UDP", error.Message);
        Assert.False(listener.IsRunning);
        free = new TcpListener(IPAddress.Loopback, tcpPort);
        free.Start();
        free.Stop();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SenderWritesTracesTheListenerUnderstands(bool rfc5424)
    {
        using var listener = new SyslogListener();
        var received = new ConcurrentQueue<SyslogMessage>();
        listener.MessageReceived += received.Enqueue;
        listener.Start(0, 0, true);

        for (var i = 0; i < 20; i++) new SyslogMessageSender().SendRandomSyslogMessage("127.0.0.1", listener.UdpPort, rfc5424);
        await new SyslogMessageSender().SendRandomSyslogMessageAsync("127.0.0.1", listener.UdpPort);

        await Wait.Until(() => received.Count == 21, "the traces arrive");
        Assert.All(received, m =>
        {
            Assert.NotEqual(-1, (int)m.Severity);
            Assert.NotEmpty(m.AppName);
            Assert.True((DateTime.UtcNow - m.Timestamp).Duration() < TimeSpan.FromMinutes(1), m.FullMessage);
        });
    }

    [Theory]
    [InlineData(12, 31, 2027, 1, 1, 2026)]
    [InlineData(1, 1, 2026, 12, 31, 2027)]
    [InlineData(6, 10, 2026, 7, 1, 2026)]
    public void YearIsRightAroundNewYear(int month, int day, int nowYear, int nowMonth, int nowDay, int expected)
    {
        var date = Rfc3164Parser.ToUtc(new DateTime(2000, month, day, 12, 0, 0), new DateTime(nowYear, nowMonth, nowDay, 12, 0, 0));
        Assert.Equal(expected, date.ToLocalTime().Year);
    }
}
