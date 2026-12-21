using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SyslogHmi.Models
{
    /// <summary>The kinds of boxes of a pipeline.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum NodeKind { Input, Discard, Filter, ShowInTab, StoreInDb, StoreInFile, Resend, Source }

    /// <summary>Live: the traces that arrive. Analysis: the traces already stored, read again.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum PipelineMode { Live, Analysis }

    /// <summary>Where a Store in DB box writes, or a Source box reads.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum DatabaseKind { Local, Sqlite, SqlServer, PostgreSql, MySql, Csv }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum FileRolling { Never, Hour, Day, Month }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum FileFormat { Original, Text, Csv, JsonLines }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ResendProtocol { Udp, Tcp }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ResendFormat { Original, Rfc5424, Rfc3164 }

    /// <summary>Where the traces come from: the ports of this computer.</summary>
    public sealed class InputOptions
    {
        public int TcpPort { get; set; } = 601;
        public int UdpPort { get; set; } = 514;

        /// <summary>Accept traces only from this computer.</summary>
        public bool LocalOnly { get; set; }
    }

    /// <summary>The traces that meet the conditions go on (Filter) or are taken out (Discard).</summary>
    public sealed class FilterOptions
    {
        /// <summary>All the conditions are needed, or one is enough.</summary>
        public ConditionMatch Match { get; set; }

        public List<ColorCondition> Conditions { get; set; } = [];
    }

    /// <summary>A tab of traces.</summary>
    public sealed class TabOptions
    {
        /// <summary>Traces of the tab a service keeps for the windows that connect to it.</summary>
        public int KeepInService { get; set; } = 20_000;

        /// <summary>Most traces the list of the window keeps. The rest stay in the database. In an analysis, 0 is all of them.</summary>
        public int Keep { get; set; } = 100_000;
    }

    /// <summary>A database to write to (Store in DB) or to read from (Source), or a CSV file to read.</summary>
    public sealed class DatabaseOptions
    {
        public const string DefaultTable = "SyslogMessages";

        public DatabaseKind Kind { get; set; } = DatabaseKind.Local;

        /// <summary>File of SQLite or CSV. In a service, a path inside its own Files folder.</summary>
        public string Path { get; set; } = string.Empty;

        /// <summary>Connection string of a server, without the password.</summary>
        public string Connection { get; set; } = string.Empty;

        /// <summary>Table of the traces in a server.</summary>
        public string Table { get; set; } = DefaultTable;

        /// <summary>Password of the server. Never written as it is: see <see cref="ProtectedPassword"/>.</summary>
        [JsonIgnore]
        public string Password { get; set; } = string.Empty;

        /// <summary>The password encrypted for the Windows user, in the settings only.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string ProtectedPassword { get; set; }

        /// <summary>There is a password, though this copy may not have it: an empty one keeps it.</summary>
        public bool HasPassword { get; set; }

        /// <summary>Store in DB: how long the traces stay. A server only uses the days.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public StorageSettings Storage { get; set; }

        /// <summary>Source: most traces read, the newest ones; 0 is all of them.</summary>
        public int Limit { get; set; } = 100_000;

        [JsonIgnore]
        public bool IsServer => Kind is DatabaseKind.SqlServer or DatabaseKind.PostgreSql or DatabaseKind.MySql;

        /// <summary>The same database, whatever its name in the box.</summary>
        [JsonIgnore]
        public string Key => Kind switch
        {
            DatabaseKind.Local => "local",
            DatabaseKind.Sqlite or DatabaseKind.Csv => $"{Kind}:{Path.Trim()}".ToLowerInvariant(),
            _ => $"{Kind}:{Connection.Trim()}:{Table.Trim()}".ToLowerInvariant()
        };

        public static string NameOf(DatabaseKind kind) => kind switch
        {
            DatabaseKind.Local => "Local database",
            DatabaseKind.Sqlite => "SQLite file",
            DatabaseKind.SqlServer => "SQL Server",
            DatabaseKind.PostgreSql => "PostgreSQL",
            DatabaseKind.MySql => "MySQL / MariaDB",
            _ => "CSV file"
        };
    }

    /// <summary>Text files, like the file sink of Serilog.</summary>
    public sealed class FileSinkOptions
    {
        /// <summary>Folder of the files. In a service, a folder inside its own Files folder.</summary>
        public string Folder { get; set; } = string.Empty;

        /// <summary>Name of the file. The date and the part number go before the extension: syslog-20261215_001.log.</summary>
        public string FileName { get; set; } = "syslog.log";

        public FileRolling Rolling { get; set; } = FileRolling.Day;

        /// <summary>A new part starts when a file reaches it; 0 is no limit.</summary>
        public int MaxFileMb { get; set; } = 100;

        /// <summary>Files of this box to keep: the oldest are deleted. 0 keeps them all.</summary>
        public int KeepFiles { get; set; } = 31;

        /// <summary>Days to keep the files; 0 is for ever.</summary>
        public int KeepDays { get; set; }

        public FileFormat Format { get; set; } = FileFormat.Text;

        /// <summary>Line of the Text format. See <see cref="Template"/>.</summary>
        public string Template { get; set; } = DefaultTemplate;

        public const string DefaultTemplate = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Severity}] {Hostname} {AppName}: {Message}";

        /// <summary>The fields that can go in a template, with an optional format after a colon.</summary>
        public static readonly string[] Fields = ["Timestamp", "Received", "Severity", "Facility", "Hostname", "AppName", "ProcessId", "MessageId", "Message", "Original", "Source"];
    }

    /// <summary>Sends the traces to another syslog server.</summary>
    public sealed class ResendOptions
    {
        public string Host { get; set; } = string.Empty;
        public int Port { get; set; } = 514;
        public ResendProtocol Protocol { get; set; } = ResendProtocol.Udp;
        public ResendFormat Format { get; set; } = ResendFormat.Original;
    }

    /// <summary>A box of the pipeline. Only the options of its kind are used.</summary>
    public sealed class PipelineNode
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
        public NodeKind Kind { get; set; }

        /// <summary>Name shown in the box and, for Show in tab, the name of the tab.</summary>
        public string Title { get; set; } = string.Empty;

        /// <summary>Place in the canvas.</summary>
        public double X { get; set; }
        public double Y { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public InputOptions Input { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FilterOptions Filter { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public TabOptions Tab { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FileSinkOptions File { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ResendOptions Resend { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DatabaseOptions Database { get; set; }

        public bool HasInput => Kind is not (NodeKind.Input or NodeKind.Source);
        public bool HasOutput => Kind is NodeKind.Input or NodeKind.Source or NodeKind.Discard or NodeKind.Filter;

        /// <summary>A new box of a kind, with the options it needs.</summary>
        public static PipelineNode Create(NodeKind kind, double x = 0, double y = 0)
        {
            var node = new PipelineNode { Kind = kind, Title = Pipeline.NameOf(kind), X = x, Y = y };
            node.Complete();
            return node;
        }

        /// <summary>Adds the options its kind needs and takes out the others.</summary>
        internal void Complete(bool isAnalysis = false)
        {
            Title ??= string.Empty;
            Input = Kind == NodeKind.Input ? Input ?? new() : null;
            Filter = Kind is NodeKind.Discard or NodeKind.Filter ? Filter ?? new() : null;
            if (Filter != null) Filter.Conditions ??= [];
            Filter?.Conditions.RemoveAll(c => c == null);
            if (Filter != null && !Enum.IsDefined(Filter.Match)) Filter.Match = ConditionMatch.All;
            Tab = Kind == NodeKind.ShowInTab ? Tab ?? new() : null;
            File = Kind == NodeKind.StoreInFile ? File ?? new() : null;
            Resend = Kind == NodeKind.Resend ? Resend ?? new() : null;
            Database = Kind is NodeKind.StoreInDb or NodeKind.Source ? Database ?? new() : null;
            if (Tab != null) (Tab.KeepInService, Tab.Keep) = (Math.Clamp(Tab.KeepInService, 1_000, 500_000), Tab.Keep == 0 ? isAnalysis ? 0 : 100_000 : Math.Clamp(Tab.Keep, 1_000, 2_000_000));
            if (Database is { } db)
            {
                if (!Enum.IsDefined(db.Kind) || Kind == NodeKind.StoreInDb && db.Kind == DatabaseKind.Csv) db.Kind = DatabaseKind.Local;
                (db.Path, db.Connection, db.Password) = ((db.Path ?? "").Trim(), (db.Connection ?? "").Trim(), db.Password ?? "");
                db.Table = string.IsNullOrWhiteSpace(db.Table) ? DatabaseOptions.DefaultTable : db.Table.Trim();
                db.HasPassword = db.HasPassword || db.Password.Length > 0 || !string.IsNullOrEmpty(db.ProtectedPassword);
                db.Storage = Kind == NodeKind.StoreInDb ? (db.Storage ?? new()).Sanitized() : null;
                db.Limit = Math.Max(db.Limit, 0);
            }

            if (File != null)
            {
                (File.Folder, File.FileName, File.Template) = (File.Folder ?? "", File.FileName ?? "", File.Template ?? FileSinkOptions.DefaultTemplate);
                (File.MaxFileMb, File.KeepFiles, File.KeepDays) = (Math.Clamp(File.MaxFileMb, 0, 1_000_000), Math.Clamp(File.KeepFiles, 0, 100_000), Math.Clamp(File.KeepDays, 0, 36_500));
            }

            if (Resend != null) Resend.Host = (Resend.Host ?? "").Trim();
            X = double.IsFinite(X) ? Math.Clamp(X, 0, 5_000) : 0; // Inside the canvas
            Y = double.IsFinite(Y) ? Math.Clamp(Y, 0, 5_000) : 0;
        }
    }

    /// <summary>An arrow: the traces that leave one box go into the other.</summary>
    public sealed record PipelineLink(string From, string To);

    /// <summary>
    /// The way of the traces from the ports to the list, the database, files or other servers. Boxes and arrows, like the
    /// filter graphs of DirectShow.
    /// </summary>
    public sealed class Pipeline
    {
        public const string FileFilter = "Pipeline (*.pipeline.json)|*.pipeline.json|All files|*.*";

        private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

        public string Name { get; set; } = "Pipeline";
        public PipelineMode Mode { get; set; }
        public List<PipelineNode> Nodes { get; set; } = [];
        public List<PipelineLink> Links { get; set; } = [];

        [JsonIgnore]
        public bool IsAnalysis => Mode == PipelineMode.Analysis;

        /// <summary>The live pipeline to start with: the traces of the ports go to a tab and to the local database.</summary>
        public static Pipeline Simple(int tcpPort = 601, int udpPort = 514, bool localOnly = false, StorageSettings storage = null, int keep = 100_000)
        {
            // Always the same ids: the windows connected to a service keep its tab
            var input = PipelineNode.Create(NodeKind.Input, 40, 120);
            (input.Id, input.Input.TcpPort, input.Input.UdpPort, input.Input.LocalOnly) = ("input", tcpPort, udpPort, localOnly);
            var tab = PipelineNode.Create(NodeKind.ShowInTab, 320, 50);
            (tab.Id, tab.Title, tab.Tab.Keep) = ("messages", "Messages", keep);
            var store = PipelineNode.Create(NodeKind.StoreInDb, 320, 190);
            store.Id = "database";
            if (storage != null) store.Database.Storage = storage.Sanitized();
            return new Pipeline { Name = "Simple", Nodes = [input, tab, store], Links = [new(input.Id, tab.Id), new(input.Id, store.Id)] }.Sanitized();
        }

        /// <summary>The analysis pipeline to start with: the last stored traces, in a tab.</summary>
        public static Pipeline Analysis()
        {
            var source = PipelineNode.Create(NodeKind.Source, 40, 120);
            source.Id = "local";
            var tab = PipelineNode.Create(NodeKind.ShowInTab, 320, 120);
            (tab.Id, tab.Title, tab.Tab.Keep) = ("stored", "Stored traces", 0); // As many as the Source reads
            return new Pipeline { Name = "Stored traces", Mode = PipelineMode.Analysis, Nodes = [source, tab], Links = [new(source.Id, tab.Id)] }.Sanitized();
        }

        /// <summary>The box that stores in the local database, if there is one.</summary>
        [JsonIgnore]
        public PipelineNode LocalDatabase => Nodes.FirstOrDefault(n => n.Kind == NodeKind.StoreInDb && n.Database.Kind == DatabaseKind.Local);

        /// <summary>The boxes this mode can have.</summary>
        public static IReadOnlyList<NodeKind> KindsOf(PipelineMode mode) => mode == PipelineMode.Live
            ? [NodeKind.Input, NodeKind.Discard, NodeKind.Filter, NodeKind.ShowInTab, NodeKind.StoreInDb, NodeKind.StoreInFile, NodeKind.Resend]
            : [NodeKind.Source, NodeKind.Discard, NodeKind.Filter, NodeKind.ShowInTab, NodeKind.StoreInDb, NodeKind.StoreInFile];

        /// <summary>A copy without passwords, for a file or for the web: <see cref="DatabaseOptions.HasPassword"/> says there is one.</summary>
        public Pipeline WithoutSecrets()
        {
            var copy = Clone();
            foreach (var db in copy.Nodes.Select(n => n.Database).Where(d => d != null)) (db.Password, db.ProtectedPassword) = (string.Empty, null);
            return copy;
        }

        /// <summary>Takes the passwords that a copy without them does not bring from the same boxes of another pipeline.</summary>
        public void KeepPasswordsOf(Pipeline before)
        {
            foreach (var node in Nodes.Where(n => n.Database is { HasPassword: true, Password.Length: 0 }))
                if (before?.Find(node.Id)?.Database is { } old && old.Kind == node.Database.Kind && old.Connection == node.Database.Connection)
                    (node.Database.Password, node.Database.ProtectedPassword) = (old.Password, old.ProtectedPassword);
        }

        public static string NameOf(NodeKind kind) => kind switch
        {
            NodeKind.ShowInTab => "Show in tab",
            NodeKind.StoreInDb => "Store in DB",
            NodeKind.StoreInFile => "Store in file",
            NodeKind.Discard => "Discard filter",
            _ => kind.ToString()
        };

        /// <summary>The name of a box in the palette of a mode.</summary>
        public static string NameOf(NodeKind kind, PipelineMode mode) => (kind, mode) switch
        {
            (NodeKind.StoreInDb, PipelineMode.Analysis) => "Copy to DB",
            (NodeKind.StoreInFile, PipelineMode.Analysis) => "Export to file",
            (NodeKind.ShowInTab, PipelineMode.Analysis) => "Show results",
            _ => NameOf(kind)
        };

        public static string HintOf(NodeKind kind) => kind switch
        {
            NodeKind.Input => "Receives the traces on a TCP and a UDP port",
            NodeKind.Discard => "Takes out the traces that meet its conditions; the rest go on",
            NodeKind.Filter => "Lets go on only the traces that meet its conditions",
            NodeKind.ShowInTab => "Shows the traces live, in a tab of Messages",
            NodeKind.StoreInDb => "Stores the traces in the database, for SQL Analysis, AI Chat and the old traces",
            NodeKind.StoreInFile => "Writes the traces to text files, one each day, hour or month",
            NodeKind.Source => "Reads stored traces: the local database, a SQLite file, a SQL server or a CSV file",
            _ => "Sends the traces to another syslog server"
        };

        public static string HintOf(NodeKind kind, PipelineMode mode) => (kind, mode) switch
        {
            (NodeKind.StoreInDb, _) => "Stores the traces in a database: the local one, a SQLite file or a SQL server",
            (NodeKind.ShowInTab, PipelineMode.Analysis) => "Shows the traces in a tab of Analysis, to look at them with filters",
            (NodeKind.ShowInTab, _) => "Shows the traces live, in a tab of its own",
            _ => HintOf(kind)
        };

        public PipelineNode Find(string id) => Nodes.FirstOrDefault(n => n.Id == id);

        /// <summary>A copy, with the passwords, which are never written to JSON as they are.</summary>
        public Pipeline Clone()
        {
            var copy = FromJson(ToJson());
            foreach (var node in copy.Nodes.Where(n => n.Database != null)) node.Database.Password = Find(node.Id)?.Database?.Password ?? string.Empty;
            return copy;
        }

        public string ToJson() => JsonSerializer.Serialize(this, Json);

        /// <summary>Reads a pipeline; what is missing or does not fit is corrected, and the problems are left for <see cref="Check"/>.</summary>
        public static Pipeline FromJson(string json)
        {
            var pipeline = JsonSerializer.Deserialize<Pipeline>(json, Json) ?? throw new JsonException("The file has no pipeline");
            return pipeline.Sanitized();
        }

        public void Save(string path) => System.IO.File.WriteAllText(path, ToJson());

        public static Pipeline Load(string path) => FromJson(System.IO.File.ReadAllText(path));

        internal Pipeline Sanitized()
        {
            Name = string.IsNullOrWhiteSpace(Name) ? "Pipeline" : Name.Trim();
            if (!Enum.IsDefined(Mode)) Mode = PipelineMode.Live;
            Nodes = (Nodes ?? []).Where(n => n != null && Enum.IsDefined(n.Kind)).ToList();
            foreach (var node in Nodes)
            {
                if (string.IsNullOrWhiteSpace(node.Id) || Nodes.Count(n => n.Id == node.Id) > 1) node.Id = Guid.NewGuid().ToString("N")[..8];
                node.Complete(IsAnalysis);
            }

            Links = (Links ?? []).Where(l => l != null).Distinct().ToList();
            return this;
        }

        /// <summary>Why it cannot be used, or an empty list.</summary>
        /// <param name="forService">A service only writes files inside its own folder.</param>
        public List<string> Check(bool forService = false)
        {
            var problems = new List<string>();
            var inputs = Nodes.Where(n => n.Kind == NodeKind.Input).ToList();
            var sources = Nodes.Where(n => n.Kind == NodeKind.Source).ToList();
            if (IsAnalysis && sources.Count == 0) problems.Add("Add a Source: without one there is nothing to read");
            if (!IsAnalysis && inputs.Count == 0) problems.Add("Add an Input: without one no trace arrives");
            foreach (var other in Nodes.Where(n => !KindsOf(Mode).Contains(n.Kind)).Select(n => n.Kind).Distinct())
                problems.Add(IsAnalysis ? $"{NameOf(other)} is only for the live pipeline" : $"{NameOf(other)} is only for the analysis pipeline");

            foreach (var link in Links)
            {
                var (from, to) = (Find(link.From), Find(link.To));
                if (from == null || to == null) problems.Add("An arrow goes to a box that does not exist");
                else if (!from.HasOutput) problems.Add($"{from.Title} has no output: traces do not leave it");
                else if (!to.HasInput) problems.Add($"{to.Title} has no input: traces do not go into it");
                else if (from == to) problems.Add($"{from.Title} cannot send traces to itself");
            }

            if (problems.Count == 0 && HasCycle()) problems.Add("The arrows make a circle: the traces would go round for ever");

            foreach (var group in inputs.GroupBy(n => n.Input.TcpPort).Where(g => g.Count() > 1)) problems.Add($"Two inputs use the TCP port {group.Key}");
            foreach (var group in inputs.GroupBy(n => n.Input.UdpPort).Where(g => g.Count() > 1)) problems.Add($"Two inputs use the UDP port {group.Key}");

            foreach (var node in Nodes)
            {
                var name = node.Title.Length > 0 ? node.Title : NameOf(node.Kind);
                if (node.HasInput && !Links.Any(l => l.To == node.Id)) problems.Add($"{name} is not connected: draw an arrow to it");
                switch (node.Kind)
                {
                    case NodeKind.Input when !Services.SettingsService.IsPort(node.Input.TcpPort) || !Services.SettingsService.IsPort(node.Input.UdpPort):
                        problems.Add($"{name}: the ports must be between 1 and 65535");
                        break;
                    case NodeKind.Discard or NodeKind.Filter when node.Filter.Conditions.Count == 0:
                        problems.Add($"{name}: add a condition");
                        break;
                    case NodeKind.Discard or NodeKind.Filter when node.Filter.Conditions.FirstOrDefault(c => c.ComparisonType == ComparisonType.RegexMatch && !IsRegex(c.ComparisonValue)) is { } bad:
                        problems.Add($"{name}: \"{bad.ComparisonValue}\" is not a valid regular expression");
                        break;
                    case NodeKind.Discard or NodeKind.Filter when node.Filter.Conditions.Any(c => c.ComparisonType == ComparisonType.Between && c.Range == null):
                        problems.Add($"{name}: the range of dates is not valid");
                        break;
                    case NodeKind.ShowInTab when node.Title.Trim().Length == 0:
                        problems.Add("Show in tab: write the name of the tab");
                        break;
                    case NodeKind.StoreInFile:
                        if (FileProblem(node.File, forService) is { } file) problems.Add($"{name}: {file}");
                        break;
                    case NodeKind.Resend:
                        if (ResendProblem(node.Resend, inputs) is { } resend) problems.Add($"{name}: {resend}");
                        break;
                    case NodeKind.StoreInDb or NodeKind.Source:
                        if (DatabaseProblem(node.Database, node.Kind == NodeKind.Source, forService) is { } database) problems.Add($"{name}: {database}");
                        break;
                }
            }

            var stores = Nodes.Where(n => n.Kind == NodeKind.StoreInDb).ToList();
            if (stores.Count(n => n.Database.Kind == DatabaseKind.Local) > 1) problems.Add("Only one box can store in the local database");
            else if (stores.GroupBy(n => n.Database.Key).FirstOrDefault(g => g.Count() > 1) is { } twice) problems.Add($"Two boxes store in the same database: {twice.First().Title}");
            if (stores.FirstOrDefault(s => sources.Any(r => r.Database.Key == s.Database.Key)) is { } loop)
                problems.Add($"{loop.Title} copies to the database it reads from: its traces would be there twice");

            var tabs = Nodes.Where(n => n.Kind == NodeKind.ShowInTab).GroupBy(n => n.Title.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Key.Length > 0 && g.Count() > 1);
            if (tabs != null) problems.Add($"Two tabs are called {tabs.Key}");

            var files = Nodes.Where(n => n.Kind == NodeKind.StoreInFile).GroupBy(n => Path.Combine(n.File.Folder, n.File.FileName), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
            if (files != null) problems.Add($"Two boxes write the same files: {files.Key}");
            return problems.Distinct().ToList();
        }

        private bool HasCycle()
        {
            var state = new Dictionary<string, int>();
            bool Visit(string id)
            {
                if (state.GetValueOrDefault(id) == 1) return true;
                if (state.GetValueOrDefault(id) == 2) return false;
                state[id] = 1;
                if (Links.Where(l => l.From == id).Any(l => Visit(l.To))) return true;
                state[id] = 2;
                return false;
            }

            return Nodes.Any(n => Visit(n.Id));
        }

        private static bool IsRegex(string pattern)
        {
            try
            {
                _ = new System.Text.RegularExpressions.Regex(pattern ?? "");
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        private static string FileProblem(FileSinkOptions file, bool forService)
        {
            var name = file.FileName.Trim();
            if (name.Length == 0) return "write the name of the file";
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Trim('.').Length == 0) return $"\"{name}\" cannot be the name of a file";
            if (file.Format == FileFormat.Text && file.Template.Trim().Length == 0) return "write the template of the lines";
            var folder = file.Folder.Trim();
            if (folder.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return $"\"{folder}\" cannot be a folder";
            if (!forService) return folder.Length == 0 || Path.IsPathFullyQualified(folder) ? null : @"write the whole path of the folder, for example D:\Logs";
            if (Path.IsPathRooted(folder) || folder.Split('\\', '/').Any(p => p == "..")) return "the service writes only in its own Files folder: write the name of a folder inside it, or leave it empty";
            return null;
        }

        private static string DatabaseProblem(DatabaseOptions db, bool source, bool forService)
        {
            // The service chooses the folders of its archives itself
            if (!forService && db.Storage is { Archive: true, ArchiveFolder.Length: > 0 } storage && !Path.IsPathFullyQualified(storage.ArchiveFolder))
                return @"write the whole path of the folder for the old traces, for example D:\Logs";
            switch (db.Kind)
            {
                case DatabaseKind.Local:
                    return null;
                case DatabaseKind.Sqlite or DatabaseKind.Csv:
                    if (db.Path.Length == 0) return db.Kind == DatabaseKind.Csv ? "choose the CSV file" : "choose the SQLite file";
                    if (db.Path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return $"\"{db.Path}\" cannot be a file";
                    if (forService) return Path.IsPathRooted(db.Path) || db.Path.Split('\\', '/').Any(p => p == "..") ? "the service uses only files inside its own Files folder: write a name, or a folder and a name, inside it" : null;
                    return Path.IsPathFullyQualified(db.Path) ? null : @"write the whole path of the file, for example D:\Logs\syslog.db";
                default:
                    if (db.Connection.Length == 0) return "write the connection string of the server";
                    System.Data.Common.DbConnectionStringBuilder builder;
                    try { builder = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = db.Connection }; }
                    catch (ArgumentException) { return "the connection string is not valid. Example: Server=sql1;Database=logs;User Id=syslog"; }
                    if (builder.ContainsKey("password") || builder.ContainsKey("pwd")) return "write the password in its own box, not in the connection string: the connection string is saved as it is";
                    if (!System.Text.RegularExpressions.Regex.IsMatch(db.Table, "^[A-Za-z_][A-Za-z0-9_]{0,62}$")) return "the name of the table can only have letters, digits and _";
                    return null;
            }
        }

        private static string ResendProblem(ResendOptions resend, List<PipelineNode> inputs)
        {
            if (resend.Host.Length == 0) return "write the address of the server";
            if (Uri.CheckHostName(resend.Host) == UriHostNameType.Unknown) return $"\"{resend.Host}\" is not an address";
            if (!Services.SettingsService.IsPort(resend.Port)) return "the port must be between 1 and 65535";
            var self = resend.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || resend.Host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)
                || IPAddress.TryParse(resend.Host, out var address) && (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any));
            var port = inputs.Any(i => (resend.Protocol == ResendProtocol.Udp ? i.Input.UdpPort : i.Input.TcpPort) == resend.Port);
            return self && port ? "it would send the traces back to an input of this pipeline, and they would go round for ever" : null;
        }
    }
}
