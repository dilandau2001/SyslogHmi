using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Text.Json;
using System.Threading.Tasks;

namespace SyslogHmi.Services
{
    /// <summary>State of the Windows service.</summary>
    public enum ServiceState
    {
        NotInstalled,
        Stopped,
        Running
    }

    /// <summary>The Windows service, seen from the application.</summary>
    public interface IServiceManager
    {
        ServiceState State { get; }

        /// <summary>Why the service cannot be installed from here; null if it can.</summary>
        string Obstacle { get; }

        /// <summary>Installs or updates the service, or removes it if there is no request. Windows asks for permission.</summary>
        /// <returns>The outcome, for the user; null if the user did not give permission.</returns>
        Task<(bool Done, string Text)?> RunInstallerAsync(InstallRequest request);

        void OpenPage(string url);
    }

    /// <summary>The real one. The changes are made by the installer of the service, as administrator.</summary>
    public sealed class ServiceManager : IServiceManager
    {
        private const int CancelledByUser = 1223;

        private static string Executable => Path.Combine(AppContext.BaseDirectory, "Service", ServiceInfo.Executable);

        public ServiceState State
        {
            get
            {
                try
                {
                    using var service = new ServiceController(ServiceInfo.Name);
                    return service.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending ? ServiceState.Running : ServiceState.Stopped;
                }
                catch (InvalidOperationException)
                {
                    return ServiceState.NotInstalled;
                }
            }
        }

        public string Obstacle
        {
            get
            {
                if (!File.Exists(Executable)) return "The Service folder is missing next to the application. Extract the whole zip again.";

                // dotnet\shared\Microsoft.NETCore.App\10.0.0 -> dotnet\shared\Microsoft.AspNetCore.App\10.*
                var shared = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(typeof(object).Assembly.Location)));
                var web = Path.Combine(shared ?? "", "Microsoft.AspNetCore.App");
                return Directory.Exists(web) && Directory.EnumerateDirectories(web, $"{Environment.Version.Major}.*").Any()
                    ? null
                    : "The service needs the ASP.NET Core Runtime 10 (x64), from dotnet.microsoft.com/download/dotnet/10.0";
            }
        }

        public async Task<(bool Done, string Text)?> RunInstallerAsync(InstallRequest request)
        {
            // The installer reads the request from this file, and writes its outcome there
            var file = AppPaths.File($"service_{Guid.NewGuid():N}.json");
            try
            {
                await File.WriteAllTextAsync(file, JsonSerializer.Serialize(request));
                var start = new ProcessStartInfo(Executable) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
                start.ArgumentList.Add(request == null ? "uninstall" : "install");
                start.ArgumentList.Add("--request");
                start.ArgumentList.Add(file);
                using var process = Process.Start(start)!;
                await process.WaitForExitAsync();
                var text = await File.ReadAllTextAsync(file);
                return process.ExitCode == 0 ? (true, text) : (false, text.StartsWith('{') || text == "null" ? "The installer of the service did not finish" : text);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == CancelledByUser)
            {
                return null;
            }
            finally
            {
                File.Delete(file);
            }
        }

        public void OpenPage(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
    }
}
