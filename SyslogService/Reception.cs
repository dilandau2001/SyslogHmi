using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogService;

/// <summary>Runs the pipeline while the service runs: receives, stores, writes files... and applies the retention.</summary>
public sealed class Reception(SettingsService settings, DatabaseService database, RetentionService retention, ILogger<Reception> logger) : BackgroundService
{
    private readonly SyslogQueueManager _queue = new(database, false);
    private readonly Dictionary<string, TabOutput> _tabs = [];
    private readonly Lock _lock = new();
    private PipelineRunner _runner;
    private string _running = string.Empty;
    private long _receivedBefore;

    public bool IsListening { get; private set; }

    /// <summary>Traces received since the service started, by all its pipelines.</summary>
    public long Received => _receivedBefore + (_runner?.Received ?? 0);

    /// <summary>What keeps the service from receiving or storing; empty when all is well.</summary>
    public string Problem { get; private set; } = "Starting";

    /// <summary>The pipeline in use; the one of the settings until it starts.</summary>
    public Pipeline Pipeline => _runner?.Pipeline ?? settings.Current.CurrentPipeline();

    /// <summary>The live tabs, for the page and the windows connected to the service.</summary>
    public IReadOnlyList<TabOutput> Tabs => _runner?.Tabs ?? [];

    public Dictionary<string, long> Counts => _runner?.Counts ?? [];

    /// <summary>Folder of the boxes that store in files.</summary>
    public static string FilesFolder => Path.Combine(AppPaths.DataDirectory, "Files");

    internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        _queue.Start();
        EventHandler changed = (_, _) => retention.Ask();
        settings.Changed += changed;
        DeleteTemporaryFiles();
        try
        {
            while (true)
            {
                if (settings.Current.CurrentPipeline().ToJson() != _running) Restart();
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
            StopRunner();
            retention.Stop();
            if (!_queue.Stop()) logger.LogError("Some traces could not be saved before stopping");
        }
    }

    /// <summary>The pipeline changed: the old one stops and the new one opens its ports.</summary>
    private void Restart()
    {
        if (_runner != null) logger.LogInformation("The pipeline changed: {Ports}", PipelineRunner.Describe(settings.Current.CurrentPipeline()));
        StopRunner();
    }

    private void StopRunner()
    {
        lock (_lock)
        {
            if (_runner == null) return;
            _runner.Stop();
            _receivedBefore += _runner.Received;
            _runner = null;
            IsListening = false;
        }
    }

    /// <summary>Opens the ports. If another program has them, it keeps trying.</summary>
    private void Listen()
    {
        var pipeline = settings.Current.CurrentPipeline().Clone();
        _running = pipeline.ToJson();
        if (pipeline.Check(true) is { Count: > 0 } problems)
        {
            Report("The pipeline cannot be used: " + string.Join("; ", problems));
            return;
        }

        var fresh = new List<TabOutput>();
        var runner = new PipelineRunner(pipeline, _queue.EnqueueMessage, node => Tab(node, fresh), FilesFolder);
        try
        {
            runner.Start();
        }
        catch (InvalidOperationException ex)
        {
            runner.Dispose();
            Report(ex.Message);
            return;
        }

        lock (_lock)
        {
            _runner = runner;
            IsListening = true;
            foreach (var id in _tabs.Keys.Except(runner.Tabs.Select(t => t.NodeId)).ToList()) _tabs.Remove(id);
        }

        Report(string.Empty);
        logger.LogInformation("Listening on {Ports}", runner.Ports);
        foreach (var tab in fresh) Fill(runner, tab);
    }

    /// <summary>The same list for the same box: the windows that show it do not lose it when the pipeline changes.</summary>
    private TabOutput Tab(PipelineNode node, List<TabOutput> fresh)
    {
        lock (_lock)
        {
            if (_tabs.TryGetValue(node.Id, out var tab))
            {
                tab.Title = node.Title;
                tab.Resize(node.Tab.KeepInService);
                return tab;
            }

            tab = _tabs[node.Id] = new TabOutput(node.Id, node.Title, node.Tab.KeepInService);
            fresh.Add(tab);
            return tab;
        }
    }

    /// <summary>The tabs start again with the stored traces: after an import, or after deleting the imported ones.</summary>
    public void Refill()
    {
        if (_runner is not { } runner) return;
        foreach (var tab in runner.Tabs) Fill(runner, tab);
    }

    /// <summary>A new tab starts with the stored traces that would have gone to it.</summary>
    private void Fill(PipelineRunner runner, TabOutput tab)
    {
        try
        {
            var stored = database.GetLastMessages(tab.Capacity);
            tab.Reset(stored.Where(m => runner.Reaches(m, tab.NodeId)).Reverse().ToList(), stored.Count > 0 ? stored[0].Id : 0);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            logger.LogWarning(ex, "The tab {Tab} starts empty", tab.Title);
        }
    }

    private void CheckQueue() => Report(
        _queue.DroppedCount > 0 ? $"{_queue.DroppedCount} traces lost: the disk cannot keep up or is failing"
        : _queue.LastError is { } error ? $"The traces are not being saved, trying again: {error}"
        : _runner?.Problem is { Length: > 0 } box ? box
        : retention.Problem);

    private async Task CleanAsync()
    {
        if (await retention.RunIfDueAsync(settings.Current.LocalStorage) is not { } report) return;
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
