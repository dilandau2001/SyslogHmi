using SyslogHmi.Services;

namespace SyslogService;

/// <summary>Receives traces and stores them while the service runs, and applies the retention.</summary>
public sealed class Reception(SettingsService settings, DatabaseService database, RetentionService retention, ILogger<Reception> logger) : BackgroundService
{
    private readonly SyslogListener _listener = new();
    private readonly SyslogQueueManager _queue = new(database, false); // The page reads from the database

    public bool IsListening { get; private set; }

    /// <summary>Traces stored since the service started.</summary>
    public long Received => _queue.SavedCount;

    /// <summary>What keeps the service from receiving or storing; empty when all is well.</summary>
    public string Problem { get; private set; } = "Starting";

    internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        _listener.MessageReceived += _queue.EnqueueMessage;
        _queue.Start();
        EventHandler changed = (_, _) => retention.Ask();
        settings.Changed += changed;
        DeleteTemporaryFiles();
        try
        {
            while (true)
            {
                if (!IsListening) Listen();
                if (IsListening) CheckQueue();
                _ = CleanAsync(); // It can take long, and the reception does not wait for it
                await Task.Delay(IsListening ? TimeSpan.FromSeconds(1) : RetryDelay, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            settings.Changed -= changed;
            _listener.Stop();
            IsListening = false;
            retention.Stop();
            if (!_queue.Stop()) logger.LogError("Some traces could not be saved before stopping");
        }
    }

    /// <summary>Opens the ports. If another program has them, it keeps trying.</summary>
    private void Listen()
    {
        var s = settings.Current;
        try
        {
            _listener.Start(s.TcpPort, s.UdpPort, s.LocalOnly);
            IsListening = true;
            Report(string.Empty);
            logger.LogInformation("Listening on TCP {Tcp} and UDP {Udp}", s.TcpPort, s.UdpPort);
        }
        catch (InvalidOperationException ex)
        {
            Report(ex.Message);
        }
    }

    private void CheckQueue() => Report(
        _queue.DroppedCount > 0 ? $"{_queue.DroppedCount} traces lost: the disk cannot keep up or is failing"
        : _queue.LastError is { } error ? $"The traces are not being saved, trying again: {error}"
        : retention.Problem);

    private async Task CleanAsync()
    {
        if (await retention.RunIfDueAsync(settings.Current.Storage) is not { } report) return;
        if (report.Problem.Length > 0) logger.LogError("{Problem}", report.Problem);
        else if (report.Removed > 0 || report.Deleted > 0)
            logger.LogInformation("{Removed} old traces left the database, in {Archives} files. {Deleted} old files deleted", report.Removed, report.Archives, report.Deleted);
    }

    /// <summary>Files of an import or an export that was cut when the service stopped.</summary>
    private void DeleteTemporaryFiles()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(AppPaths.DataDirectory, "temp_*")) File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Some temporary files could not be deleted");
        }
    }

    private void Report(string problem)
    {
        if (problem == Problem) return;
        Problem = problem;
        if (problem.Length > 0) logger.LogError("{Problem}", problem);
    }
}
