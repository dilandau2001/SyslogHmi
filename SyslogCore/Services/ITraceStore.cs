using System;
using System.Collections.Generic;
using System.Threading;
using SyslogHmi.Models;

namespace SyslogHmi.Services
{
    /// <summary>Where the application finds its traces and rules: its own database, or a service.</summary>
    public interface ITraceStore
    {
        /// <summary>Where the traces are, for the user.</summary>
        string Place { get; }

        /// <summary>The last traces received, newest first.</summary>
        List<SyslogMessage> GetLastMessages(int count);

        /// <summary>The traces stored before one, newest first. None when there is no more to show.</summary>
        List<SyslogMessage> GetMessagesBefore(long id, int count);

        long GetTotalMessageCount();
        long GetSizeOnDisk();

        /// <summary>Runs a SELECT. See <see cref="DatabaseService.ExecuteQuery"/>.</summary>
        QueryResult ExecuteQuery(string sql, int maxRows, CancellationToken cancellationToken = default, TimeSpan? timeout = null);

        bool HasImport(string source);

        /// <summary>Stores the traces of a CSV file, all or none.</summary>
        ImportResult Import(string path, string source, CancellationToken cancellationToken);

        int DeleteImported();
        void DeleteAllMessages();

        List<ColorRule> GetAllColorRules();

        /// <summary>Stores the rule and gives it its identifier if it is new.</summary>
        void SaveColorRule(ColorRule rule);

        void SaveColorRuleOrder(IReadOnlyList<int> ids);
        void DeleteColorRule(int ruleId);
    }

    /// <summary>
    /// The store in use. The tabs keep this one, so they do not have to know when the application goes from its own
    /// database to a service or back.
    /// </summary>
    public sealed class CurrentStore(ITraceStore local) : ITraceStore
    {
        private readonly ITraceStore _local = local;
        private volatile ITraceStore _store = local;

        public ITraceStore Store
        {
            get => _store;
            set => _store = value;
        }

        public bool IsLocal => _store == _local;
        public string Place => _store.Place;
        public void UseLocal() => _store = _local;

        public List<SyslogMessage> GetLastMessages(int count) => _store.GetLastMessages(count);
        public List<SyslogMessage> GetMessagesBefore(long id, int count) => _store.GetMessagesBefore(id, count);
        public long GetTotalMessageCount() => _store.GetTotalMessageCount();
        public long GetSizeOnDisk() => _store.GetSizeOnDisk();
        public QueryResult ExecuteQuery(string sql, int maxRows, CancellationToken cancellationToken = default, TimeSpan? timeout = null) =>
            _store.ExecuteQuery(sql, maxRows, cancellationToken, timeout);
        public bool HasImport(string source) => _store.HasImport(source);
        public ImportResult Import(string path, string source, CancellationToken cancellationToken) => _store.Import(path, source, cancellationToken);
        public int DeleteImported() => _store.DeleteImported();
        public void DeleteAllMessages() => _store.DeleteAllMessages();
        public List<ColorRule> GetAllColorRules() => _store.GetAllColorRules();
        public void SaveColorRule(ColorRule rule) => _store.SaveColorRule(rule);
        public void SaveColorRuleOrder(IReadOnlyList<int> ids) => _store.SaveColorRuleOrder(ids);
        public void DeleteColorRule(int ruleId) => _store.DeleteColorRule(ruleId);
    }
}
