using System;
using System.IO;
using SyslogHmi.Models;

namespace SyslogHmi.Services
{
    /// <summary>What the application and the Windows service have to agree on.</summary>
    public static class ServiceInfo
    {
        public const string Name = "DilanSyslogService";
        public const string DisplayName = "DilanSyslogHmi service";
        public const string Executable = "DilanSyslogService.exe";

        /// <summary>The service runs as its own account, which can only write in its data folder.</summary>
        public const string Account = @"NT SERVICE\" + Name;

        /// <summary>Data of the service, apart from the data of the users.</summary>
        public static string DataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DilanSyslogHmi");

        /// <summary>Address of the web page. If other computers can open it, it is encrypted.</summary>
        public static string Url(WebSettings web) => $"{(web.Remote ? "https" : "http")}://localhost:{web.Port}/";
    }

    /// <summary>What the application asks the installer of the service for.</summary>
    public sealed class InstallRequest
    {
        /// <summary>
        /// Settings of the service. Without a password, the one it already has is kept. How long the traces stay is only
        /// for a new service: later it is changed in its web page, or from the application connected to it.
        /// </summary>
        public AppSettings Settings { get; set; } = new();

        /// <summary>Days to keep the traces, also if the service is already installed; null leaves it as it is.</summary>
        public int? KeepDays { get; set; }

        /// <summary>The same for the largest size of the database.</summary>
        public int? MaxSizeMb { get; set; }

        /// <summary>The same for the folder of the old traces.</summary>
        public string ArchiveFolder { get; set; }

        /// <summary>Database to copy the color rules from, if the service has none yet.</summary>
        public string RulesFrom { get; set; }
    }
}
