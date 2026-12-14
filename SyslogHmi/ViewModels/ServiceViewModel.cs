using System;
using System.Threading.Tasks;
using System.Windows.Input;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogHmi.ViewModels
{
    /// <summary>Part of the Settings tab that installs the Windows service with its web page.</summary>
    public sealed class ServiceViewModel : ViewModelBase
    {
        private readonly SettingsService _settings;
        private readonly IServiceManager _service;
        private readonly IDialogService _dialogs;

        public ServiceViewModel(SettingsService settings, IServiceManager service, IDialogService dialogs)
        {
            _settings = settings;
            _service = service;
            _dialogs = dialogs;
            Port = settings.Current.Web.Port;
            Remote = settings.Current.Web.Remote;
            InstallCommand = new AsyncRelayCommand(InstallAsync);
            UninstallCommand = new AsyncRelayCommand(UninstallAsync, () => IsInstalled);
            OpenPageCommand = new RelayCommand(_ => OpenPage(), _ => State == ServiceState.Running);
            Refresh();
        }

        /// <summary>The service is going to use the ports of the application.</summary>
        public event EventHandler Installing;

        public ServiceState State { get; private set; }
        public bool IsInstalled => State != ServiceState.NotInstalled;

        public string StateText => State switch
        {
            ServiceState.Running => "Installed and running",
            ServiceState.Stopped => "Installed, but stopped",
            _ => "Not installed"
        };

        public string InstallText => IsInstalled ? "Update service" : "Install service";
        public int Port { get; set => SetProperty(ref field, value); }
        public bool Remote { get; set => SetProperty(ref field, value); }

        /// <summary>Password of the web page; empty keeps the one it has.</summary>
        public string Password { get; set => SetProperty(ref field, value); } = string.Empty;

        public string Status { get; private set => SetProperty(ref field, value); } = string.Empty;
        public ICommand InstallCommand { get; }
        public ICommand UninstallCommand { get; }
        public ICommand OpenPageCommand { get; }

        /// <summary>Asks Windows again for the state of the service.</summary>
        public void Refresh()
        {
            State = _service.State;
            OnPropertyChanged(nameof(State));
            OnPropertyChanged(nameof(StateText));
            OnPropertyChanged(nameof(IsInstalled));
            OnPropertyChanged(nameof(InstallText));
        }

        private async Task InstallAsync()
        {
            Refresh();
            var app = _settings.Current;
            if (!SettingsService.IsPort(Port)) { Status = "The port must be between 1 and 65535"; return; }
            if (Port == app.TcpPort) { Status = "The web page and syslog over TCP cannot use the same port"; return; }
            if (Password.Length == 0 && !IsInstalled) { Status = "Write a password for the web page"; return; }
            if (Password.Length is > 0 and < PasswordHash.MinLength) { Status = $"The password needs at least {PasswordHash.MinLength} characters"; return; }
            if (_service.Obstacle is { } obstacle) { Status = obstacle; return; }

            var firewall = Remote || !app.LocalOnly ? "\n- The Windows firewall will let it receive connections in private and domain networks." : "";
            var space = !IsInstalled && !app.Storage.HasLimit
                ? "\n- Nothing limits the space of its traces: they will be kept for ever. You can choose days or a size in Old traces, here before installing it or later in its web page." : "";
            if (!_dialogs.Confirm("Windows service",
                    $"The service will start with Windows and receive on TCP {app.TcpPort} and UDP {app.UdpPort}, also with this application closed.\n" +
                    $"\n- This application will stop listening: only one of them can use the ports.\n- The service has its own traces, apart from the ones here.{firewall}{space}\n\nContinue?")) return;

            // In the folder the user chose for the old traces, each one has its own files
            var folder = !IsInstalled && app.Storage.ArchiveFolder.Length > 0 ? System.IO.Path.Combine(app.Storage.ArchiveFolder, "Service") : null;
            var request = new InstallRequest
            {
                Settings = new AppSettings
                {
                    TcpPort = app.TcpPort, UdpPort = app.UdpPort, LocalOnly = app.LocalOnly,
                    Storage = app.Storage.Sanitized(), // Only for a new service
                    Web = new WebSettings { Port = Port, Remote = Remote }
                },
                ArchiveFolder = folder,
                RulesFrom = AppPaths.File("syslog_messages.db")
            };
            if (Password.Length > 0)
            {
                var password = Password;
                request.Settings.Web.PasswordHash = await Task.Run(() => PasswordHash.Create(password));
            }

            Installing?.Invoke(this, EventArgs.Empty);
            if (!await RunAsync(request)) return;
            Password = string.Empty;
            app.Web = new WebSettings { Port = Port, Remote = Remote };
            app.StartListeningOnLaunch = false; // The ports belong to the service from now on
            _settings.Apply();
        }

        private async Task UninstallAsync()
        {
            if (_dialogs.Confirm("Windows service", $"The service and its web page will be removed. Its traces stay in {ServiceInfo.DataDirectory}.\n\nContinue?"))
                await RunAsync(null);
        }

        private async Task<bool> RunAsync(InstallRequest request)
        {
            Status = "Working...";
            try
            {
                var result = await _service.RunInstallerAsync(request);
                Status = result?.Text ?? "Nothing was changed: Windows needs the permission of an administrator";
                return result?.Done == true;
            }
            catch (Exception ex)
            {
                Status = $"The installer of the service could not run: {ex.Message}";
                return false;
            }
            finally
            {
                Refresh();
            }
        }

        private void OpenPage()
        {
            try { _service.OpenPage(ServiceInfo.Url(_settings.Current.Web)); }
            catch (Exception ex) { Status = ex.Message; }
        }
    }
}
