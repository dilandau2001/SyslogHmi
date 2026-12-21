using Microsoft.Data.Sqlite;
using SyslogHmi.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SyslogHmi.Extensions;

namespace SyslogHmi.Services
{
    /// <summary>
    /// Sealed service class providing SQLite-based persistence for syslog messages and color rules.
    /// Manages database initialization, message storage/retrieval, color rule management, and connection lifecycle.
    /// Supports both synchronous and asynchronous disposal.
    /// </summary>
    public sealed class DatabaseService : ITraceStore, IDisposable, IAsyncDisposable
    {
        /// <summary>
        /// The file path where the SQLite database is stored.
        /// Located in the application data directory by default.
        /// </summary>
        private readonly string _databasePath;

        /// <summary>
        /// The SQLite database connection maintained throughout the service lifetime.
        /// </summary>
        private readonly SqliteConnection _connection;

        /// <summary>A SQLite connection must not be used from two threads: every write goes through this lock.</summary>
        private readonly object _writeLock = new();

        /// <summary>
        /// Initializes a new instance of the DatabaseService class.
        /// Creates the database file if it doesn't exist and initializes the required schema.
        /// Sets up SQLite connection with optimized performance settings (WAL mode, NORMAL synchronous).
        /// </summary>
        /// <param name="databaseName">The name of the database file. Default is "syslog_messages.db".</param>
        public DatabaseService(string databaseName = "syslog_messages.db")
        {
            // A bare name goes to the data folder; a full path is used as it is
            _databasePath = System.IO.Path.IsPathRooted(databaseName) ? databaseName : AppPaths.File(databaseName);

            // Ensure the directory exists before creating the connection
            EnsureDirectoryExists();

            // Create and open the SQLite connection
            _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath, Pooling = false }.ToString());
            InitializeDatabase();
            _checkpointer = new SqliteConnection(_connection.ConnectionString);
            _checkpointer.Open();
            _checkpoints = new Timer(_ => Checkpoint(), null, CheckpointEvery, Timeout.InfiniteTimeSpan);
        }

        private static readonly TimeSpan CheckpointEvery = TimeSpan.FromSeconds(1);
        private readonly SqliteConnection _checkpointer;
        private readonly Timer _checkpoints;
        private bool _closed;

        /// <summary>
        /// Copies the log of the last writes to the database file. SQLite would do it in the middle of a write, and
        /// the reception would wait for it; here it is done on a connection of its own, which does not stop writing.
        /// </summary>
        private void Checkpoint()
        {
            lock (_checkpointer)
            {
                if (_closed) return;
                try
                {
                    using var command = _checkpointer.CreateCommand();
                    command.CommandText = "PRAGMA wal_checkpoint(PASSIVE)";
                    command.ExecuteNonQuery();
                }
                catch (SqliteException)
                {
                    // It is tried again in a moment
                }

                _checkpoints.Change(CheckpointEvery, Timeout.InfiniteTimeSpan);
            }
        }

        private void CloseCheckpoints()
        {
            lock (_checkpointer)
            {
                if (_closed) return;
                _closed = true;
                _checkpoints.Dispose();
                _checkpointer.Dispose();
            }
        }

        /// <summary>
        /// Ensures that the directory for the database file exists.
        /// Creates the directory if it doesn't exist to prevent file creation errors.
        /// </summary>
        private void EnsureDirectoryExists()
        {
            var directory = System.IO.Path.GetDirectoryName(_databasePath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }
        }

        /// <summary>
        /// Initializes the SQLite database with optimized performance settings and required schema.
        /// Opens the connection, enables Write-Ahead Logging (WAL) and NORMAL synchronous mode for improved performance.
        /// Creates three tables if they don't exist: SyslogMessages, ColorRules, and ColorRuleConditions.
        /// </summary>
        /// <remarks>
        /// PRAGMA settings explained:
        /// - journal_mode=WAL: Enables Write-Ahead Logging for better concurrency and performance
        /// - synchronous=NORMAL: Reduces sync overhead while maintaining data integrity
        /// ColorRuleConditions.RuleId is defined as a foreign key referencing ColorRules.Id.
        /// </remarks>
        private void InitializeDatabase()
        {   
            _connection.Open();

            // Enable high-performance SQLite settings
            using (var walCommand = _connection.CreateCommand())
            {
                walCommand.CommandText = """
                    PRAGMA auto_vacuum=INCREMENTAL; -- Lets the file shrink little by little. An older database gets it in ReturnSpace
                    PRAGMA journal_mode=WAL;
                    PRAGMA synchronous=NORMAL;
                    PRAGMA wal_autocheckpoint=0; -- Done apart, by Checkpoint
                    PRAGMA journal_size_limit=67108864;
                    """;
                walCommand.ExecuteNonQuery();
            }

            // Create the schema (tables) if they don't exist
            using (var command = _connection.CreateCommand())
            {
                command.CommandText = 
                """
                    CREATE TABLE IF NOT EXISTS SyslogMessages (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Timestamp TEXT NOT NULL,
                    Hostname TEXT,
                    AppName TEXT,
                    ProcessId INTEGER,
                    MessageId TEXT,
                    Severity INTEGER,
                    Facility INTEGER,
                    SeverityName TEXT,
                    FacilityName TEXT,
                    Message TEXT,
                    FullMessage TEXT,
                    ReceivedTime TEXT NOT NULL,
                    Source TEXT NOT NULL DEFAULT ''
                    );

                    CREATE TABLE IF NOT EXISTS ColorRules (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL,
                    MatchType TEXT NOT NULL,
                    MatchValue TEXT,
                    BackgroundColor TEXT,
                    ForegroundColor TEXT,
                    IsActive INTEGER DEFAULT 1,
                    Priority INTEGER DEFAULT 0
                    );

                    CREATE TABLE IF NOT EXISTS ColorRuleConditions (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    RuleId INTEGER NOT NULL,
                    PropertyName TEXT NOT NULL,
                    ComparisonType INTEGER NOT NULL,
                    ComparisonValue TEXT,
                    CaseSensitive INTEGER DEFAULT 0,
                    AlternativeValues TEXT,
                    FOREIGN KEY(RuleId) REFERENCES ColorRules(Id)
                    );

                    CREATE TABLE IF NOT EXISTS Maintenance (
                    Name TEXT PRIMARY KEY,
                    Value TEXT NOT NULL
                    );

                    CREATE INDEX IF NOT EXISTS IX_SyslogMessages_ReceivedTime ON SyslogMessages(ReceivedTime);
                    CREATE INDEX IF NOT EXISTS IX_SyslogMessages_Severity ON SyslogMessages(Severity, Id);
                """;

                command.ExecuteNonQuery();
            }

            Migrate();
        }

        /// <summary>Brings a database of an earlier version up to date.</summary>
        private void Migrate()
        {
            var version = Convert.ToInt32(Scalar("PRAGMA user_version"));
            if (version >= 3) return;

            using var transaction = _connection.BeginTransaction();
            AddColumn("SyslogMessages", "Source", "TEXT NOT NULL DEFAULT ''");
            if (version < 1) MigrateFrom100();
            // Syslog has no unknown severity: 1.0.1 stored -1 when the priority was not valid, and RFC 3164 says notice
            Execute("UPDATE SyslogMessages SET Severity = 5, SeverityName = 'Notice' WHERE Severity = -1");
            Execute("PRAGMA user_version = 3");
            transaction.Commit();
        }

        private void AddColumn(string table, string column, string definition)
        {
            if (Convert.ToInt32(Scalar($"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}'")) == 0)
                Execute($"ALTER TABLE {table} ADD COLUMN {column} {definition}");
        }

        private void MigrateFrom100()
        {

            // 1.0.0 did not store bold and italic
            foreach (var column in new[] { "IsBold", "IsItalic" }) AddColumn("ColorRules", column, "INTEGER DEFAULT 0");

            // 1.0.0 stored Local0..Local7 as 8..15 (their position in the list) instead of 16..23, so those rules never matched
            using (var command = _connection.CreateCommand())
            {
                command.CommandText = "SELECT Id, ComparisonValue, AlternativeValues FROM ColorRuleConditions WHERE PropertyName = 'Facility'";
                var fixes = new List<(long Id, string Value, string Others)>();
                using (var reader = command.ExecuteReader())
                    while (reader.Read())
                        fixes.Add((reader.GetInt64(0), FixFacility(reader[1].ToString()),
                            string.Join("|", reader[2].ToString()!.Split('|').Select(FixFacility))));
                foreach (var fix in fixes)
                {
                    using var update = _connection.CreateCommand();
                    update.CommandText = "UPDATE ColorRuleConditions SET ComparisonValue = @value, AlternativeValues = @others WHERE Id = @id";
                    update.Parameters.AddWithValue("@value", fix.Value);
                    update.Parameters.AddWithValue("@others", fix.Others);
                    update.Parameters.AddWithValue("@id", fix.Id);
                    update.ExecuteNonQuery();
                }
            }
        }

        private static string FixFacility(string value) =>
            int.TryParse(value, out var number) && number is >= 8 and <= 15 ? (number + 8).ToString() : value;

        private object Scalar(string sql)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            return command.ExecuteScalar();
        }

        private void Execute(string sql)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        /// <summary>
        /// A connection of its own that cannot write. Reading never blocks the thread that saves the traces, and
        /// no query, typed or written by the AI, can change the database or reach another file.
        /// </summary>
        private SqliteConnection OpenReader()
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = _databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            connection.Open();
            SQLitePCL.raw.sqlite3_limit(connection.Handle, SQLitePCL.raw.SQLITE_LIMIT_ATTACHED, 0);
            return connection;
        }

        public string Place => "this computer";

        /// <summary>Changes when the color rules do.</summary>
        public long RulesVersion => Interlocked.Read(ref _rulesVersion);
        private long _rulesVersion;

        public ImportResult Import(string path, string source, CancellationToken cancellationToken) => new CsvImporter(this).Import(path, source, cancellationToken);

        int ITraceStore.DeleteImported() => DeleteImported();

        internal string Path => _databasePath;

        /// <summary>Folder of the database file.</summary>
        internal string Folder => System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_databasePath));

        private readonly Lock _countLock = new();
        private long _countBase = -1; // Traces there were when they were counted, less the changes until then
        private long _changes; // Traces added less traces deleted since the database was opened

        /// <summary>Stored traces. They are only counted the first time: with many millions it takes seconds.</summary>
        public long GetTotalMessageCount()
        {
            lock (_countLock)
            {
                if (_countBase < 0)
                {
                    using var connection = OpenReader();
                    long changes;
                    SqliteTransaction moment;
                    lock (_writeLock) // Only to take the moment: the count itself does not stop the reception
                    {
                        changes = Interlocked.Read(ref _changes);
                        moment = connection.BeginTransaction(true);
                        Number(connection, "SELECT COUNT(*) FROM (SELECT 1 FROM SyslogMessages LIMIT 1)");
                    }

                    using (moment) _countBase = Number(connection, "SELECT COUNT(*) FROM SyslogMessages") - changes;
                }

                return _countBase + Interlocked.Read(ref _changes);
            }
        }

        private static long Number(SqliteConnection connection, string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return command.ExecuteScalar() is long number ? number : 0;
        }

        /// <summary>Bytes of the database files on disk.</summary>
        public long GetSizeOnDisk()
        {
            long size = 0;
            foreach (var file in new[] { _databasePath, _databasePath + "-wal" })
                if (File.Exists(file)) size += new FileInfo(file).Length;
            return size;
        }

        /// <summary>Bytes of the database in use. The file also has the space of the deleted traces, for the next ones.</summary>
        public long GetUsedSize()
        {
            using var connection = OpenReader();
            return (Number(connection, "PRAGMA page_count") - Number(connection, "PRAGMA freelist_count")) * Number(connection, "PRAGMA page_size");
        }

        /// <summary>Deletes every stored trace and returns the space to the disk. The color rules stay.</summary>
        public void DeleteAllMessages()
        {
            lock (_writeLock)
            {
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = "DELETE FROM SyslogMessages";
                    Interlocked.Add(ref _changes, -command.ExecuteNonQuery());
                }

                Execute("VACUUM");
            }
        }

        /// <summary>When the trace that has been here the longest arrived; null if there are none.</summary>
        public DateTime? GetOldestReceived()
        {
            using var connection = OpenReader();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT MIN(ReceivedTime) FROM SyslogMessages";
            return command.ExecuteScalar() is string date ? ParseUtc(date) : null;
        }

        /// <summary>When the trace in this position arrived, counting from the oldest one.</summary>
        internal DateTime? GetReceivedAt(long position)
        {
            using var connection = OpenReader();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT ReceivedTime FROM SyslogMessages ORDER BY ReceivedTime LIMIT 1 OFFSET @position";
            command.Parameters.AddWithValue("@position", position);
            return command.ExecuteScalar() is string date ? ParseUtc(date) : null;
        }

        internal long GetLastId()
        {
            using var connection = OpenReader();
            return Number(connection, "SELECT MAX(Id) FROM SyslogMessages");
        }

        /// <summary>
        /// The traces received before a moment, oldest first. It reads in blocks: one long reading would not let SQLite
        /// reuse its log, which would grow with everything that arrives meanwhile.
        /// </summary>
        /// <param name="lastId">Without the ones stored after this one.</param>
        internal IEnumerable<SyslogMessage> ReadReceivedBefore(DateTime beforeUtc, long lastId, int block = 20_000)
        {
            var (time, id) = (string.Empty, long.MinValue);
            while (true)
            {
                var messages = new List<SyslogMessage>();
                using (var connection = OpenReader())
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = $"SELECT {TraceColumns} FROM SyslogMessages WHERE (ReceivedTime, Id) > (@time, @id) AND ReceivedTime < @before AND Id <= @last ORDER BY ReceivedTime, Id LIMIT @block";
                    command.Parameters.AddWithValue("@time", time);
                    command.Parameters.AddWithValue("@id", id);
                    command.Parameters.AddWithValue("@before", beforeUtc.ToString("o"));
                    command.Parameters.AddWithValue("@last", lastId);
                    command.Parameters.AddWithValue("@block", block);
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        messages.Add(MapReaderToMessage(reader));
                        (id, time) = (messages[^1].Id, reader.GetString(10));
                    }
                }

                foreach (var message in messages) yield return message;
                if (messages.Count < block) yield break;
            }
        }

        /// <summary>Deletes at most this many of the traces of <see cref="ReadReceivedBefore"/>. Returns how many.</summary>
        internal int DeleteReceivedBefore(DateTime beforeUtc, long lastId, int count)
        {
            lock (_writeLock)
            {
                using var command = _connection.CreateCommand();
                command.CommandText = "DELETE FROM SyslogMessages WHERE Id IN (SELECT Id FROM SyslogMessages WHERE ReceivedTime < @before AND Id <= @last ORDER BY ReceivedTime LIMIT @count)";
                command.Parameters.AddWithValue("@before", beforeUtc.ToString("o"));
                command.Parameters.AddWithValue("@last", lastId);
                command.Parameters.AddWithValue("@count", count);
                var deleted = command.ExecuteNonQuery();
                Interlocked.Add(ref _changes, -deleted);
                return deleted;
            }
        }

        /// <summary>
        /// Gives back to the disk the space of the deleted traces, if it is much. A part stays in the file: the
        /// traces that arrive will need it.
        /// </summary>
        /// <param name="maxSize">Size the file should not pass; 0 for none.</param>
        internal void ReturnSpace(long maxSize, CancellationToken cancellationToken)
        {
            long pages, free, pageSize;
            bool gradual;
            lock (_writeLock)
            {
                (pages, free, pageSize) = (Number(_connection, "PRAGMA page_count"), Number(_connection, "PRAGMA freelist_count"), Number(_connection, "PRAGMA page_size"));
                gradual = Number(_connection, "PRAGMA auto_vacuum") == 2;
            }

            var much = free * pageSize > 64L * 1024 * 1024 && free > pages / 5;
            var tooBig = maxSize > 0 && pages * pageSize > maxSize;
            if (!much && !tooBig) return;

            if (!gradual)
            {
                // Once in the life of a database of an older version: all of it at once, if it is not too long
                var used = (pages - free) * pageSize;
                if (used < 5L * 1024 * 1024 * 1024 && new DriveInfo(System.IO.Path.GetPathRoot(Folder)!).AvailableFreeSpace > used * 3)
                    lock (_writeLock) Execute("VACUUM");
                return;
            }

            var toReturn = much ? free - pages / 10 : 0;
            if (tooBig) toReturn = Math.Min(free, Math.Max(toReturn, pages - maxSize / pageSize));
            const int step = 500;
            for (; toReturn > 0; toReturn -= step)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (_writeLock)
                {
                    using var command = _connection.CreateCommand();
                    command.CommandText = $"PRAGMA incremental_vacuum({Math.Min(step, toReturn)})";
                    using var reader = command.ExecuteReader();
                    while (reader.Read()) { } // It returns a page with each row
                }

                Thread.Sleep(5); // The reception goes first
            }
        }

        /// <summary>A value the maintenance keeps between runs; null if there is none.</summary>
        internal string GetNote(string name)
        {
            using var connection = OpenReader();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Value FROM Maintenance WHERE Name = @name";
            command.Parameters.AddWithValue("@name", name);
            return command.ExecuteScalar() as string;
        }

        /// <param name="value">Null deletes it.</param>
        internal void SetNote(string name, string value)
        {
            lock (_writeLock)
            {
                using var command = _connection.CreateCommand();
                command.CommandText = value == null ? "DELETE FROM Maintenance WHERE Name = @name" : "INSERT OR REPLACE INTO Maintenance (Name, Value) VALUES (@name, @value)";
                command.Parameters.AddWithValue("@name", name);
                if (value != null) command.Parameters.AddWithValue("@value", value);
                command.ExecuteNonQuery();
            }
        }

        /// <summary>True if there are traces imported from a file with this name.</summary>
        public bool HasImport(string source)
        {
            using var connection = OpenReader();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT EXISTS (SELECT 1 FROM SyslogMessages WHERE Source = @source)";
            command.Parameters.AddWithValue("@source", source);
            return Convert.ToInt64(command.ExecuteScalar()) == 1;
        }

        /// <summary>Deletes the imported traces: those of one import, or all if no date is given. The received ones stay.</summary>
        public int DeleteImported(string source = null, DateTime? importedUtc = null)
        {
            lock (_writeLock)
            {
                using var command = _connection.CreateCommand();
                command.CommandText = "DELETE FROM SyslogMessages WHERE Source <> '' AND (@source IS NULL OR Source = @source) AND (@time IS NULL OR ReceivedTime = @time)";
                command.Parameters.AddWithValue("@source", (object)source ?? DBNull.Value);
                command.Parameters.AddWithValue("@time", (object)importedUtc?.ToString("o") ?? DBNull.Value);
                var deleted = command.ExecuteNonQuery();
                Interlocked.Add(ref _changes, -deleted);
                return deleted;
            }
        }

        #region ColorRules Methods

        /// <summary>
        /// Saves a color rule to the database.
        /// If the rule ID is 0, a new rule is created; otherwise, the existing rule is updated.
        /// Also saves or updates all associated color rule conditions.
        /// </summary>
        /// <param name="rule">The color rule to save.</param>
        public void SaveColorRule(ColorRule rule)
        {
            lock (_writeLock)
            {
                using var transaction = _connection.BeginTransaction();
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = """
                        INSERT OR REPLACE INTO ColorRules
                        (Id, Name, MatchType, MatchValue, BackgroundColor, ForegroundColor, IsActive, Priority, IsBold, IsItalic)
                        VALUES (@id, @name, @match, '', @bgColor, @fgColor, @isActive, @priority, @bold, @italic)
                        RETURNING Id
                        """;
                    command.Parameters.AddWithValue("@id", rule.Id > 0 ? rule.Id : DBNull.Value);
                    command.Parameters.AddWithValue("@name", rule.Name ?? "");
                    command.Parameters.AddWithValue("@match", rule.Match.ToString());
                    command.Parameters.AddWithValue("@bgColor", rule.Format.BackgroundColor ?? "");
                    command.Parameters.AddWithValue("@fgColor", rule.Format.ForegroundColor ?? "");
                    command.Parameters.AddWithValue("@isActive", rule.IsActive ? 1 : 0);
                    command.Parameters.AddWithValue("@priority", rule.Priority);
                    command.Parameters.AddWithValue("@bold", rule.Format.IsBold ? 1 : 0);
                    command.Parameters.AddWithValue("@italic", rule.Format.IsItalic ? 1 : 0);
                    rule.Id = Convert.ToInt32(command.ExecuteScalar());
                }

                SaveColorRuleConditions(rule);
                transaction.Commit();
                Interlocked.Increment(ref _rulesVersion);
            }
        }

        /// <summary>Stores the order of the rules; those that are not in the list go to the end.</summary>
        public void SaveColorRuleOrder(IReadOnlyList<int> ids)
        {
            lock (_writeLock)
            {
                using var transaction = _connection.BeginTransaction();
                Execute($"UPDATE ColorRules SET Priority = {ids.Count}");
                for (var i = 0; i < ids.Count; i++) Execute($"UPDATE ColorRules SET Priority = {i} WHERE Id = {ids[i]}");
                transaction.Commit();
                Interlocked.Increment(ref _rulesVersion);
            }
        }

        /// <summary>
        /// Saves the conditions associated with a color rule to the database.
        /// Deletes existing conditions and inserts new ones for atomic updates.
        /// </summary>
        /// <param name="rule">The color rule whose conditions should be saved.</param>
        private void SaveColorRuleConditions(ColorRule rule)
        {
            // Delete existing conditions for this rule to ensure clean replacement
            using (var command = _connection.CreateCommand())
            {
                command.CommandText = "DELETE FROM ColorRuleConditions WHERE RuleId = @ruleId";
                command.Parameters.AddWithValue("@ruleId", rule.Id);
                command.ExecuteNonQuery();
            }

            // Insert the new conditions
            if (rule.Conditions.Count > 0)
            {
                using var command = _connection.CreateCommand();
                foreach (var condition in rule.Conditions)
                {
                    command.CommandText = 
                     """
                        INSERT INTO ColorRuleConditions 
                        (RuleId, PropertyName, ComparisonType, ComparisonValue, CaseSensitive, AlternativeValues)
                        VALUES (@ruleId, @propName, @compType, @compValue, @caseSens, @altValues)
                     """;

                    command.Parameters.Clear();
                    command.Parameters.AddWithValue("@ruleId", rule.Id);
                    command.Parameters.AddWithValue("@propName", condition.PropertyName ?? "");
                    command.Parameters.AddWithValue("@compType", (int)condition.ComparisonType);
                    command.Parameters.AddWithValue("@compValue", condition.ComparisonValue ?? "");
                    command.Parameters.AddWithValue("@caseSens", condition.CaseSensitive ? 1 : 0);
                    command.Parameters.AddWithValue("@altValues", string.Join("|", condition.AlternativeValues));

                    command.ExecuteNonQuery();
                }
            }
        }

        /// <summary>
        /// Retrieves all color rules from the database, sorted by priority in ascending order.
        /// Automatically loads all conditions associated with each rule.
        /// </summary>
        /// <returns>A list of all color rules with their conditions.</returns>
        public List<ColorRule> GetAllColorRules()
        {
            lock (_writeLock) return ReadColorRules();
        }

        private List<ColorRule> ReadColorRules()
        {
            var rules = new List<ColorRule>();

            using var command = _connection.CreateCommand();
            command.CommandText = """
                                                      SELECT Id, Name, BackgroundColor, ForegroundColor, IsActive, Priority, IsBold, IsItalic, MatchType
                                                      FROM ColorRules
                                                      ORDER BY Priority ASC

                                  """;

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var rule = new ColorRule
                {
                    Id = Convert.ToInt32(reader["Id"]),
                    Name = reader["Name"].ToString() ?? "",
                    Match = reader["MatchType"].ToString() == nameof(ConditionMatch.Any) ? ConditionMatch.Any : ConditionMatch.All,
                    Format = new ColorFormat(
                        reader["BackgroundColor"].ToString() ?? "",
                        reader["ForegroundColor"].ToString() ?? "",
                        reader["IsBold"] is 1L,
                        reader["IsItalic"] is 1L
                    ),
                    IsActive = Convert.ToInt32(reader["IsActive"]) == 1,
                    Priority = Convert.ToInt32(reader["Priority"])
                };

                // Load conditions for this rule
                LoadColorRuleConditions(rule);
                rules.Add(rule);
            }

            return rules;
        }

        /// <summary>
        /// Loads all conditions associated with a specific color rule from the database.
        /// Populates the rule's Conditions collection.
        /// </summary>
        /// <param name="rule">The color rule whose conditions should be loaded.</param>
        private void LoadColorRuleConditions(ColorRule rule)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                                                      SELECT PropertyName, ComparisonType, ComparisonValue, CaseSensitive, AlternativeValues
                                                      FROM ColorRuleConditions
                                                      WHERE RuleId = @ruleId

                                  """;
            command.Parameters.AddWithValue("@ruleId", rule.Id);

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var condition = new ColorCondition
                {
                    PropertyName = reader["PropertyName"].ToString() ?? "",
                    ComparisonType = (ComparisonType)Convert.ToInt32(reader["ComparisonType"]),
                    ComparisonValue = reader["ComparisonValue"].ToString() ?? "",
                    CaseSensitive = Convert.ToInt32(reader["CaseSensitive"]) == 1
                };

                // Parse alternative values from pipe-separated string
                var altValuesStr = reader["AlternativeValues"].ToString();
                if (!string.IsNullOrEmpty(altValuesStr))
                {
                    var altValues = altValuesStr.Split('|');
                    foreach (var alt in altValues)
                    {
                        if (!string.IsNullOrEmpty(alt))
                            condition.AlternativeValues.Add(alt);
                    }
                }

                rule.Conditions.Add(condition);
            }
        }

        /// <summary>
        /// Deletes a color rule and all its associated conditions from the database.
        /// Uses a transaction to ensure atomic operation.
        /// </summary>
        /// <param name="ruleId">The ID of the rule to delete.</param>
        public void DeleteColorRule(int ruleId)
        {
            lock (_writeLock) DeleteRule(ruleId);
            Interlocked.Increment(ref _rulesVersion);
        }

        private void DeleteRule(int ruleId)
        {
            using var transaction = _connection.BeginTransaction();
            try
            {
                // Delete all conditions for this rule
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = "DELETE FROM ColorRuleConditions WHERE RuleId = @ruleId";
                    command.Parameters.AddWithValue("@ruleId", ruleId);
                    command.ExecuteNonQuery();
                }

                // Delete the rule itself
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = "DELETE FROM ColorRules WHERE Id = @ruleId";
                    command.Parameters.AddWithValue("@ruleId", ruleId);
                    command.ExecuteNonQuery();
                }

                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        #endregion

        /// <summary>
        /// Dates are stored in UTC. Without RoundtripKind they came back as local time and were then shown
        /// with the time zone added twice.
        /// </summary>
        private static DateTime ParseUtc(object value) =>
            value is DateTime time ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : // From a server, which keeps them in UTC
            value is DateTimeOffset offset ? offset.UtcDateTime :
            DateTime.TryParseExact(value as string, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var exact) && exact.Kind == DateTimeKind.Utc ? exact : // The usual one, and faster
            DateTime.TryParse(value?.ToString(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ? date : DateTime.UnixEpoch;

        private const string TraceColumns = "Id, Timestamp, Hostname, AppName, ProcessId, MessageId, Severity, Facility, Message, FullMessage, ReceivedTime, Source";

        /// <summary>A trace from a query of <see cref="TraceColumns"/>.</summary>
        private static SyslogMessage MapReaderToMessage(SqliteDataReader reader)
        {
            string Text(int column) => reader.IsDBNull(column) ? string.Empty : reader.GetString(column);
            int Number(int column, int missing) => reader.IsDBNull(column) ? missing : reader.GetInt32(column);

            var message = new SyslogMessage
            {
                Id = reader.GetInt64(0),
                Timestamp = ParseUtc(Text(1)),
                Hostname = Text(2),
                AppName = Text(3),
                ProcessId = Number(4, 0),
                MessageId = Text(5),
                Severity = Number(6, -1).ToSyslogSeverity(),
                Facility = Number(7, -1).ToSyslogFacility(),
                Message = Text(8),
                FullMessage = Text(9),
                ReceivedTime = ParseUtc(Text(10)),
                Source = Text(11)
            };
            message.Compact();
            return message;
        }

        /// <summary>
        /// Saves multiple syslog messages to the database using optimized bulk insertion.
        /// Uses parameterized queries and a transaction for best performance and safety.
        /// </summary>
        /// <param name="messages">The enumerable of messages to save.</param>
        public void SaveMessagesBulk(IEnumerable<SyslogMessage> messages)
        {
            var syslogMessages = messages.ToList();
            if (syslogMessages.Count == 0) return; // Skip if no messages to insert

            lock (_writeLock) InsertMessages(syslogMessages);
        }

        private void InsertMessages(List<SyslogMessage> syslogMessages)
        {
            using var transaction = _connection.BeginTransaction();
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                                                  INSERT INTO SyslogMessages 
                                                  (Timestamp, Hostname, AppName, ProcessId, MessageId, Severity, Facility, 
                                                   SeverityName, FacilityName, Message, FullMessage, ReceivedTime, Source)
                                                  VALUES (@timestamp, @hostname, @appName, @processId, @messageId, 
                                                          @severity, @facility, @severityName, @facilityName, 
                                                          @message, @fullMessage, @receivedTime, @source)

                                  """;

            // Pre-create parameters for reuse (optimization)
            var pTimestamp = command.Parameters.Add("@timestamp", SqliteType.Text);
            var pHostname = command.Parameters.Add("@hostname", SqliteType.Text);
            var pAppName = command.Parameters.Add("@appName", SqliteType.Text);
            var pProcessId = command.Parameters.Add("@processId", SqliteType.Integer);
            var pMessageId = command.Parameters.Add("@messageId", SqliteType.Text);
            var pSeverity = command.Parameters.Add("@severity", SqliteType.Integer);
            var pFacility = command.Parameters.Add("@facility", SqliteType.Integer);
            var pSeverityName = command.Parameters.Add("@severityName", SqliteType.Text);
            var pFacilityName = command.Parameters.Add("@facilityName", SqliteType.Text);
            var pMessage = command.Parameters.Add("@message", SqliteType.Text);
            var pFullMessage = command.Parameters.Add("@fullMessage", SqliteType.Text);
            var pReceivedTime = command.Parameters.Add("@receivedTime", SqliteType.Text);
            var pSource = command.Parameters.Add("@source", SqliteType.Text);

            try
            {
                // Reuse the command object for each message (performance optimization)
                foreach (var message in syslogMessages)
                {
                    pTimestamp.Value = message.Timestamp.ToString("o");
                    pHostname.Value = message.Hostname ?? "";
                    pAppName.Value = message.AppName ?? "";
                    pProcessId.Value = message.ProcessId;
                    pMessageId.Value = message.MessageId ?? "";
                    pSeverity.Value = message.Severity;
                    pFacility.Value = message.Facility;
                    pSeverityName.Value = message.SeverityName ?? "";
                    pFacilityName.Value = message.FacilityName ?? "";
                    pMessage.Value = message.Message ?? "";
                    pFullMessage.Value = message.FullMessage ?? "";
                    pReceivedTime.Value = message.ReceivedTime.ToString("o");
                    pSource.Value = message.Source ?? "";

                    command.ExecuteNonQuery();
                    message.Id = SQLitePCL.raw.sqlite3_last_insert_rowid(_connection.Handle);
                }
                transaction.Commit();
                Interlocked.Add(ref _changes, syslogMessages.Count);
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        /// <summary>The last traces received, newest first.</summary>
        public List<SyslogMessage> GetLastMessages(int count) => GetMessagesBefore(long.MaxValue, count);

        /// <summary>The traces stored before one, newest first.</summary>
        public List<SyslogMessage> GetMessagesBefore(long id, int count)
        {
            var messages = new List<SyslogMessage>();
            using var connection = OpenReader();
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {TraceColumns} FROM SyslogMessages WHERE Id < @id ORDER BY Id DESC LIMIT @count";
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@count", count);
            using var reader = command.ExecuteReader();
            while (reader.Read()) messages.Add(MapReaderToMessage(reader));
            return messages;
        }

        /// <summary>
        /// Runs a query written by the user or by the AI on a read-only connection.
        /// </summary>
        /// <param name="sql">One SELECT (or WITH ... SELECT) statement.</param>
        /// <param name="maxRows">Rows read at most; <see cref="QueryResult.Truncated"/> tells if there were more.</param>
        /// <param name="cancellationToken">Stops the query, also while SQLite is working.</param>
        /// <exception cref="InvalidOperationException">The query is not valid or took too long.</exception>
        public QueryResult ExecuteQuery(string sql, int maxRows, CancellationToken cancellationToken = default, TimeSpan? timeout = null)
        {
            var statement = SqlText.SingleSelect(sql);
            using var connection = OpenReader();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout ?? TimeSpan.FromSeconds(60));

            // CommandTimeout only counts the time waiting for a lock: a heavy query has to be interrupted
            using var registration = limit.Token.Register(() => SQLitePCL.raw.sqlite3_interrupt(connection.Handle));

            // SQLite forgets an interruption that comes before the query starts: the query itself asks from time to time
            var handle = connection.Handle;
            SQLitePCL.raw.sqlite3_progress_handler(handle, 10_000, _ => limit.IsCancellationRequested ? 1 : 0, null);
            try
            {
                limit.Token.ThrowIfCancellationRequested();
                using var command = connection.CreateCommand();
                command.CommandText = statement;
                using var reader = command.ExecuteReader();
                var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
                var rows = new List<object[]>();
                var truncated = false;
                while (reader.Read())
                {
                    limit.Token.ThrowIfCancellationRequested();
                    if (rows.Count >= maxRows) { truncated = true; break; }
                    var row = new object[columns.Count];
                    reader.GetValues(row);
                    rows.Add(row);
                }

                return new QueryResult(columns, rows, truncated);
            }
            catch (Exception ex) when (limit.IsCancellationRequested && ex is SqliteException or OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException("The query took too long and was stopped. Add a filter or a LIMIT.", ex);
            }
            catch (SqliteException ex)
            {
                throw new InvalidOperationException(ex.Message, ex);
            }
            finally
            {
                SQLitePCL.raw.sqlite3_progress_handler(handle, 0, null, null); // The connection may be used again
            }
        }

        /// <summary>The rows of a query as traces, when it has the columns of a trace; otherwise null.</summary>
        public static List<SyslogMessage> ToMessages(QueryResult result)
        {
            int Column(string name) => result.Columns.ToList().FindIndex(c => c.Equals(name, StringComparison.OrdinalIgnoreCase));
            string[] required = ["Timestamp", "Hostname", "Severity", "Message"];
            if (required.Any(name => Column(name) < 0)) return null;

            int id = Column("Id"), time = Column("Timestamp"), host = Column("Hostname"), app = Column("AppName"), pid = Column("ProcessId"),
                messageId = Column("MessageId"), severity = Column("Severity"), facility = Column("Facility"), text = Column("Message"),
                full = Column("FullMessage"), received = Column("ReceivedTime"), source = Column("Source");
            SyslogMessage ToMessage(object[] row) => new()
            {
                Id = id >= 0 && long.TryParse(row[id]?.ToString(), out var number) ? number : 0,
                Timestamp = ParseUtc(row[time]),
                Hostname = Text(row, host),
                AppName = Text(row, app),
                ProcessId = Number(row, pid, 0),
                MessageId = Text(row, messageId),
                Severity = Number(row, severity, -1).ToSyslogSeverity(),
                Facility = Number(row, facility, -1).ToSyslogFacility(),
                Message = Text(row, text),
                FullMessage = Text(row, full),
                ReceivedTime = ParseUtc(row[received < 0 ? time : received]),
                Source = Text(row, source)
            };

            return result.Rows.Select(row =>
            {
                var message = ToMessage(row);
                message.Compact();
                return message;
            }).ToList();
        }

        private static string Text(object[] row, int column) => column < 0 ? string.Empty : row[column]?.ToString() ?? string.Empty;

        private static int Number(object[] row, int column, int missing) =>
            column >= 0 && int.TryParse(row[column]?.ToString(), out var number) ? number : missing;

        /// <summary>
        /// Synchronously disposes the database connection and releases all unmanaged resources.
        /// </summary>
        public void Dispose()
        {
            CloseCheckpoints();
            _connection.Dispose();
        }

        /// <summary>
        /// Asynchronously disposes the database connection and releases all unmanaged resources.
        /// </summary>
        /// <returns>A task representing the asynchronous operation.</returns>
        public async ValueTask DisposeAsync()
        {
            CloseCheckpoints();
            await _connection.DisposeAsync();
        }
    }
}