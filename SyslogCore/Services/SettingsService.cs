using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SyslogHmi.Models;

namespace SyslogHmi.Services
{
    /// <summary>Loads and saves <see cref="AppSettings"/> as JSON in the data folder.</summary>
    public sealed class SettingsService
    {
        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DilanSyslogHmi");
        private readonly string _path;

        public SettingsService(string path = null)
        {
            _path = path ?? AppPaths.File("settings.json");
            Current = Load();
        }

        internal string Path => _path;

        public AppSettings Current { get; private set; }

        /// <summary>Raised after the settings are applied from the Settings tab.</summary>
        public event EventHandler Changed;

        private AppSettings Load()
        {
            if (!File.Exists(_path)) return new AppSettings();
            try
            {
                return Sanitize(JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_path)) ?? new AppSettings());
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // A damaged file must not stop the application. It is kept aside in case the user wants it.
                try { File.Copy(_path, _path + ".bad", true); } catch (Exception copy) when (copy is IOException or UnauthorizedAccessException) { }
                return new AppSettings();
            }
        }

        /// <summary>Replaces missing sections and out-of-range values of a file edited by hand.</summary>
        internal static AppSettings Sanitize(AppSettings s)
        {
            s.Window ??= new();
            s.Filter ??= new();
            s.Filter.HiddenSeverities ??= [];
            s.Filter.Facilities ??= [];
            s.Columns ??= [];
            s.Ai ??= new();
            s.Web ??= new();
            s.Web.PasswordHash ??= string.Empty;
            if (!IsPort(s.Web.Port)) s.Web.Port = WebSettings.DefaultPort;
            s.Connection ??= new();
            s.Connection.Url ??= string.Empty;
            s.Connection.ProtectedPassword ??= string.Empty;
            s.Connection.Certificate ??= string.Empty;
            // 1.0.0 had ports, limits and the size of the list here: the first pipeline takes them
            s.Pipeline ??= Pipeline.Simple(IsPort(s.TcpPort ?? 0) ? s.TcpPort.Value : 601, IsPort(s.UdpPort ?? 0) ? s.UdpPort.Value : 514, s.LocalOnly ?? false,
                s.Storage, Math.Clamp(s.MaxVisibleMessages ?? 100_000, 1_000, 2_000_000));
            (s.TcpPort, s.UdpPort, s.LocalOnly, s.MaxVisibleMessages, s.Storage) = (null, null, null, null, null);
            s.Pipeline = s.Pipeline.Sanitized();
            s.Pipeline.Mode = PipelineMode.Live;
            s.AnalysisPipeline = (s.AnalysisPipeline ?? Pipeline.Analysis()).Sanitized();
            s.AnalysisPipeline.Mode = PipelineMode.Analysis;
            foreach (var db in s.Pipeline.Nodes.Concat(s.AnalysisPipeline.Nodes).Select(n => n.Database).Where(d => d is { Password.Length: 0, ProtectedPassword.Length: > 0 }))
                db.Password = Unprotect(db.ProtectedPassword);
            s.Ai.MaxToolRounds = Math.Clamp(s.Ai.MaxToolRounds, 1, 50);
            s.Ai.TimeoutSeconds = Math.Clamp(s.Ai.TimeoutSeconds, 10, 3_600);
            s.Ai.Temperature = double.IsFinite(s.Ai.Temperature) ? Math.Clamp(s.Ai.Temperature, 0, 2) : 0.1;
            return s;
        }

        public static bool IsPort(int port) => port is > 0 and <= 65535;

        /// <summary>Writes to a temporary file first, so a crash half way never leaves a damaged file.</summary>
        public void Save()
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_path))!);
            var temporary = _path + ".tmp";
            // The passwords of the databases are written encrypted for this Windows user
            foreach (var db in new[] { Current.Pipeline, Current.AnalysisPipeline }.Where(p => p != null).SelectMany(p => p.Nodes).Select(n => n.Database).Where(d => d != null))
                db.ProtectedPassword = db.Password.Length > 0 ? Protect(db.Password) : db.HasPassword ? db.ProtectedPassword : null;
            File.WriteAllText(temporary, JsonSerializer.Serialize(Current, Options));
            File.Move(temporary, _path, true);
        }

        /// <summary>Saves and tells the rest of the application.</summary>
        public void Apply()
        {
            Sanitize(Current);
            Save();
            Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Encrypts a secret so only this Windows user can read it.</summary>
        public static string Protect(string secret) => string.IsNullOrEmpty(secret)
            ? string.Empty
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.CurrentUser));

        /// <summary>The secret, or empty if it was stored by another user or is damaged.</summary>
        public static string Unprotect(string stored)
        {
            if (string.IsNullOrEmpty(stored)) return string.Empty;
            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), Entropy, DataProtectionScope.CurrentUser));
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                return string.Empty;
            }
        }
    }
}
