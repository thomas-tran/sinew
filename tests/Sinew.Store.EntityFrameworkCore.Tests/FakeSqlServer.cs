using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.Store.EntityFrameworkCore.Tests;

/// <summary>
/// An ADO.NET connection that stands in for SQL Server in tests of client-side logic that no server is needed for: it records what
/// the store sends and keeps the outbox rows a transaction inserts, with the rules that matter to the commit step: a row exists only
/// once its transaction commits, the sequence step numbers the rows it finds that have no number, and a rolled back transaction
/// takes its inserts and numbers with it. A test asks it to fail the next COMMITs and inserts.
/// </summary>
internal sealed class FakeSqlServer
{
    private readonly Dictionary<(string Tenant, string MessageId), Row> _rows = [];

    public List<IReadOnlyList<(string Tenant, string MessageId)>> AssignBatches { get; } = [];

    /// <summary>The ID of every committed row that has no sequence.</summary>
    public IEnumerable<string> CommittedWithoutSequence => _rows.Where(r => r.Value.Committed && !r.Value.Sequenced).Select(r => r.Key.MessageId);

    public IEnumerable<string> Committed => _rows.Where(r => r.Value.Committed).Select(r => r.Key.MessageId);

    public int FailingCommits { get; set; }

    public int FailingInserts { get; set; }

    public int FailingDisposals { get; set; }

    public int Commits { get; private set; }

    public int Opens { get; private set; }

    /// <summary>A service provider whose <see cref="TestDb"/> runs on this fake, with the store registered.</summary>
    public ServiceProvider Services(bool pooled = false, bool retrying = false, TimeProvider? time = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new TestSchema("sinew"));
        void Configure(DbContextOptionsBuilder options) => options
            .UseSqlServer(CreateConnection(), sql => { if (retrying) { sql.EnableRetryOnFailure(); } })
            .UseSinewMessaging()
            .ReplaceService<IModelCacheKeyFactory, SchemaModelCacheKeyFactory>();
        if (pooled)
        {
            services.AddDbContextPool<TestDb>(Configure);
        }
        else
        {
            services.AddDbContext<TestDb>(Configure);
        }

        services.AddSingleton(sp => new EfCoreMessageStore<TestDb>(sp.GetRequiredService<IServiceScopeFactory>(), time ?? TimeProvider.System));
        return services.BuildServiceProvider(validateScopes: true);
    }

    public DbConnection CreateConnection() => new Connection(this);

    private sealed class Connection(FakeSqlServer server) : DbConnection
    {
        private ConnectionState _state = ConnectionState.Closed;

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = "Server=fake";

        public override string Database => "fake";

        public override string DataSource => "fake";

        public override string ServerVersion => "16.0.0";

        public override ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName)
        {
        }

        public override void Close() => _state = ConnectionState.Closed;

        public override void Open()
        {
            _state = ConnectionState.Open;
            server.Opens++;
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => new Transaction(server, this, isolationLevel);

        protected override DbCommand CreateDbCommand() => new Command(server) { Connection = this };
    }

    private sealed class Row
    {
        public bool Committed { get; set; }

        public bool Sequenced { get; set; }
    }

    private sealed class Transaction(FakeSqlServer server, DbConnection connection, IsolationLevel isolationLevel) : DbTransaction
    {
        private readonly List<(string Tenant, string MessageId)> _inserted = [];
        private readonly List<(string Tenant, string MessageId)> _sequenced = [];
        private bool _committed;

        public override IsolationLevel IsolationLevel => isolationLevel;

        protected override DbConnection DbConnection => connection;

        public void Insert((string, string) key)
        {
            server._rows[key] = new Row();
            _inserted.Add(key);
        }

        public void Sequence((string, string) key)
        {
            server._rows[key].Sequenced = true;
            _sequenced.Add(key);
        }

        public override void Commit()
        {
            if (server.FailingCommits > 0)
            {
                server.FailingCommits--;
                throw new TimeoutException("Fake COMMIT failure.");
            }

            foreach (var key in _inserted)
            {
                server._rows[key].Committed = true;
            }

            _committed = true;
            server.Commits++;
        }

        public override void Rollback() => Undo();

        protected override void Dispose(bool disposing)
        {
            Undo();
            base.Dispose(disposing);
            if (disposing && server.FailingDisposals > 0)
            {
                server.FailingDisposals--;
                throw new TimeoutException("Fake transaction disposal failure.");
            }
        }

        private void Undo()
        {
            if (_committed)
            {
                return;
            }

            foreach (var key in _sequenced.Where(server._rows.ContainsKey))
            {
                server._rows[key].Sequenced = false;
            }

            foreach (var key in _inserted)
            {
                server._rows.Remove(key);
            }

            _inserted.Clear();
            _sequenced.Clear();
        }
    }

    private sealed class Command(FakeSqlServer server) : DbCommand
    {
        private readonly Parameters _parameters = new();

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string CommandText { get; set; } = string.Empty;

        public override int CommandTimeout { get; set; }

        public override CommandType CommandType { get; set; } = CommandType.Text;

        public override bool DesignTimeVisible { get; set; }

        public override UpdateRowSource UpdatedRowSource { get; set; }

        protected override DbConnection? DbConnection { get; set; }

        protected override DbParameterCollection DbParameterCollection => _parameters;

        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel()
        {
        }

        public override int ExecuteNonQuery() => 1;

        public override object? ExecuteScalar() => null;

        public override void Prepare()
        {
        }

        protected override DbParameter CreateDbParameter() => new SqlParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            if (CommandText.Contains("sp_sequence_get_range", StringComparison.Ordinal))
            {
                return Positions();
            }

            if (CommandText.Contains("INSERT", StringComparison.OrdinalIgnoreCase) && server.FailingInserts > 0)
            {
                server.FailingInserts--;
                throw new TimeoutException("Fake INSERT failure.");
            }

            if (CommandText.Contains("INSERT", StringComparison.OrdinalIgnoreCase))
            {
                if (CommandText.Contains("[outbox]", StringComparison.Ordinal))
                {
                    ((Transaction)DbTransaction!).Insert(Key(_parameters, CommandText));
                }

                return new Reader([[1]]);
            }

            return new Reader([]);
        }

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) =>
            Task.FromResult(ExecuteDbDataReader(behavior));

        // The columns of the insert and its parameters are in the same order.
        private static (string, string) Key(Parameters parameters, string text)
        {
            var match = Regex.Match(text, @"INSERT INTO .*?\((?<columns>[^)]*)\)\s*VALUES \((?<values>[^)]*)\)", RegexOptions.Singleline);
            var columns = match.Groups["columns"].Value.Split(',').Select(c => c.Trim(' ', '[', ']')).ToList();
            var values = match.Groups["values"].Value.Split(',').Select(v => v.Trim().TrimStart('@')).ToList();
            string Value(string column) => (string)parameters[values[columns.IndexOf(column)]].Value!;
            return (Value("tenant"), Value("message_id"));
        }

        private Reader Positions()
        {
            var keys = new List<(string, string)>();
            for (var i = 0; _parameters.Contains("t" + i); i++)
            {
                keys.Add(((string)_parameters["t" + i].Value!, (string)_parameters["m" + i].Value!));
            }

            server.AssignBatches.Add(keys);
            var transaction = (Transaction)DbTransaction!;
            var found = new List<object[]>();
            for (var i = 0; i < keys.Count; i++)
            {
                if (server._rows.TryGetValue(keys[i], out var row) && !row.Sequenced)
                {
                    transaction.Sequence(keys[i]);
                    found.Add([i]);
                }
            }

            return new Reader(found);
        }
    }

    private sealed class Reader(IReadOnlyList<object[]> rows) : DbDataReader
    {
        private int _row = -1;

        public override int Depth => 0;

        public override int FieldCount => rows.Count == 0 ? 0 : rows[0].Length;

        public override bool HasRows => rows.Count > 0;

        public override bool IsClosed => false;

        public override int RecordsAffected => -1;

        public override object this[int ordinal] => GetValue(ordinal);

        public override object this[string name] => throw new NotSupportedException();

        public override bool Read() => ++_row < rows.Count;

        public override bool NextResult() => false;

        public override object GetValue(int ordinal) => rows[_row][ordinal];

        public override int GetInt32(int ordinal) => (int)rows[_row][ordinal];

        public override bool IsDBNull(int ordinal) => false;

        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();

        public override byte GetByte(int ordinal) => throw new NotSupportedException();

        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();

        public override char GetChar(int ordinal) => throw new NotSupportedException();

        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();

        public override string GetDataTypeName(int ordinal) => "int";

        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();

        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();

        public override double GetDouble(int ordinal) => throw new NotSupportedException();

        public override Type GetFieldType(int ordinal) => typeof(int);

        public override float GetFloat(int ordinal) => throw new NotSupportedException();

        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();

        public override short GetInt16(int ordinal) => throw new NotSupportedException();

        public override long GetInt64(int ordinal) => throw new NotSupportedException();

        public override string GetName(int ordinal) => "c" + ordinal;

        public override int GetOrdinal(string name) => throw new NotSupportedException();

        public override string GetString(int ordinal) => throw new NotSupportedException();

        public override int GetValues(object[] values) => throw new NotSupportedException();

        public override IEnumerator GetEnumerator() => throw new NotSupportedException();
    }

    private sealed class Parameters : DbParameterCollection
    {
        private readonly List<DbParameter> _items = [];

        public override int Count => _items.Count;

        public override object SyncRoot => ((ICollection)_items).SyncRoot;

        public override int Add(object value)
        {
            _items.Add((DbParameter)value);
            return _items.Count - 1;
        }

        public override void AddRange(Array values)
        {
            foreach (var value in values)
            {
                Add(value);
            }
        }

        public override void Clear() => _items.Clear();

        public override bool Contains(object value) => _items.Contains((DbParameter)value);

        public override bool Contains(string value) => IndexOf(value) >= 0;

        public override void CopyTo(Array array, int index) => ((ICollection)_items).CopyTo(array, index);

        public override IEnumerator GetEnumerator() => _items.GetEnumerator();

        public override int IndexOf(object value) => _items.IndexOf((DbParameter)value);

        public override int IndexOf(string parameterName) => _items.FindIndex(p => p.ParameterName.TrimStart('@') == parameterName.TrimStart('@'));

        public override void Insert(int index, object value) => _items.Insert(index, (DbParameter)value);

        public override void Remove(object value) => _items.Remove((DbParameter)value);

        public override void RemoveAt(int index) => _items.RemoveAt(index);

        public override void RemoveAt(string parameterName) => _items.RemoveAt(IndexOf(parameterName));

        protected override DbParameter GetParameter(int index) => _items[index];

        protected override DbParameter GetParameter(string parameterName) => _items[IndexOf(parameterName)];

        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;

        protected override void SetParameter(string parameterName, DbParameter value) => _items[IndexOf(parameterName)] = value;
    }
}
