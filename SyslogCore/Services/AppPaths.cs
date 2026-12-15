using System;
using System.IO;

namespace SyslogHmi.Services
{
    /// <summary>
    /// Where the application keeps its data. The folder keeps the name it had in 1.0.0, so the traces and
    /// rules of earlier versions are still there after the rename to DilanSyslogHmi.
    /// </summary>
    public static class AppPaths
    {
        /// <summary>Environment variable that points the application to another data folder (tests, portable use).</summary>
        public const string OverrideVariable = "DILAN_SYSLOG_DATA";

        /// <summary>The data folder.</summary>
        public static string DataDirectory
        {
            get
            {
                var custom = Environment.GetEnvironmentVariable(OverrideVariable);
                return string.IsNullOrWhiteSpace(custom)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SyslogHmi")
                    : custom;
            }
        }

        /// <summary>Full path of a file of the data folder.</summary>
        public static string File(string name) => Path.Combine(DataDirectory, name);
    }
}
