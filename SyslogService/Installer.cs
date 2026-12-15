using System.Diagnostics;
using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogService;

/// <summary>Installs the service in Windows and removes it. Needs an administrator.</summary>
public static class Installer
{
    private const string FirewallRule = ServiceInfo.DisplayName;

    /// <summary>The service runs from here: a folder that only administrators can change.</summary>
    private static string ProgramDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DilanSyslogHmi", "Service");

    public static int Run(string[] args)
    {
        string file = null;
        try
        {
            // The application leaves its request in this file and reads the outcome from it
            file = Option(args, "--request");
            using (var identity = WindowsIdentity.GetCurrent())
                if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                    throw new InvalidOperationException("Administrator rights are needed.");

            Report(file, args[0] == "uninstall" ? Uninstall()
                : Install(file != null ? JsonSerializer.Deserialize<InstallRequest>(File.ReadAllText(file)) : FromArguments(args, AskPassword)));
            return 0;
        }
        catch (Exception ex)
        {
            Report(file, ex.Message);
            return 1;
        }
    }

    private static void Report(string file, string text)
    {
        Console.WriteLine(text);
        if (file != null) File.WriteAllText(file, text);
    }

    private static string Install(InstallRequest request)
    {
        var settings = SettingsService.Sanitize(request.Settings);
        if (request.ArchiveFolder != null) CheckArchiveFolder(request.ArchiveFolder);
        var settingsFile = Path.Combine(ServiceInfo.DataDirectory, "settings.json");
        var isNew = !File.Exists(settingsFile);
        var stored = new SettingsService(settingsFile);
        if (string.IsNullOrEmpty(settings.Web.PasswordHash)) settings.Web.PasswordHash = stored.Current.Web.PasswordHash;
        if (string.IsNullOrEmpty(settings.Web.PasswordHash)) throw new InvalidOperationException("Write a password for the web page.");

        var installed = IsInstalled();
        if (installed) Stop();
        CopyProgram();
        var executable = Path.Combine(ProgramDirectory, ServiceInfo.Executable);
        foreach (var command in ServiceCommands(executable, installed)) Run("sc.exe", command);
        ProtectData();

        Copy(request, settings, stored.Current, isNew);
        if (stored.Current.LocalStorage.ArchiveFolder is { Length: > 0 } archives) LetServiceWrite(archives);
        stored.Save();
        if (request.RulesFrom != null && File.Exists(request.RulesFrom)) CopyRules(request.RulesFrom, Path.Combine(ServiceInfo.DataDirectory, "syslog_messages.db"));

        Run("netsh.exe", RemoveFirewallRule, false);
        if (NeedsFirewall(settings)) Run("netsh.exe", AddFirewallRule(executable));
        if (!EventLog.SourceExists(ServiceInfo.Name)) EventLog.CreateEventSource(ServiceInfo.Name, "Application");

        using var service = new ServiceController(ServiceInfo.Name);
        service.Start();
        try
        {
            service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            throw new InvalidOperationException("The service is installed but it did not start. The reason is in the Windows event log, in Application.");
        }

        return $"The service is running. Its web page is {ServiceInfo.Url(settings.Web)}";
    }

    private static string Uninstall()
    {
        if (!IsInstalled()) return "The service is not installed";
        Stop();
        Run("sc.exe", ["delete", ServiceInfo.Name]);
        Run("netsh.exe", RemoveFirewallRule, false);
        if (EventLog.SourceExists(ServiceInfo.Name)) EventLog.DeleteEventSource(ServiceInfo.Name);
        try
        {
            Directory.Delete(ProgramDirectory, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"The service was removed, but these files have to be deleted by hand: {ProgramDirectory}";
        }

        return $"The service was removed. Its traces are still in {ServiceInfo.DataDirectory}";
    }

    /// <summary>Only what the service uses: the rest of the settings belong to the application.</summary>
    internal static void Copy(InstallRequest request, AppSettings from, AppSettings to, bool isNew)
    {
        // A new service starts with the pipeline it is given; later it is changed from the application connected to it
        if (isNew) to.Pipeline = from.CurrentPipeline().Clone();
        if (to.CurrentPipeline().LocalDatabase?.Database is { } local)
        {
            var storage = local.Storage;
            storage.KeepDays = request.KeepDays ?? storage.KeepDays;
            storage.MaxSizeMb = request.MaxSizeMb ?? storage.MaxSizeMb;
            storage.ArchiveFolder = request.ArchiveFolder ?? (isNew ? "" : storage.ArchiveFolder);
            local.Storage = storage.Sanitized();
        }

        to.Web = from.Web;
    }

    /// <summary>Copies the color rules if the service has none.</summary>
    internal static int CopyRules(string from, string to)
    {
        using var target = new DatabaseService(to);
        if (target.GetAllColorRules().Count > 0) return 0;
        using var source = new DatabaseService(from);
        var rules = source.GetAllColorRules();
        foreach (var rule in rules)
        {
            rule.Id = 0;
            target.SaveColorRule(rule);
        }

        return rules.Count;
    }

    internal static IEnumerable<string[]> ServiceCommands(string executable, bool installed)
    {
        yield return [installed ? "config" : "create", ServiceInfo.Name, "binPath=", $"\"{executable}\" run", "start=", "auto", "obj=", ServiceInfo.Account, "DisplayName=", ServiceInfo.DisplayName];
        yield return ["description", ServiceInfo.Name, "Receives and stores syslog traces, and shows them in a web page."];
        yield return ["failure", ServiceInfo.Name, "reset=", "86400", "actions=", "restart/10000/restart/60000/restart/60000"];
    }

    /// <summary>Windows does not ask to open the firewall for a service, so the installer does it, but only if something comes from outside.</summary>
    internal static bool NeedsFirewall(AppSettings settings) =>
        settings.CurrentPipeline().Nodes.Any(n => n.Kind == NodeKind.Input && !n.Input.LocalOnly) || settings.Web.Remote;

    /// <summary>Not in public networks, such as the one of a hotel.</summary>
    internal static string[] AddFirewallRule(string executable) =>
        ["advfirewall", "firewall", "add", "rule", $"name={FirewallRule}", "dir=in", "action=allow", $"program={executable}", "profile=private,domain"];

    private static string[] RemoveFirewallRule => ["advfirewall", "firewall", "delete", "rule", $"name={FirewallRule}"];

    private static bool IsInstalled() => ServiceController.GetServices().Any(s => s.ServiceName == ServiceInfo.Name);

    private static void Stop()
    {
        using var service = new ServiceController(ServiceInfo.Name);
        if (service.Status == ServiceControllerStatus.Stopped) return;
        if (service.Status != ServiceControllerStatus.StopPending) service.Stop();
        service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(40));
    }

    private static void CopyProgram()
    {
        var source = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        if (source.Equals(ProgramDirectory, StringComparison.OrdinalIgnoreCase)) return;
        if (Directory.Exists(ProgramDirectory)) Directory.Delete(ProgramDirectory, true);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(ProgramDirectory, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    /// <summary>The traces can have private data: only administrators and the service can read them.</summary>
    private static void ProtectData()
    {
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(administrators);
        foreach (var (who, rights) in new (IdentityReference, FileSystemRights)[]
                 {
                     (administrators, FileSystemRights.FullControl),
                     (new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl),
                     (new NTAccount(ServiceInfo.Account), FileSystemRights.Modify)
                 })
            security.AddAccessRule(new FileSystemAccessRule(who, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        Directory.CreateDirectory(ServiceInfo.DataDirectory).SetAccessControl(security);
    }

    /// <summary>The service gets permission to write there, so it has to be a folder for this.</summary>
    internal static void CheckArchiveFolder(string folder)
    {
        if (folder.Length == 0) return; // The one of the service
        if (!Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException(@"The folder of the old traces has to be a whole path in a disk of this computer, for example D:\Logs.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        var system = new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(f => Environment.GetFolderPath(f) + Path.DirectorySeparatorChar);
        if (full.Length <= 4 || system.Any(s => full.StartsWith(s, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Choose a folder only for the old traces, not a whole disk or a folder of Windows.");
    }

    private static void LetServiceWrite(string folder)
    {
        var directory = Directory.CreateDirectory(folder);
        var security = directory.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new NTAccount(ServiceInfo.Account), FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

    private static void Run(string program, string[] arguments, bool check = true)
    {
        // With the full path, a program with the same name in the current folder cannot take its place
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, program)) { RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (check && process.ExitCode != 0) throw new InvalidOperationException($"{program} {arguments[0]} failed: {(output + error.Result).Trim()}");
    }

    internal static InstallRequest FromArguments(string[] args, Func<string> askPassword)
    {
        int Number(string name, int missing) => Option(args, name) is not { } text ? missing
            : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number
            : throw new InvalidOperationException($"{name} needs a number.");

        var settings = new AppSettings
        {
            TcpPort = Number("--tcp", 601), UdpPort = Number("--udp", 514), LocalOnly = args.Contains("--local-only"),
            Web = new WebSettings { Port = Number("--web-port", WebSettings.DefaultPort), Remote = args.Contains("--remote") }
        };
        foreach (var port in new[] { settings.TcpPort.Value, settings.UdpPort.Value, settings.Web.Port })
            if (!SettingsService.IsPort(port)) throw new InvalidOperationException("The ports must be between 1 and 65535.");
        SettingsService.Sanitize(settings); // Its pipeline: those ports, to a tab and to the database

        var password = askPassword();
        if (password.Length is > 0 and < PasswordHash.MinLength) throw new InvalidOperationException($"The password needs at least {PasswordHash.MinLength} characters.");
        if (password.Length > 0) settings.Web.PasswordHash = PasswordHash.Create(password);
        var archive = Option(args, "--archive");
        if (archive != null) CheckArchiveFolder(archive);
        return new InstallRequest
        {
            Settings = settings,
            ArchiveFolder = archive,
            KeepDays = Option(args, "--days") == null ? null : Number("--days", 0),
            MaxSizeMb = Option(args, "--max-mb") == null ? null : Number("--max-mb", 0)
        };
    }

    private static string Option(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index < 0 ? null : index + 1 < args.Length ? args[index + 1] : throw new InvalidOperationException($"{name} needs a value.");
    }

    private static string AskPassword()
    {
        Console.Write("Password of the web page (empty keeps the one it has): ");
        var password = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace) { if (password.Length > 0) password.Length--; }
            else if (!char.IsControl(key.KeyChar)) password.Append(key.KeyChar);
        }

        Console.WriteLine();
        return password.ToString();
    }
}
