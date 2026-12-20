using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Media;
using SyslogHmi.Models;
using SyslogHmi.Services;

namespace SyslogHmi.ViewModels
{
    /// <summary>A kind of box, in the list on the left of the editor.</summary>
    public sealed record PaletteItem(NodeKind Kind, string Name, string Hint, bool HasInput, bool HasOutput);

    /// <summary>A box in the canvas, and its properties on the right.</summary>
    public sealed class PipelineNodeViewModel : ViewModelBase
    {
        public const double Width = 170;
        public const double Height = 74;
        public const double PinY = Height / 2;

        private readonly PipelineNode _node;
        private readonly PipelineMode _mode;
        private bool _loading;

        public PipelineNodeViewModel(PipelineNode node, PipelineMode mode = PipelineMode.Live)
        {
            _node = node;
            _mode = mode;
            TestCommand = new AsyncRelayCommand(TestAsync, () => CanTest);
            ForgetPasswordCommand = new RelayCommand(_ =>
            {
                (_node.Database.Password, _node.Database.HasPassword, _node.Database.ProtectedPassword) = ("", false, null);
                Changed(nameof(DatabasePassword));
                OnPropertyChanged(nameof(PasswordHint));
            }, _ => _node.Database?.HasPassword == true);
            FilterMenu = RuleField.All.Select(field => new FilterMenuItem(field.Name, field.Hint,
                new RelayCommand(_ => AddFilter(new RuleFilterViewModel(field)), _ => !Filters.Any(f => f.HasOptions && f.Field.Property == field.Property)))).ToList();
            RemoveFilterCommand = new RelayCommand(filter =>
            {
                Filters.Remove((RuleFilterViewModel)filter);
                Changed();
            });
            _loading = true;
            foreach (var condition in node.Filter?.Conditions ?? []) AddFilter(RuleFilterViewModel.From(condition));
            _loading = false;
        }

        /// <summary>Something of the box changed: the editor checks the pipeline again.</summary>
        public event EventHandler Edited;

        public string Id => _node.Id;
        public NodeKind Kind => _node.Kind;
        public string KindName => Pipeline.NameOf(Kind, _mode);
        public string Hint => Pipeline.HintOf(Kind, _mode);
        public bool HasInput => _node.HasInput;
        public bool HasOutput => _node.HasOutput;
        public bool IsInput => Kind == NodeKind.Input;
        public bool IsFilter => Kind is NodeKind.Filter or NodeKind.Discard;
        public bool IsTab => Kind == NodeKind.ShowInTab;
        public bool IsFile => Kind == NodeKind.StoreInFile;
        public bool IsResend => Kind == NodeKind.Resend;
        public bool IsStore => Kind == NodeKind.StoreInDb;
        public bool IsSource => Kind == NodeKind.Source;
        public bool IsDatabaseBox => IsStore || IsSource;
        public bool IsAnalysis => _mode == PipelineMode.Analysis;
        public bool IsLive => !IsAnalysis;

        public string Title { get => _node.Title; set { _node.Title = value ?? ""; Changed(); } }

        public double X { get => _node.X; set { _node.X = Math.Max(0, Math.Round(value)); OnPropertyChanged(); } }
        public double Y { get => _node.Y; set { _node.Y = Math.Max(0, Math.Round(value)); OnPropertyChanged(); } }

        public bool IsSelected { get; set => SetProperty(ref field, value); }

        /// <summary>Color of the box, by what it does.</summary>
        public Brush Fill => new SolidColorBrush(Kind switch
        {
            NodeKind.Input or NodeKind.Source => Color.FromRgb(0x2B, 0x5C, 0xB8),
            NodeKind.Discard or NodeKind.Filter => Color.FromRgb(0x6A, 0x4C, 0xB0),
            NodeKind.ShowInTab => Color.FromRgb(0x2F, 0x7D, 0x5B),
            NodeKind.Resend => Color.FromRgb(0xB0, 0x5A, 0x1E),
            _ => Color.FromRgb(0x3E, 0x56, 0x6E)
        });

        /// <summary>One line about its options, under the title.</summary>
        public string Summary => Kind switch
        {
            NodeKind.Input => $"TCP {InputTcp} · UDP {InputUdp}" + (InputLocalOnly ? " · local" : ""),
            NodeKind.Discard or NodeKind.Filter => Filters.Count == 0 ? "No conditions" : Filters.Count == 1 ? "1 condition" : $"{(FilterMatch == ConditionMatch.Any ? "Any" : "All")} of {Filters.Count} conditions",
            NodeKind.StoreInFile => FileName,
            NodeKind.Resend => $"{ResendProtocol.ToString().ToUpperInvariant()} {(ResendHost.Length > 0 ? ResendHost : "?")}:{ResendPort}",
            NodeKind.ShowInTab => IsAnalysis ? "Results tab" : "Live tab",
            _ => DatabaseSummary
        };

        private string DatabaseSummary => DatabaseKind switch
        {
            DatabaseKind.Local => "Local database",
            DatabaseKind.Sqlite or DatabaseKind.Csv => DatabasePath.Length > 0 ? System.IO.Path.GetFileName(DatabasePath) : DatabaseOptions.NameOf(DatabaseKind),
            _ => $"{DatabaseOptions.NameOf(DatabaseKind)} · {DatabaseTable}"
        };

        /// <summary>The traces a tab shows or the local database has; for the rest, those that went into it while it runs.</summary>
        public string CountText { get; private set => SetProperty(ref field, value); } = string.Empty;

        internal void ShowCount(long? count) => CountText = count is { } c ? $"{c.ToString("N0", CultureInfo.CurrentCulture)} {CountName}" : string.Empty;

        private string CountName => Kind switch
        {
            NodeKind.Input => "received",
            NodeKind.Filter or NodeKind.Discard => "checked",
            NodeKind.ShowInTab => "in the list",
            NodeKind.StoreInDb when IsLocalDatabase => "stored",
            _ => "traces"
        };

        // Input
        public int InputTcp { get => _node.Input?.TcpPort ?? 0; set { _node.Input.TcpPort = value; Changed(); } }
        public int InputUdp { get => _node.Input?.UdpPort ?? 0; set { _node.Input.UdpPort = value; Changed(); } }
        public bool InputLocalOnly { get => _node.Input?.LocalOnly ?? false; set { _node.Input.LocalOnly = value; Changed(); } }

        // Filter and Discard
        public ObservableCollection<RuleFilterViewModel> Filters { get; } = [];
        public IReadOnlyList<FilterMenuItem> FilterMenu { get; }
        public ICommand RemoveFilterCommand { get; }

        public ConditionMatch FilterMatch { get => _node.Filter?.Match ?? default; set { _node.Filter.Match = value; Changed(); } }

        public string FilterHint => (Kind == NodeKind.Discard
            ? "The traces that meet these conditions are taken out. The rest go on."
            : "Only the traces that meet these conditions go on.") + " To mix and with or, put one filter after another.";

        // Show in tab
        public string TabKeepLabel => IsAnalysis ? "Traces in the list, the newest ones (0: all)" : "Traces in the list (1,000 to 2,000,000)";
        public int TabKeep { get => _node.Tab?.Keep ?? 0; set { _node.Tab.Keep = value; Changed(); } }
        public int TabKeepInService { get => _node.Tab?.KeepInService ?? 0; set { _node.Tab.KeepInService = value; Changed(); } }

        // Store in DB and Source
        public DatabaseKind DatabaseKind
        {
            get => _node.Database?.Kind ?? default;
            set
            {
                _node.Database.Kind = value;
                if (IsStore) _node.Database.Storage ??= new StorageSettings();
                Changed();
                foreach (var name in new[] { nameof(IsLocalDatabase), nameof(IsFileDatabase), nameof(IsServer), nameof(IsCsv), nameof(HasFullLimits), nameof(HasDaysOnly), nameof(PathHint), nameof(ConnectionHint), nameof(CanTest) })
                    OnPropertyChanged(name);
                TestStatus = string.Empty;
            }
        }

        public bool IsLocalDatabase => DatabaseKind == DatabaseKind.Local;
        public bool IsFileDatabase => DatabaseKind is DatabaseKind.Sqlite or DatabaseKind.Csv;
        public bool IsServer => _node.Database?.IsServer ?? false;
        public bool IsCsv => DatabaseKind == DatabaseKind.Csv;
        public bool CanTest => !IsLocalDatabase && !IsCsv;

        /// <summary>The local database or a SQLite file: all the limits and the archives.</summary>
        public bool HasFullLimits => IsStore && DatabaseKind is DatabaseKind.Local or DatabaseKind.Sqlite;

        /// <summary>A server: only the days.</summary>
        public bool HasDaysOnly => IsStore && IsServer;

        public IReadOnlyList<Choice<DatabaseKind>> DatabaseKinds => (IsStore ? Enum.GetValues<DatabaseKind>().Where(k => k != DatabaseKind.Csv) : Enum.GetValues<DatabaseKind>())
            .Select(k => new Choice<DatabaseKind>(DatabaseOptions.NameOf(k), k)).ToList();

        public string DatabasePath { get => _node.Database?.Path ?? ""; set { _node.Database.Path = value ?? ""; Changed(); } }
        public string DatabaseConnection { get => _node.Database?.Connection ?? ""; set { _node.Database.Connection = value ?? ""; Changed(); TestStatus = string.Empty; } }
        public string DatabaseTable { get => _node.Database?.Table ?? ""; set { _node.Database.Table = value ?? ""; Changed(); } }
        public int DatabaseLimit { get => _node.Database?.Limit ?? 0; set { _node.Database.Limit = value; Changed(); } }

        /// <summary>A new password; empty keeps the one it has.</summary>
        public string DatabasePassword
        {
            get => _node.Database?.Password ?? "";
            set
            {
                _node.Database.Password = value ?? "";
                _node.Database.HasPassword |= _node.Database.Password.Length > 0;
                Changed();
                OnPropertyChanged(nameof(PasswordHint));
            }
        }

        public string PasswordHint => _node.Database?.HasPassword == true && DatabasePassword.Length == 0
            ? "It has a password, kept encrypted. Write another one to change it"
            : "Kept encrypted for your Windows user. Never inside the connection, the pipeline files or the web page";

        /// <summary>Takes out the password the box has.</summary>
        public ICommand ForgetPasswordCommand { get; }

        public string PathHint => IsCsv ? "CSV file exported by this application or by another one, with its columns in the first line"
            : IsSource ? "The SQLite file of another DilanSyslogHmi, or one written by a Store in DB box"
            : "SQLite file. It is made if it is not there. Its old traces are archived in a folder next to it";

        public string ConnectionHint => DatabaseKind switch
        {
            DatabaseKind.SqlServer => @"Example: Server=myserver;Database=Syslog;User Id=syslog;TrustServerCertificate=true. Or Integrated Security=true",
            DatabaseKind.PostgreSql => "Example: Host=myserver;Database=syslog;Username=syslog",
            _ => "Example: Server=myserver;Database=syslog;User ID=syslog"
        };

        public string TestStatus { get; private set => SetProperty(ref field, value); } = string.Empty;

        /// <summary>Connects from this computer and makes the table if it is not there.</summary>
        public ICommand TestCommand { get; }

        /// <summary>Where relative files of SQLite go; set by the editor.</summary>
        internal string FilesFolder { get; set; } = string.Empty;

        private async Task TestAsync()
        {
            TestStatus = "Connecting...";
            var options = ToNode().Database;
            try
            {
                var place = await Task.Run(() =>
                {
                    using var database = TraceDatabase.Open(options, FilesFolder);
                    database.Test();
                    return $"{database.Place}: {database.Count():N0} traces";
                });
                TestStatus = $"It works. {place}";
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.IO.IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                TestStatus = ex.Message;
            }
        }

        // Limits of Store in DB
        private StorageSettings Storage => _node.Database?.Storage ?? new StorageSettings();
        public int KeepDays { get => Storage.KeepDays; set { Storage.KeepDays = value; Changed(); } }
        public int MaxSizeMb { get => Storage.MaxSizeMb; set { Storage.MaxSizeMb = value; Changed(); } }
        public int CleanEveryDays { get => Storage.CleanEveryDays; set { Storage.CleanEveryDays = value; Changed(); } }
        public int CleanHour { get => Storage.CleanHour; set { Storage.CleanHour = value; Changed(); } }
        public bool Archive { get => Storage.Archive; set { Storage.Archive = value; Changed(); } }
        public ArchiveCompression Compression { get => Storage.Compression; set { Storage.Compression = value; Changed(); } }
        public string ArchiveFolder { get => Storage.ArchiveFolder; set { Storage.ArchiveFolder = value ?? ""; Changed(); } }
        public int KeepArchivesDays { get => Storage.KeepArchivesDays; set { Storage.KeepArchivesDays = value; Changed(); } }
        public int MaxArchivesMb { get => Storage.MaxArchivesMb; set { Storage.MaxArchivesMb = value; Changed(); } }

        // Store in file
        public string FileFolder { get => _node.File?.Folder ?? ""; set { _node.File.Folder = value ?? ""; Changed(); } }
        public string FileName { get => _node.File?.FileName ?? ""; set { _node.File.FileName = value ?? ""; Changed(); } }
        public FileRolling FileRolling { get => _node.File?.Rolling ?? default; set { _node.File.Rolling = value; Changed(); } }
        public int FileMaxMb { get => _node.File?.MaxFileMb ?? 0; set { _node.File.MaxFileMb = value; Changed(); } }
        public int FileKeep { get => _node.File?.KeepFiles ?? 0; set { _node.File.KeepFiles = value; Changed(); } }
        public int FileKeepDays { get => _node.File?.KeepDays ?? 0; set { _node.File.KeepDays = value; Changed(); } }
        public FileFormat FileFormat { get => _node.File?.Format ?? default; set { _node.File.Format = value; Changed(); OnPropertyChanged(nameof(IsTemplate)); } }
        public string FileTemplate { get => _node.File?.Template ?? ""; set { _node.File.Template = value ?? ""; Changed(); } }
        public bool IsTemplate => FileFormat == FileFormat.Text;

        /// <summary>What a file is called now, for the hint.</summary>
        public string FileExample
        {
            get
            {
                if (_node.File == null) return string.Empty;
                var name = FileName.Trim();
                var extension = System.IO.Path.GetExtension(name);
                var date = FileRolling switch { FileRolling.Hour => "-yyyyMMddHH", FileRolling.Day => "-yyyyMMdd", FileRolling.Month => "-yyyyMM", _ => "" };
                return $"Files like {name[..^extension.Length]}{(date.Length > 0 ? DateTime.Now.ToString(date, CultureInfo.InvariantCulture) : "")}{extension}" +
                    (FileMaxMb > 0 ? $", then {name[..^extension.Length]}{(date.Length > 0 ? DateTime.Now.ToString(date, CultureInfo.InvariantCulture) : "")}_001{extension} when it reaches {FileMaxMb} MB" : "");
            }
        }

        // Resend
        public string ResendHost { get => _node.Resend?.Host ?? ""; set { _node.Resend.Host = value ?? ""; Changed(); } }
        public int ResendPort { get => _node.Resend?.Port ?? 0; set { _node.Resend.Port = value; Changed(); } }
        public ResendProtocol ResendProtocol { get => _node.Resend?.Protocol ?? default; set { _node.Resend.Protocol = value; Changed(); } }
        public ResendFormat ResendFormat { get => _node.Resend?.Format ?? default; set { _node.Resend.Format = value; Changed(); } }

        public static IReadOnlyList<Choice<int>> Periods => StorageViewModel.Periods;
        public static IReadOnlyList<Choice<int>> Hours => StorageViewModel.Hours;
        public static IReadOnlyList<Choice<ArchiveCompression>> Compressions => StorageViewModel.Compressions;

        public static IReadOnlyList<Choice<FileRolling>> Rollings { get; } =
            [new("A new file each day", FileRolling.Day), new("Each hour", FileRolling.Hour), new("Each month", FileRolling.Month), new("Always the same file", FileRolling.Never)];

        public static IReadOnlyList<Choice<FileFormat>> Formats { get; } =
            [new("Text, with a template", FileFormat.Text), new("As received", FileFormat.Original), new("CSV", FileFormat.Csv), new("JSON lines", FileFormat.JsonLines)];

        public static IReadOnlyList<Choice<ResendProtocol>> Protocols { get; } = [new("UDP", ResendProtocol.Udp), new("TCP", ResendProtocol.Tcp)];

        public static IReadOnlyList<Choice<ResendFormat>> ResendFormats { get; } =
            [new("As received", ResendFormat.Original), new("RFC 5424", ResendFormat.Rfc5424), new("RFC 3164 (BSD)", ResendFormat.Rfc3164)];

        /// <summary>What a condition of the box lacks; empty when they are complete.</summary>
        public string FilterProblem => Filters.Select(f => f.Problem).FirstOrDefault(p => p.Length > 0) is { } problem ? $"{Title}: {problem}" : string.Empty;

        /// <summary>The box as it is now.</summary>
        public PipelineNode ToNode()
        {
            // A condition half written is left out: the editor says what it lacks
            if (_node.Filter != null) _node.Filter.Conditions = Filters.Where(f => f.Problem.Length == 0).Select(f => f.ToCondition()).ToList();
            return _node;
        }

        private void AddFilter(RuleFilterViewModel filter)
        {
            filter.PropertyChanged += (_, _) => Changed();
            Filters.Add(filter);
            Changed();
        }

        private void Changed([System.Runtime.CompilerServices.CallerMemberName] string property = null)
        {
            if (_loading) return;
            OnPropertyChanged(property);
            OnPropertyChanged(nameof(Summary));
            if (IsFile) OnPropertyChanged(nameof(FileExample));
            Edited?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>An arrow between two boxes: from the circle on the right of one to the circle on the left of the other.</summary>
    public sealed class PipelineLinkViewModel : ViewModelBase
    {
        public PipelineLinkViewModel(PipelineNodeViewModel from, PipelineNodeViewModel to)
        {
            From = from;
            To = to;
            PropertyChangedEventHandler moved = (_, e) => { if (e.PropertyName is nameof(PipelineNodeViewModel.X) or nameof(PipelineNodeViewModel.Y)) OnPropertyChanged(nameof(Geometry)); };
            from.PropertyChanged += moved;
            to.PropertyChanged += moved;
        }

        public PipelineNodeViewModel From { get; }
        public PipelineNodeViewModel To { get; }

        public bool IsSelected { get; set => SetProperty(ref field, value); }

        public string Tip => $"From {From.Title} to {To.Title}. Select it and press Delete to remove it";

        public Geometry Geometry => Curve(From.X + PipelineNodeViewModel.Width, From.Y + PipelineNodeViewModel.PinY, To.X, To.Y + PipelineNodeViewModel.PinY);

        /// <summary>A soft curve that leaves to the right and arrives from the left.</summary>
        public static Geometry Curve(double x1, double y1, double x2, double y2)
        {
            var bend = Math.Max(40, Math.Abs(x2 - x1) / 2);
            var figure = new PathFigure { StartPoint = new(x1, y1) };
            figure.Segments.Add(new BezierSegment(new(x1 + bend, y1), new(x2 - bend, y2), new(x2, y2), true));
            var geometry = new PathGeometry([figure]);
            geometry.Freeze();
            return geometry;
        }
    }
}
