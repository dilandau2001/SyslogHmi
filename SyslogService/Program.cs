using SyslogHmi.Services;
using SyslogService;

// Without another folder, the service keeps its data apart from the users
if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(AppPaths.OverrideVariable)))
    Environment.SetEnvironmentVariable(AppPaths.OverrideVariable, ServiceInfo.DataDirectory);

switch (args.FirstOrDefault())
{
    case "run":
        return await RunAsync();
    case "install" or "uninstall":
        return Installer.Run(args);
    default:
        Console.WriteLine("""
            DilanSyslogHmi service: receives syslog traces and shows them in a web page.

              install     Installs or updates the service. Asks for the password of the web page.
                --web-port N    Port of the web page (8514)
                --tcp N         Syslog port over TCP (601)
                --udp N         Syslog port over UDP (514)
                --days N        Days to keep the traces; 0 keeps them for ever (0)
                --max-mb N      Largest size of the database in MB; 0 for no limit (0)
                --archive DIR   Folder for the files with the old traces
                --remote        Lets other computers open the web page, encrypted
                --local-only    Receives traces only from this computer
              uninstall   Removes the service. The stored traces stay.
              run         Runs it in this window, without installing it.

            install and uninstall need a window opened as administrator.
            """);
        return args.Length == 0 ? 0 : 1;
}

static async Task<int> RunAsync()
{
    var settings = new SettingsService();
    if (settings.Current.Web.PasswordHash.Length == 0)
    {
        Console.Error.WriteLine($"There is no password for the web page in {AppPaths.DataDirectory}. Install the service first.");
        return 1;
    }

    await using var database = new DatabaseService();
    await using var app = WebServer.Create(settings, database);
    await app.RunAsync();
    return 0;
}
