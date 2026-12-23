#nullable disable
using System.Net.Sockets;
using System.Text;
using SyslogHmi.Models;
using SyslogHmi.Services;
using SyslogHmi.ViewModels;

namespace SyslogHmiTests.ViewModels;

public class PipelineEditorTests : DatabaseTest
{
    private readonly SettingsService _settings = new(TestEnvironment.NewPath(".json"));
    private readonly FakeDialogs _dialogs = new() { Answer = true };

    public PipelineEditorTests()
    {
        var s = _settings.Current;
        s.Ports(TestEnvironment.FreePort(), TestEnvironment.FreePort());
    }

    private MainViewModel Main() => new(_settings, Database, _dialogs, new FakeService());

    private static PipelineNodeViewModel Find(PipelineViewModel editor, NodeKind kind) => editor.Nodes.First(n => n.Kind == kind);

    private static Task Until(MainViewModel main, Func<bool> condition, string what) => Wait.Until(() =>
    {
        main.Refresh();
        return condition();
    }, what);

    /// <summary>A file the pipeline is writing, read as other programs do.</summary>
    private static string Shared(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd();
    }

    private async Task SendAsync(int port, params string[] lines)
    {
        using var udp = new UdpClient();
        foreach (var line in lines) await udp.SendAsync(Encoding.UTF8.GetBytes(line), "127.0.0.1", port);
    }

    /// <summary>
    /// The example of the request: an input, a discard filter whose traces go to the list and the database, and a
    /// filter of errors that go to a second tab and to a file.
    /// </summary>
    [Fact]
    public async Task ABranchOfErrorsInItsOwnTabAndFile()
    {
        await WindowContext.Enter();
        Database.SaveMessagesBulk([Trace("stored info"), Trace("stored debug", SyslogSeverity.Debug), Trace("stored error", SyslogSeverity.Error)]);
        var main = Main();
        await main.InitializeAsync();
        var editor = main.PipelineViewModel;
        Assert.Equal("Simple", editor.Name);
        Assert.False(editor.IsDirty);
        Assert.Equal(["Input", "Messages", "Store in DB"], editor.Nodes.Select(n => n.Title));
        Assert.Equal(2, editor.Links.Count);
        Assert.Single(main.TraceTabs);
        Assert.Equal(["Messages", "Pipeline", "Color Rules", "Settings"], main.Pages.Select(p => p.Title));
        Assert.True(main.IsLive);

        // Discard debug between the input and the rest
        var (input, tab, store) = (Find(editor, NodeKind.Input), Find(editor, NodeKind.ShowInTab), Find(editor, NodeKind.StoreInDb));
        editor.SelectedLink = editor.Links[0];
        editor.DeleteCommand.Execute(null);
        editor.SelectedLink = editor.Links[0];
        editor.Delete();
        Assert.Empty(editor.Links);
        Assert.Contains("Messages is not connected: draw an arrow to it", editor.Problems);
        Assert.False(editor.ApplyCommand.CanExecute(null));
        var discard = editor.AddNode(NodeKind.Discard, 200, 100);
        Assert.Equal(discard, editor.SelectedNode);
        Assert.True(discard.IsSelected);
        discard.FilterMenu.First(f => f.Name == "Severity").Command.Execute(null);
        discard.Filters[0].Options.Single(o => o.Name == "Debug").IsChecked = true;
        Assert.Equal("1 condition", discard.Summary);
        Assert.True(editor.Connect(input, discard));
        Assert.True(editor.Connect(discard, tab));
        Assert.True(editor.Connect(discard, store));

        // Errors to their tab and to a file
        var errors = editor.AddNode(NodeKind.Filter, 200, 300);
        Assert.False(errors.FilterMenu.First(f => f.Name == "Hostname").Command.CanExecute(null) == false);
        errors.FilterMenu.First(f => f.Name == "Severity").Command.Execute(null);
        Assert.False(errors.FilterMenu.First(f => f.Name == "Severity").Command.CanExecute(null)); // Only one list of levels
        errors.Filters[0].Options.Single(o => o.Name == "Error").IsChecked = true;
        errors.FilterMenu.First(f => f.Name == "Message").Command.Execute(null);
        errors.RemoveFilterCommand.Execute(errors.Filters[1]);
        var second = editor.AddNode(NodeKind.ShowInTab, 400, 300);
        Assert.Equal("Tab 2", second.Title);
        second.Title = "Errors";
        var file = editor.AddNode(NodeKind.StoreInFile, 400, 400);
        file.FileFolder = TestEnvironment.NewPath("");
        file.FileFormat = FileFormat.Original;
        Assert.False(file.IsTemplate);
        Assert.Contains("syslog-", file.FileExample);
        Assert.True(editor.Connect(input, errors));
        Assert.True(editor.Connect(errors, second));
        Assert.True(editor.Connect(errors, file));

        // What cannot be joined
        Assert.False(editor.Connect(tab, store));
        Assert.Contains("has no output", editor.Status);
        Assert.False(editor.Connect(errors, input));
        Assert.Contains("has no input", editor.Status);
        Assert.False(editor.Connect(errors, second));
        Assert.Equal("They are already joined", editor.Status);
        Assert.False(editor.Connect(discard, input) || editor.Connect(errors, discard) && editor.Connect(discard, errors));
        Assert.Contains("circle", editor.Status);
        editor.SelectedLink = editor.Links.Last();
        editor.Delete(); // The arrow errors → discard
        Assert.False(editor.Connect(errors, errors));

        Assert.Empty(editor.Problems);
        Assert.True(editor.IsDirty);
        editor.Name = "With errors";
        _dialogs.Answer = false;
        await ((AsyncRelayCommand)editor.ApplyCommand).ExecuteAsync(null);
        Assert.Equal("Simple", _settings.Current.Pipeline.Name); // The user said no
        _dialogs.Answer = true;
        await ((AsyncRelayCommand)editor.ApplyCommand).ExecuteAsync(null);
        Assert.Equal("With errors", _settings.Current.Pipeline.Name);
        Assert.Contains("If it is receiving", _dialogs.Questions[^1]);
        Assert.False(editor.IsDirty);
        Assert.StartsWith("TCP", main.PipelineText);

        // Two tabs, each with the stored traces that would have gone to it
        await Until(main, () => main.TraceTabs.Count == 2 && main.Messages.Count == 2, "the tabs are made again");
        Assert.Equal(["Messages", "Errors", "Pipeline", "Color Rules", "Settings"], main.Pages.Select(p => p.Title)); // Each one at the top
        Assert.Equal(["Messages", "Errors"], main.TraceTabs.Select(t => t.Title));
        Assert.Equal(["stored error", "stored info"], main.Messages.Select(m => m.Message));
        Assert.Equal(["stored error"], main.TraceTabs[1].Messages.Select(m => m.Message));

        main.StartListeningCommand.Execute(null);
        Assert.True(main.IsListening, main.StatusMessage);
        Assert.StartsWith("Listening on TCP:", main.StatusMessage);
        await SendAsync(_settings.Current.Udp(), "<15>Oct 11 22:14:15 h app: new debug", "<11>Oct 11 22:14:15 h app: new error", "<14>Oct 11 22:14:15 h app: new info");
        await Until(main, () => main.TotalMessagesReceived == 3 && main.StoredCount == 5, "the traces arrive: " + main.StoredCount);
        Assert.Equal(["new info", "new error", "stored error", "stored info"], main.Messages.Select(m => m.Message));
        Assert.Equal(["new error", "stored error"], main.TraceTabs[1].Messages.Select(m => m.Message));
        await Wait.Until(() => Directory.Exists(file.FileFolder) && Directory.GetFiles(file.FileFolder).Length == 1, "the file is written");
        await Wait.Until(() => Shared(Directory.GetFiles(file.FileFolder)[0]).Contains("<11>Oct 11 22:14:15 h app: new error"), "with the error");
        await editor.RefreshCountsAsync();
        Assert.Equal("3 received", input.CountText);
        Assert.Equal("1 traces", Find(editor, NodeKind.StoreInFile).CountText);

        // Each tab with its own filters, export and search
        var errorTab = main.TraceTabs[1];
        main.SelectedPage = main.Pages.Single(p => p.Tab == errorTab);
        Assert.Equal(errorTab, main.SelectedTraceTab);
        errorTab.FilterViewModel.MessageFilter = "new";
        Assert.Equal(["new error"], errorTab.FilteredMessages.Select(m => m.Message));
        Assert.Equal(4, main.FilteredMessages.Count); // The filters of the other tab do not touch it
        var export = TestEnvironment.NewPath(".log");
        _dialogs.Export = (export, ExportFormat.Text);
        await ((AsyncRelayCommand)errorTab.ExportCommand).ExecuteAsync(null);
        Assert.Equal(["<11>Oct 11 22:14:15 h app: new error"], File.ReadAllLines(export));
        await ((AsyncRelayCommand)errorTab.SearchStoredCommand).ExecuteAsync(null);
        Assert.Contains("new", main.SqlAnalysisViewModel.QueryText);
        Assert.Equal((PipelineMode.Analysis, PageKind.Sql), (main.Mode, main.CurrentPage)); // The stored ones are in Analysis
        main.ShowLiveCommand.Execute(null);
        Assert.Equal(errorTab, main.SelectedTraceTab); // Back where it was
        main.ClearMessagesCommand.Execute(null);
        Assert.Empty(errorTab.Messages);
        Assert.Equal(4, main.Messages.Count); // Only the selected tab

        // Back to the simple way, while it receives: the ports of the top bar again
        editor.SimpleCommand.Execute(null);
        Assert.Equal("Simple", editor.Name);
        await ((AsyncRelayCommand)editor.ApplyCommand).ExecuteAsync(null);
        Assert.Equal("Simple", _settings.Current.Pipeline.Name);
        Assert.Equal(_settings.Current.Udp(), _settings.Current.CurrentPipeline().Nodes[0].Input.UdpPort); // The same ports
        await Until(main, () => main.TraceTabs.Count == 1 && main.IsListening, "one tab again");
        Assert.Equal(main.MainTab, main.SelectedTraceTab);
        main.Shutdown();
    }

    [Fact]
    public async Task APipelineIsSavedAndOpened()
    {
        await WindowContext.Enter();
        var main = Main();
        await main.InitializeAsync();
        var editor = main.PipelineViewModel;
        _dialogs.File = TestEnvironment.NewPath(".pipeline.json");
        editor.Name = "Mine";
        editor.SaveAsCommand.Execute(null);
        Assert.StartsWith("Saved in", editor.Status);
        Assert.Equal("Mine", Pipeline.Load(_dialogs.File).Name);

        editor.SelectedNode = Find(editor, NodeKind.StoreInDb);
        Assert.True(editor.HasSelection);
        editor.DeleteCommand.Execute(null);
        Assert.Equal(2, editor.Nodes.Count);
        Assert.Single(editor.Links);
        editor.RevertCommand.Execute(null);
        Assert.Equal(3, editor.Nodes.Count);
        Assert.False(editor.IsDirty);

        editor.OpenCommand.Execute(null);
        Assert.Equal(("Mine", true), (editor.Name, editor.IsDirty));
        Assert.Contains("Press Apply", editor.Status);
        File.WriteAllText(_dialogs.File, "not json");
        editor.OpenCommand.Execute(null);
        Assert.StartsWith("Could not open", editor.Status);
        _dialogs.File = null;
        editor.OpenCommand.Execute(null); // Cancelled
        _dialogs.File = Path.Combine(TestEnvironment.NewPath(""), "no folder", "x.json");
        editor.SaveAsCommand.Execute(null);
        Assert.StartsWith("Could not save", editor.Status);

        // A file in the editor gets its folder from a window; a second one, another name
        var file = editor.AddNode(NodeKind.StoreInFile, 10, 10);
        _dialogs.Folder = @"C:\Logs";
        editor.ChooseFolderCommand.Execute(null);
        Assert.Equal(@"C:\Logs", file.FileFolder);
        Assert.Equal("syslog-2.log", editor.AddNode(NodeKind.StoreInFile, 10, 10).FileName);
        var other = editor.AddNode(NodeKind.Input, 10, 10);
        Assert.Equal(_settings.Current.Tcp() + 1, other.InputTcp);
        Assert.All(editor.Palette, p => editor.AddCommand.Execute(p.Kind));
        Assert.Contains(editor.Nodes, n => n.IsResend && n.Summary == "UDP ?:514");
        Assert.All(editor.Nodes, n => Assert.NotNull(n.Fill));
        Assert.Contains("Files", editor.FilesHint);
        Assert.StartsWith("Live pipeline of this computer", editor.Title);
        main.Shutdown();
    }

    [Fact]
    public async Task APipelineThatCannotOpenItsPortsSaysWhy()
    {
        await WindowContext.Enter();
        var main = Main();
        await main.InitializeAsync();
        using var taken = new UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, _settings.Current.Udp()));
        var pipeline = Pipeline.Simple(_settings.Current.Tcp(), _settings.Current.Udp(), true);
        pipeline.Name = "taken";
        _settings.Current.Pipeline = pipeline;
        main.StartListeningCommand.Execute(null);
        Assert.False(main.IsListening);
        Assert.Contains("Could not open UDP port", main.StatusMessage);

        _settings.Current.Pipeline = new Pipeline();
        main.StartListeningCommand.Execute(null);
        Assert.StartsWith("The pipeline cannot be used: Add an Input", main.StatusMessage);
        main.Shutdown();
    }
}
