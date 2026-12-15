using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace SyslogService;

/// <summary>Open sessions of the web page. They are in memory: restarting the service closes them.</summary>
public sealed class Sessions(TimeProvider time)
{
    public const string Cookie = "dilan-syslog";
    internal static readonly TimeSpan Life = TimeSpan.FromHours(12);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _open = new();

    public string Open()
    {
        foreach (var (old, end) in _open)
            if (end < time.GetUtcNow()) _open.TryRemove(old, out _);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _open[token] = time.GetUtcNow() + Life;
        return token;
    }

    public bool IsOpen(string token) => token != null && _open.TryGetValue(token, out var end) && end >= time.GetUtcNow();

    public void Close(string token)
    {
        if (token != null) _open.TryRemove(token, out _);
    }
}
