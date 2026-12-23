#nullable disable
using System.Net;
using System.Net.Sockets;
using SyslogHmi.Models;
using SyslogHmi.Services;
using SyslogHmi.ViewModels;

namespace SyslogHmiTests.ViewModels;

/// <summary>A Windows service that only exists in the test.</summary>
internal sealed class FakeService : IServiceManager
{
    public ServiceState State { get; set; }
    public string Obstacle { get; set; }
    public List<InstallRequest> Requests { get; } = [];
    public (bool, string)? Result { get; set; } = (true, "done");
    public string Opened { get; private set; }

    public Task<(bool Done, string Text)?> RunInstallerAsync(InstallRequest request)
    {
        Requests.Add(request);
        if (Result is (true, _)) State = request == null ? ServiceState.NotInstalled : ServiceState.Running;
        return Task.FromResult(Result);
    }

    public void OpenPage(string url) => Opened = url;
}

public class ServiceAndImportTests : DatabaseTest
{
    private readonly SettingsService _settings = new(TestEnvironment.NewPath(".json"));
    private readonly FakeDialogs _dialogs = new() { Answer = true };
    private readonly FakeService _service = new();

    private MainViewModel Main() => new(_settings, Database, _dialogs, _service);

    [Fact]
    public async Task InstallsUpdatesAndRemovesTheService()
    {
        await WindowContext.Enter();
        _settings.Current.StartListeningOnLaunch = true;
        _settings.Current.Pipeline = Pipeline.Simple(TestEnvironment.FreePort(), 514, true, new StorageSettings { KeepDays = 9, ArchiveFolder = @"C:\Mine" });
        var main = Main();
        var view = main.SettingsViewModel.Service;
        Assert.Equal(("Not installed", "Install service"), (view.StateText, view.InstallText));
        Assert.False(view.UninstallCommand.CanExecute(null));

        async Task Expect(string status)
        {
            view.InstallCommand.Execute(null);
            await Wait.Until(() => view.Status.Contains(status) && view.InstallCommand.CanExecute(null), status + " / " + view.Status); // The text comes a moment before the end
        }

        await Expect("Write a password");
        view.Password = "short";
        await Expect("at least 10");
        view.Password = "long enough 1";
        view.Port = 0;
        await Expect("between 1 and 65535");
        view.Port = _settings.Current.Tcp();
        await Expect("same port");
        view.Port = 9000;
        _service.Obstacle = "no runtime";
        await Expect("no runtime");
        _service.Obstacle = null;
        _service.Result = null;
        await Expect("permission");
        Assert.True(main.SettingsViewModel.StartListeningOnLaunch); // Nothing changes if it was not installed
        _service.Result = (true, "done");
        view.Remote = true;
        _settings.Current.In().UdpPort = 5514; // The first input of the live pipeline
        await Expect("done");

        var request = _service.Requests[^1].Settings;
        Assert.Equal((9000, true, 9, 5514, true), (request.Web.Port, request.Web.Remote, request.Limits().KeepDays, request.Udp(), request.In().LocalOnly));
        Assert.Equal("", request.Limits().ArchiveFolder); // Its folder comes apart
        Assert.Equal(@"C:\Mine\Service", _service.Requests[^1].ArchiveFolder);
        Assert.True(PasswordHash.Verify("long enough 1", request.Web.PasswordHash));
        Assert.Equal(("", "Installed and running", "Update service"), (view.Password, view.StateText, view.InstallText));
        Assert.False(main.SettingsViewModel.StartListeningOnLaunch);
        Assert.Equal("", new SettingsService(_settings.Path).Current.Web.PasswordHash); // The password is only in the service

        view.OpenPageCommand.Execute(null);
        Assert.Equal("https://localhost:9000/", _service.Opened);
        view.InstallCommand.Execute(null);
        await Wait.Until(() => _service.Requests.Count == 3 && view.InstallCommand.CanExecute(null), "the update is asked for");
        Assert.Equal("", _service.Requests[^1].Settings.Web.PasswordHash); // Empty: keeps the one it has

        view.UninstallCommand.Execute(null);
        await Wait.Until(() => view.StateText == "Not installed", "it is removed");
        main.Shutdown();
    }

    [Fact]
    public void ThePortsOfTheServiceAreExplained()
    {
        using var busy = new TcpListener(IPAddress.Loopback, 0);
        busy.Start();
        _settings.Current.Ports(((IPEndPoint)busy.LocalEndpoint).Port, TestEnvironment.FreePort());
        var main = Main();
        main.StartListeningCommand.Execute(null);
        Assert.Contains("Could not open TCP port", main.StatusMessage);
        _service.State = ServiceState.Running;
        main.StartListeningCommand.Execute(null);
        Assert.Contains("service is already receiving", main.StatusMessage);
        main.Shutdown();
    }

    [Fact]
    public async Task ImportsAFileAndDeletesItsTraces()
    {
        await WindowContext.Enter();
        Database.SaveMessagesBulk([Trace("received")]);
        var main = Main();
        _dialogs.Import = TestEnvironment.NewPath(".csv");
        File.WriteAllText(_dialogs.Import, "timestamp,message\n2026-01-01 10:00,imported");
        main.ImportCommand.Execute(null);
        await Wait.Until(() => main.StatusMessage.Contains("1 traces imported"), "the import ends");
        Assert.Equal(["imported", "received"], main.Messages.Select(m => m.Message));

        _dialogs.Answer = false;
        main.ImportCommand.Execute(null);
        await Wait.Until(() => _dialogs.Questions.Any(q => q.Contains("already imported")), "it asks before repeating");
        Assert.Equal(2, Database.GetTotalMessageCount());

        _dialogs.Answer = true;
        File.WriteAllText(_dialogs.Import = TestEnvironment.NewPath(".csv"), "nothing\nhere");
        await Wait.Until(() => main.ImportCommand.CanExecute(null), "the command is free");
        main.ImportCommand.Execute(null);
        await Wait.Until(() => main.StatusMessage.Contains("Nothing was imported"), "the problem is told");

        main.LocalDatabase.DeleteImportedCommand.Execute(null);
        await Wait.Until(() => main.Messages.Count == 1, "the list is loaded again");
        Assert.Contains("1 imported traces", main.LocalDatabase.Status);
        main.Shutdown();
    }
}
