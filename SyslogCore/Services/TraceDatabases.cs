using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using SyslogHmi.Models;

namespace SyslogHmi.Services
{
    /// <summary>
    /// A database of traces that is not the local one: a SQLite file or a SQL server. A Store in DB box writes to it,
    /// and a Source box, SQL Analysis and AI Chat read from it.
    /// </summary>
    public abstract class TraceDatabase : IDisposable
    {
        /// <summary>Opens the database of a box. Relative SQLite paths go inside <paramref name="filesFolder"/>.</summary>
        /// <param name="toRead">To read it: a SQLite file that is not there is a problem, not a new file.</param>
        public static TraceDatabase Open(DatabaseOptions options, string filesFolder, bool toRead = false) => options.Kind switch
        {
            DatabaseKind.Sqlite => new SqliteTraceDatabase(Existing(PathOf(options, filesFolder), toRead)),
            DatabaseKind.SqlServer or DatabaseKind.PostgreSql or DatabaseKind.MySql => new ServerTraceDatabase(options),
            _ => throw new ArgumentException($"{DatabaseOptions.NameOf(options.Kind)} is not a database of its own", nameof(options))
        };

        /// <summary>The whole path of a SQLite or CSV file.</summary>
        public static string PathOf(DatabaseOptions options, string filesFolder) =>
            Path.IsPathFullyQualified(options.Path) ? options.Path : Path.Combine(filesFolder, options.Path);

        internal static string Existing(string path, bool mustExist) =>
            !mustExist || File.Exists(path) ? path : throw new InvalidOperationException($"{path} is not there");

        /// <summary>Where it is, for the user.</summary>
        public abstract string Place { get; }

        /// <summary>The kind of SQL it speaks, for the user and for the AI.</summary>
        public abstract string Dialect { get; }

        /// <summary>Stores traces. The table is made the first time.</summary>
        public abstract void Write(IReadOnlyList<SyslogMessage> batch);

        /// <summary>The newest traces that pass a filter, newest first.</summary>
        public abstract List<SyslogMessage> Read(TraceFilter filter, int limit);

        /// <summary>Runs one SELECT and nothing else.</summary>
        public abstract QueryResult ExecuteQuery(string sql, int maxRows, CancellationToken cancellationToken = default, TimeSpan? timeout = null);

        public abstract long Count();

        /// <summary>Tries to connect, and makes the table if it is not there.</summary>
        public abstract void Test();

        public virtual void Dispose() => GC.SuppressFinalize(this);
    }

    /// <summary>A SQLite file like the local database, with its own limits.</summary>
    public sealed class SqliteTraceDatabase(string path) : TraceDatabase
    {
        private DatabaseService _database;

        public string FilePath { get; } = path;

        /// <summary>The database, opened the first time it is needed.</summary>
        public DatabaseService Database => _database ??= new DatabaseService(FilePath);

        public override string Place => FilePath;
        public override string Dialect => "SQLite";

        public override void Write(IReadOnlyList<SyslogMessage> batch) => Database.SaveMessagesBulk(batch);

        public override List<SyslogMessage> Read(TraceFilter filter, int limit) => DatabaseService.ToMessages(Database.ExecuteQuery(filter.ToSql(limit), limit)) ?? [];

        public override QueryResult ExecuteQuery(string sql, int maxRows, CancellationToken cancellationToken = default, TimeSpan? timeout = null) =>
            Database.ExecuteQuery(sql, maxRows, cancellationToken, timeout);

        public override long Count() => Database.GetTotalMessageCount();

        public override void Test() => _ = Database.GetTotalMessageCount();

        public override void Dispose()
        {
            _database?.Dispose();
            _database = null;
            base.Dispose();
        }
    }

    /// <summary>
    /// A table of traces in SQL Server, PostgreSQL or MySQL. Its columns have the names of the local database, so the
    /// same queries work, written in the SQL of the server.
    /// </summary>
    public sealed class ServerTraceDatabase : TraceDatabase
    {
        private const int RowsPerInsert = 150; // 12 values each: below the 2100 parameters of SQL Server
        private static readonly string[] Columns = ["Timestamp", "Hostname", "AppName", "ProcessId", "MessageId", "Severity", "Facility", "SeverityName", "FacilityName", "Message", "FullMessage", "ReceivedTime", "Source"];

        private readonly DatabaseOptions _options;
        private readonly DbProviderFactory _factory;
        private readonly string _connection;
        private bool _ready;

        public ServerTraceDatabase(DatabaseOptions options)
        {
            _options = options;
            _factory = options.Kind switch
            {
                DatabaseKind.SqlServer => Microsoft.Data.SqlClient.SqlClientFactory.Instance,
                DatabaseKind.PostgreSql => Npgsql.NpgsqlFactory.Instance,
                DatabaseKind.MySql => MySqlConnector.MySqlConnectorFactory.Instance,
                _ => throw new ArgumentException("Not a server", nameof(options))
            };
            var builder = _factory.CreateConnectionStringBuilder()!;
            builder.ConnectionString = options.Connection;
            if (options.Password.Length > 0) builder["Password"] = options.Password;
            _connection = builder.ConnectionString;
            Table = options.Table;
        }

        public string Table { get; }

        public override string Place
        {
            get
            {
                var builder = new DbConnectionStringBuilder { ConnectionString = _options.Connection };
                string Value(params string[] keys) => keys.Select(k => builder.TryGetValue(k, out var v) ? v?.ToString() : null).FirstOrDefault(v => !string.IsNullOrEmpty(v));
                var server = Value("Server", "Data Source", "Host", "Address", "Addr") ?? "?";
                var database = Value("Database", "Initial Catalog");
                return $"{DatabaseOptions.NameOf(_options.Kind)} {server}{(database == null ? "" : "/" + database)}, table {Table}";
            }
        }

        public override string Dialect => _options.Kind switch
        {
            DatabaseKind.SqlServer => "SQL Server (T-SQL: TOP n instead of LIMIT)",
            DatabaseKind.PostgreSql => "PostgreSQL",
            _ => "MySQL"
        };

        private DbConnection Open()
        {
            var connection = _factory.CreateConnection()!;
            connection.ConnectionString = _connection;
            try
            {
                connection.Open();
            }
            catch (Exception ex) when (ex is DbException or InvalidOperationException or ArgumentException or TimeoutException)
            {
                connection.Dispose();
                throw new InvalidOperationException($"Could not connect to {Place}: {ex.Message}", ex);
            }

            if (!_ready) MakeTable(connection);
            return connection;
        }

        /// <summary>The table and its index, if they are not there.</summary>
        private void MakeTable(DbConnection connection)
        {
            var t = Table;
            var sql = _options.Kind switch
            {
                DatabaseKind.SqlServer => $"""
                    IF OBJECT_ID(N'{t}', N'U') IS NULL
                    BEGIN
                      CREATE TABLE {t} (Id BIGINT IDENTITY(1,1) PRIMARY KEY, Timestamp DATETIME2 NOT NULL, Hostname NVARCHAR(255), AppName NVARCHAR(255),
                        ProcessId INT, MessageId NVARCHAR(255), Severity INT, Facility INT, SeverityName NVARCHAR(20), FacilityName NVARCHAR(20),
                        Message NVARCHAR(MAX), FullMessage NVARCHAR(MAX), ReceivedTime DATETIME2 NOT NULL, Source NVARCHAR(400) NOT NULL DEFAULT '');
                      CREATE INDEX IX_{t}_ReceivedTime ON {t} (ReceivedTime);
                    END
                    """,
                DatabaseKind.PostgreSql => $"""
                    CREATE TABLE IF NOT EXISTS {t} (Id BIGSERIAL PRIMARY KEY, Timestamp TIMESTAMP NOT NULL, Hostname TEXT, AppName TEXT, ProcessId INTEGER,
                      MessageId TEXT, Severity INTEGER, Facility INTEGER, SeverityName TEXT, FacilityName TEXT, Message TEXT, FullMessage TEXT,
                      ReceivedTime TIMESTAMP NOT NULL, Source TEXT NOT NULL DEFAULT '');
                    CREATE INDEX IF NOT EXISTS IX_{t}_ReceivedTime ON {t} (ReceivedTime);
                    """,
                _ => $"""
                    CREATE TABLE IF NOT EXISTS {t} (Id BIGINT AUTO_INCREMENT PRIMARY KEY, Timestamp DATETIME(6) NOT NULL, Hostname VARCHAR(255), AppName VARCHAR(255),
                      ProcessId INT, MessageId VARCHAR(255), Severity INT, Facility INT, SeverityName VARCHAR(20), FacilityName VARCHAR(20), Message LONGTEXT,
                      FullMessage LONGTEXT, ReceivedTime DATETIME(6) NOT NULL, Source VARCHAR(400) NOT NULL DEFAULT '', INDEX IX_{t}_ReceivedTime (ReceivedTime))
                      CHARACTER SET utf8mb4;
                    """
            };
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            try
            {
                command.ExecuteNonQuery();
            }
            catch (DbException ex)
            {
                throw new InvalidOperationException($"Could not make the table {t} in {Place}: {ex.Message}", ex);
            }

            _ready = true;
        }

        public override void Write(IReadOnlyList<SyslogMessage> batch)
        {
            if (batch.Count == 0) return;
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            try
            {
                foreach (var chunk in batch.Chunk(RowsPerInsert))
                {
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    var rows = new List<string>();
                    for (var r = 0; r < chunk.Length; r++)
                    {
                        var m = chunk[r];
                        object[] values = [Utc(m.Timestamp), m.Hostname ?? "", m.AppName ?? "", m.ProcessId, m.MessageId ?? "", (int)m.Severity, (int)m.Facility,
                            m.SeverityName ?? "", m.FacilityName ?? "", m.Message ?? "", m.FullMessage ?? "", Utc(m.ReceivedTime), m.Source ?? ""];
                        var names = new string[values.Length];
                        for (var c = 0; c < values.Length; c++)
                        {
                            var parameter = command.CreateParameter();
                            parameter.ParameterName = names[c] = $"@p{r}_{c}";
                            parameter.Value = values[c];
                            Precise(parameter);
                            command.Parameters.Add(parameter);
                        }

                        rows.Add("(" + string.Join(", ", names) + ")");
                    }

                    command.CommandText = $"INSERT INTO {Table} ({string.Join(", ", Columns)}) VALUES {string.Join(", ", rows)}";
                    command.ExecuteNonQuery();
                }

                transaction.Commit();
            }
            catch (DbException ex)
            {
                _ready = false; // Maybe the table was deleted: it is made again
                throw new InvalidOperationException($"Could not store in {Place}: {ex.Message}", ex);
            }
        }

        /// <summary>SQL Server takes a date as the old datetime, which keeps 3 ms: datetime2 keeps it all.</summary>
        private void Precise(DbParameter parameter)
        {
            if (parameter.Value is DateTime && _options.Kind == DatabaseKind.SqlServer) parameter.DbType = System.Data.DbType.DateTime2;
        }

        private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value, DateTimeKind.Unspecified);

        public override List<SyslogMessage> Read(TraceFilter filter, int limit)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = Select(filter, limit, command);
            command.CommandTimeout = 120;
            try
            {
                using var reader = command.ExecuteReader();
                var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
                var rows = new List<object[]>();
                while (reader.Read())
                {
                    var row = new object[columns.Count];
                    reader.GetValues(row);
                    rows.Add(row);
                }

                return DatabaseService.ToMessages(new QueryResult(columns, rows, false)) ?? [];
            }
            catch (DbException ex)
            {
                throw new InvalidOperationException($"Could not read {Place}: {ex.Message}", ex);
            }
        }

        /// <summary>The query of a filter in the SQL of the server, with its values as parameters.</summary>
        internal string Select(TraceFilter filter, int limit, DbCommand command)
        {
            var where = new List<string>();
            var number = 0;
            string Parameter(object value)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = $"@f{number++}";
                parameter.Value = value;
                Precise(parameter);
                command.Parameters.Add(parameter);
                return parameter.ParameterName;
            }

            var like = _options.Kind == DatabaseKind.PostgreSql ? "ILIKE" : "LIKE";
            void Text(string column, IReadOnlyList<string> texts)
            {
                if (texts.Count == 0) return;
                // '!' escapes: a backslash means different things in each server
                var any = texts.Select(text => $"{column} {like} {Parameter("%" + text.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_").Replace("[", "![") + "%")} ESCAPE '!'");
                where.Add("(" + string.Join(" OR ", any) + ")");
            }

            Text("Hostname", filter.Hosts);
            Text("AppName", filter.Apps);
            Text("Message", filter.Messages);
            if (filter.HiddenSeverities.Count > 0) where.Add($"Severity NOT IN ({string.Join(", ", filter.HiddenSeverities.Select(s => s.ToString(CultureInfo.InvariantCulture)))})");
            if (filter.Facilities.Count > 0) where.Add($"Facility IN ({string.Join(", ", filter.Facilities.Select(s => s.ToString(CultureInfo.InvariantCulture)))})");
            if (filter.FromUtc is { } from) where.Add($"Timestamp >= {Parameter(Utc(from))}");
            if (filter.ToUtc is { } to) where.Add($"Timestamp < {Parameter(Utc(to))}");
            if (filter.AfterId is { } after) where.Add($"Id > {after}");
            if (filter.BeforeId is { } before) where.Add($"Id < {before}");
            var condition = where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "";
            return _options.Kind == DatabaseKind.SqlServer
                ? $"SELECT TOP ({limit}) * FROM {Table}{condition} ORDER BY Id DESC"
                : $"SELECT * FROM {Table}{condition} ORDER BY Id DESC LIMIT {limit}";
        }

        public override QueryResult ExecuteQuery(string sql, int maxRows, CancellationToken cancellationToken = default, TimeSpan? timeout = null)
        {
            var statement = SqlText.SingleSelect(sql);
            using var connection = Open();
            if (_options.Kind == DatabaseKind.MySql) Run(connection, "SET SESSION TRANSACTION READ ONLY");
            using var transaction = connection.BeginTransaction();
            if (_options.Kind == DatabaseKind.PostgreSql) Run(connection, "SET TRANSACTION READ ONLY", transaction);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = statement;
            command.CommandTimeout = (int)(timeout ?? TimeSpan.FromSeconds(60)).TotalSeconds;
            using var registration = cancellationToken.Register(command.Cancel);
            try
            {
                cancellationToken.ThrowIfCancellationRequested(); // Cancelling a command that has not started does nothing
                using var reader = command.ExecuteReader();
                var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
                var rows = new List<object[]>();
                var truncated = false;
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (rows.Count >= maxRows) { truncated = true; break; }
                    var row = new object[columns.Count];
                    reader.GetValues(row);
                    rows.Add(row);
                }

                return new QueryResult(columns, rows, truncated);
            }
            catch (DbException ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException(ex.Message, ex);
            }
            finally
            {
                try { transaction.Rollback(); } catch (Exception ex) when (ex is DbException or InvalidOperationException) { } // Whatever it did is undone
            }
        }

        private static void Run(DbConnection connection, string sql, DbTransaction transaction = null)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        public override long Count()
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {Table}";
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        /// <summary>Takes out the traces received before a moment. Returns how many.</summary>
        public int DeleteOlderThan(DateTime utc)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"DELETE FROM {Table} WHERE ReceivedTime < @before";
            command.CommandTimeout = 600;
            var parameter = command.CreateParameter();
            (parameter.ParameterName, parameter.Value) = ("@before", Utc(utc));
            Precise(parameter);
            command.Parameters.Add(parameter);
            try
            {
                return command.ExecuteNonQuery();
            }
            catch (DbException ex)
            {
                throw new InvalidOperationException($"Could not take out the old traces of {Place}: {ex.Message}", ex);
            }
        }

        public override void Test()
        {
            using var connection = Open();
        }
    }
}
