using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace SyslogHmi.Models
{
    /// <summary>Everything the application remembers between runs.</summary>
    public sealed class AppSettings
    {
        // The options of 1.0.0, read once to make the first pipeline. Now they are in its boxes.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? TcpPort { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? UdpPort { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? LocalOnly { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? MaxVisibleMessages { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public StorageSettings Storage { get; set; }

        /// <summary>Start listening when the application opens.</summary>
        public bool StartListeningOnLaunch { get; set; }

        /// <summary>The way of the traces that arrive, edited in the Pipeline tab of Live.</summary>
        public Pipeline Pipeline { get; set; }

        /// <summary>The way of the stored traces, edited in the Pipeline tab of Analysis.</summary>
        public Pipeline AnalysisPipeline { get; set; }

        /// <summary>The live pipeline in use.</summary>
        public Pipeline CurrentPipeline() => Pipeline ??= Pipeline.Simple();

        /// <summary>The limits of the local database: those of its Store in DB box, or none without one.</summary>
        [JsonIgnore]
        public StorageSettings LocalStorage => CurrentPipeline().LocalDatabase?.Database.Storage ?? new StorageSettings();

        public WindowSettings Window { get; set; } = new();
        public FilterSettings Filter { get; set; } = new();

        /// <summary>Columns of each message grid, by the name of the grid.</summary>
        public Dictionary<string, List<ColumnSettings>> Columns { get; set; } = [];

        /// <summary>Order of the tabs at the top, for each mode: the id of a box, or the name of a page.</summary>
        public Dictionary<string, List<string>> TabOrder { get; set; } = [];

        public AiSettings Ai { get; set; } = new();
        public WebSettings Web { get; set; } = new();
        public ConnectionSettings Connection { get; set; } = new();
    }

    /// <summary>The service the application shows instead of its own traces.</summary>
    public sealed class ConnectionSettings
    {
        /// <summary>Show the traces of the service; otherwise, those of this application.</summary>
        public bool Active { get; set; }

        public string Url { get; set; } = string.Empty;

        /// <summary>Password encrypted for the Windows user; empty if the user does not want to keep it.</summary>
        public string ProtectedPassword { get; set; } = string.Empty;

        /// <summary>Fingerprint of the certificate the user accepted for this address.</summary>
        public string Certificate { get; set; } = string.Empty;
    }

    /// <summary>Web page of the Windows service. The application itself has no web page.</summary>
    public sealed class WebSettings
    {
        public const int DefaultPort = 8514;

        public int Port { get; set; } = DefaultPort;

        /// <summary>Other computers can open it, always encrypted.</summary>
        public bool Remote { get; set; }

        /// <summary>See PasswordHash. Only in the settings of the service.</summary>
        public string PasswordHash { get; set; } = string.Empty;
    }

    /// <summary>Position and size of the main window.</summary>
    public sealed class WindowSettings
    {
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public bool Maximized { get; set; }
    }

    /// <summary>Filters of the Messages tab. Dates are not kept: an old range would hide the new traces.</summary>
    public sealed class FilterSettings
    {
        public string Hostname { get; set; } = string.Empty;
        public string AppName { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public List<int> HiddenSeverities { get; set; } = [];
        public List<int> Facilities { get; set; } = [];
    }

    /// <summary>One column of a grid.</summary>
    public sealed class ColumnSettings
    {
        public string Name { get; set; } = string.Empty;
        public bool Visible { get; set; } = true;
        public double Width { get; set; }
        public int DisplayIndex { get; set; }
    }

    /// <summary>Connection to the model server (LM Studio, Ollama or any OpenAI-compatible API).</summary>
    public sealed class AiSettings
    {
        public string BaseUrl { get; set; } = "http://localhost:1234/v1";

        /// <summary>Model identifier; empty: the first one the server lists.</summary>
        public string Model { get; set; } = string.Empty;

        /// <summary>API key encrypted for the Windows user. Never stored in clear text.</summary>
        public string ProtectedApiKey { get; set; } = string.Empty;

        public double Temperature { get; set; } = 0.1;

        /// <summary>Most tool rounds of one question.</summary>
        public int MaxToolRounds { get; set; } = 12;

        /// <summary>Seconds without any data from the server before giving up.</summary>
        public int TimeoutSeconds { get; set; } = 300;
    }
}
