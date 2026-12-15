using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogHmi.ViewModels
{
    /// <summary>Chooses whose traces the window shows: those of this application or those of a service.</summary>
    public sealed class ConnectionViewModel : ViewModelBase
    {
        private readonly SettingsService _settings;
        private readonly IDialogService _dialogs;
        private readonly CurrentStore _store;

        public ConnectionViewModel(SettingsService settings, CurrentStore store, IDialogService dialogs)
        {
            _settings = settings;
            _store = store;
            _dialogs = dialogs;
            Remember = settings.Current.Connection.Url.Length == 0 || settings.Current.Connection.ProtectedPassword.Length > 0;
            ConnectCommand = new AsyncRelayCommand(ConnectAsync);
            DisconnectCommand = new RelayCommand(_ => Disconnect(), _ => IsRemote);
        }

        /// <summary>The store has changed: what is on screen belongs to the other one.</summary>
        public event EventHandler Changed;

        /// <summary>Asks if the application can leave its own traces now. It stops listening if it was.</summary>
        public Func<bool> Leaving { get; set; } = () => true;

        /// <summary>The service in use; null with the traces of this application.</summary>
        public ServiceClient Client { get; private set; }

        public bool IsRemote => Client != null;
        public bool IsLocal => Client == null;

        /// <summary>Text of the button of the window.</summary>
        public string Title => IsRemote ? "Service: " + Client.Address.Authority : "This computer";

        /// <summary>The panel to choose is open.</summary>
        public bool IsOpen
        {
            get;
            set
            {
                // The service of this computer, if there is no other
                if (value && string.IsNullOrEmpty(Address))
                    Address = _settings.Current.Connection.Url is { Length: > 0 } last ? last : ServiceInfo.Url(_settings.Current.Web);
                SetProperty(ref field, value);
            }
        }

        public string Address { get; set => SetProperty(ref field, value); } = string.Empty;

        /// <summary>Empty uses the stored one, if it is for the same address.</summary>
        public string Password { get; set => SetProperty(ref field, value); } = string.Empty;

        public bool Remember { get; set => SetProperty(ref field, value); }
        public string Status { get; set => SetProperty(ref field, value); } = string.Empty;
        public ICommand ConnectCommand { get; }
        public ICommand DisconnectCommand { get; }

        /// <summary>Goes back to the service of the last run. It does not wait for it, and it never shows the own traces instead.</summary>
        public void Resume()
        {
            var last = _settings.Current.Connection;
            if (!last.Active) return;
            try
            {
                Use(new ServiceClient(ServiceClient.ParseAddress(last.Url), SettingsService.Unprotect(last.ProtectedPassword), last.Certificate));
            }
            catch (ServiceException ex)
            {
                last.Active = false;
                Status = ex.Message;
            }
        }

        private async Task ConnectAsync()
        {
            ServiceClient client = null;
            try
            {
                var address = ServiceClient.ParseAddress(Address);
                var last = _settings.Current.Connection;
                var same = address.AbsoluteUri == last.Url; // What was stored for a service is not sent to another one
                var password = Password.Length > 0 ? Password : same ? SettingsService.Unprotect(last.ProtectedPassword) : string.Empty;
                var certificate = same ? last.Certificate : string.Empty;
                Status = "Connecting...";
                client = new ServiceClient(address, password, certificate);
                try
                {
                    await Task.Run(client.Connect);
                }
                catch (ServiceException ex) when (ex.Problem == ServiceProblem.Certificate)
                {
                    if (!Accepts(address, client.UnknownCertificate, certificate.Length > 0))
                    {
                        Status = "Not connected: the certificate was not accepted";
                        return;
                    }

                    certificate = client.UnknownCertificate;
                    client.Dispose();
                    client = new ServiceClient(address, password, certificate);
                    await Task.Run(client.Connect);
                }

                if (IsLocal && !Leaving())
                {
                    Status = "Not connected";
                    return;
                }

                _settings.Current.Connection = new ConnectionSettings
                {
                    Active = true, Url = address.AbsoluteUri, Certificate = certificate, ProtectedPassword = Remember ? SettingsService.Protect(password) : string.Empty
                };
                Save();
                var connected = client;
                client = null;
                Address = address.AbsoluteUri;
                Password = string.Empty;
                Status = string.Empty;
                IsOpen = false;
                Use(connected);
            }
            catch (ServiceException ex)
            {
                Status = ex.Message;
                IsOpen = true; // A question closes the panel
            }
            finally
            {
                client?.Dispose();
            }
        }

        private bool Accepts(Uri address, string fingerprint, bool changed) => _dialogs.Confirm("Certificate of the service",
            (changed
                ? $"The certificate of {address.Authority} HAS CHANGED. It is normal if it was renewed or the service was installed again; if not, another computer may be pretending to be it.\n"
                : $"{address.Authority} uses a certificate that Windows does not know, as the one the service makes for itself.\n") +
            $"\nFingerprint (SHA-256):\n{string.Join(" ", fingerprint.Chunk(4).Select(c => new string(c)))}\n" +
            "\nCompare it with the one the browser shows on the computer of the service.\n\nDo you trust it?");

        private void Disconnect()
        {
            _settings.Current.Connection.Active = false;
            Save();
            Status = string.Empty;
            IsOpen = false;
            Use(null);
        }

        private void Use(ServiceClient client)
        {
            var old = Client;
            Client = client;
            if (client != null) _store.Store = client;
            else _store.UseLocal();
            old?.Dispose();
            OnPropertyChanged(nameof(Client));
            OnPropertyChanged(nameof(IsRemote));
            OnPropertyChanged(nameof(IsLocal));
            OnPropertyChanged(nameof(Title));
            Changed?.Invoke(this, EventArgs.Empty);
        }

        private void Save()
        {
            try { _settings.Save(); }
            catch (Exception ex) { Debug.WriteLine($"Settings not saved: {ex.Message}"); } // They are saved again on closing
        }
    }
}
