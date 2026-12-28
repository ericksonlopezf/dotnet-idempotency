// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Exceptions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Idempotency.Sqlite.Tests;

public sealed class SqliteMutationKillTests
{
    [Fact]
    public void AddSqliteIdempotencyStore_ExistingRegistrations_UsesTryAddSingletonWithoutOverwriting()
    {
        var services = new ServiceCollection();
        var sentinelStore = new SqliteIdempotencyStore("Data Source=:memory:");
        services.AddSingleton<IIdempotencyStore>(sentinelStore);
        services.AddSingleton<ITransactionalIdempotencyStore>(sentinelStore);
        services.AddSqliteIdempotencyStore("Data Source=:memory:");

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IIdempotencyStore>().Should().BeSameAs(sentinelStore);
        provider.GetRequiredService<ITransactionalIdempotencyStore>().Should().BeSameAs(sentinelStore);
    }

    [Fact]
    public async Task SqliteIdempotencyStore_ConfiguredCommandTimeout_PropagatesToTransactionalCommands()
    {
        var recordingConn = new RecordingDbConnection();
        var options = new IdempotencyOptions { CommandTimeout = TimeSpan.FromSeconds(25) };
        var storeFromOptions = new SqliteIdempotencyStore("Data Source=:memory:", options);

        await storeFromOptions.MarkCompletedAsync(
            Guid.NewGuid(), "orders", new IdempotencyKey("k-timeout"), Guid.NewGuid(), 1,
            200, new Dictionary<string, string[]>(), new byte[] { 1 }, TimeSpan.FromMinutes(1),
            recordingConn, null);
        recordingConn.LastCommandTimeout.Should().Be(25);

        await storeFromOptions.MarkFailedAsync(
            Guid.NewGuid(), "orders", new IdempotencyKey("k-timeout"), Guid.NewGuid(), 1,
            recordingConn, null);
        recordingConn.LastCommandTimeout.Should().Be(25);

        var defaultStore = new SqliteIdempotencyStore("Data Source=:memory:", (IdempotencyOptions?)null);
        await defaultStore.MarkFailedAsync(
            Guid.NewGuid(), "orders", new IdempotencyKey("k-default"), Guid.NewGuid(), 1,
            recordingConn, null);
        recordingConn.LastCommandTimeout.Should().Be(10);
    }

    [Fact]
    public async Task SqliteIdempotencyStore_WhenDatabaseIsExclusivelyLocked_ThrowsIdempotencyTransientException()
    {
        await using var busyConnection = new ThrowingBusyDbConnection();
        var txStore = new SqliteIdempotencyStore("Data Source=:memory:", TimeSpan.FromSeconds(1));

        var actCompleted = () => txStore.MarkCompletedAsync(
            Guid.NewGuid(), "orders", new IdempotencyKey("k1"), Guid.NewGuid(), 1,
            200, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty, TimeSpan.FromMinutes(1),
            busyConnection, null);
        (await actCompleted.Should().ThrowAsync<IdempotencyTransientException>())
            .Which.Message.Should().NotBeNullOrWhiteSpace();

        var actFailed = () => txStore.MarkFailedAsync(
            Guid.NewGuid(), "orders", new IdempotencyKey("k1"), Guid.NewGuid(), 1,
            busyConnection, null);
        (await actFailed.Should().ThrowAsync<IdempotencyTransientException>())
            .Which.Message.Should().NotBeNullOrWhiteSpace();

        var actCleanup = () => SqliteIdempotencyStore.CleanupExpiredRecordsCoreAsync(
            busyConnection, null, DateTimeOffset.UtcNow, 10, CancellationToken.None);
        (await actCleanup.Should().ThrowAsync<IdempotencyTransientException>())
            .Which.Message.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task SqliteIdempotencyStore_TryAcquireGuardsStagesAndServiceRegistration_EnforceContracts()
    {
        // 1. Fresh DI registration resolves both IIdempotencyStore and ITransactionalIdempotencyStore to same instance
        var freshServices = new ServiceCollection();
        freshServices.AddSqliteIdempotencyStore("Data Source=:memory:");
        using var freshProvider = freshServices.BuildServiceProvider();
        var s1 = freshProvider.GetRequiredService<IIdempotencyStore>();
        var s2 = freshProvider.GetRequiredService<ITransactionalIdempotencyStore>();
        s2.Should().BeSameAs(s1).And.BeOfType<SqliteIdempotencyStore>();

        // 2. CreateCommand guards & timeout floor
        var zeroTimeoutStore = new SqliteIdempotencyStore("Data Source=:memory:", TimeSpan.Zero);
        var customTimeoutStore = new SqliteIdempotencyStore("Data Source=:memory:", TimeSpan.FromSeconds(25));
        var tid = Guid.NewGuid();
        var key = new IdempotencyKey("sqlite-kill");

        var actNull = () => zeroTimeoutStore.MarkFailedAsync(tid, "orders", key, Guid.NewGuid(), 1, null!, null);
        await actNull.Should().ThrowAsync<ArgumentNullException>();

        var actNonDbConn = () => zeroTimeoutStore.MarkFailedAsync(tid, "orders", key, Guid.NewGuid(), 1, new SqliteNonDbConnection(ConnectionState.Open), null);
        (await actNonDbConn.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("DbConnection");

        await using var closedConn = new ScriptedSqliteDbConnection { SimulatedState = ConnectionState.Closed };
        var actClosed = () => zeroTimeoutStore.MarkFailedAsync(tid, "orders", key, Guid.NewGuid(), 1, closedConn, null);
        (await actClosed.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Open");

        await using var openConn = new ScriptedSqliteDbConnection();
        var actNonDbTx = () => zeroTimeoutStore.MarkFailedAsync(tid, "orders", key, Guid.NewGuid(), 1, openConn, new SqliteNonDbTransaction(openConn));
        (await actNonDbTx.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("DbTransaction");

        await using var foreignConn = new ScriptedSqliteDbConnection();
        await using var foreignTx = foreignConn.BeginTransaction();
        var actForeignTx = () => zeroTimeoutStore.MarkFailedAsync(tid, "orders", key, Guid.NewGuid(), 1, openConn, foreignTx);
        (await actForeignTx.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("belong");

        await using var validTx = openConn.BeginTransaction();
        openConn.NonQueryQueue.Enqueue(1);
        var acq = await zeroTimeoutStore.TryAcquireAsync(tid, "orders", key, "fp-1", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60), openConn, validTx);
        acq.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        openConn.LastTimeout.Should().Be(1);
        openConn.LastTransaction.Should().BeSameAs(validTx);

        openConn.NonQueryQueue.Enqueue(1);
        await customTimeoutStore.TryAcquireAsync(tid, "orders", key, "fp-2", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60), openConn, validTx);
        openConn.LastTimeout.Should().Be(25);

        // rowsInserted == 0 falls through to SELECT -> empty reader returns InFlightConflict
        openConn.NonQueryQueue.Enqueue(0);
        openConn.ReaderQueue.Enqueue(Array.Empty<(string, object)>());
        var conflictEmpty = await SqliteIdempotencyStore.TryAcquireCoreAsync(openConn, null, tid, "orders", key, "fp-1", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60));
        conflictEmpty.Status.Should().Be(ClaimResultStatus.InFlightConflict);

        // Stage-specific SqliteException(5) on INSERT, SELECT, and STEAL
        var busyEx = new SqliteException("busy", 5);
        var uniqEx = new SqliteException("UNIQUE constraint failed", 19, 2067);
        var nowIso = DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O", System.Globalization.CultureInfo.InvariantCulture);

        await using var errIns = new ScriptedSqliteDbConnection();
        errIns.NonQueryQueue.Enqueue(busyEx);
        var actErrIns = () => SqliteIdempotencyStore.TryAcquireCoreAsync(errIns, null, tid, "orders", key, "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        (await actErrIns.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("acquiring SQLite");

        await using var errSel = new ScriptedSqliteDbConnection();
        errSel.NonQueryQueue.Enqueue(uniqEx);
        errSel.ReaderQueue.Enqueue(busyEx);
        var actErrSel = () => SqliteIdempotencyStore.TryAcquireCoreAsync(errSel, null, tid, "orders", key, "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        (await actErrSel.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("querying existing SQLite");

        await using var errSteal = new ScriptedSqliteDbConnection();
        errSteal.NonQueryQueue.Enqueue(uniqEx);
        errSteal.ReaderQueue.Enqueue(new (string, object)[]
        {
            ("Id", Guid.NewGuid().ToString()), ("TenantId", tid.ToString()), ("Scope", "orders"), ("IdempotencyKey", key.Value),
            ("Fingerprint", "fp"), ("Status", (byte)3), ("OwnerToken", Guid.NewGuid().ToString()), ("ConcurrencyVersion", 2),
            ("ResponseStatusCode", 200), ("ResponseHeaders", "{}"), ("ResponseBody", new byte[] { 1 }),
            ("CreatedAtUtc", nowIso), ("LeaseExpiresAtUtc", nowIso), ("CompletedAtUtc", nowIso), ("RetentionExpiresAtUtc", nowIso)
        });
        errSteal.NonQueryQueue.Enqueue(busyEx);
        var actErrSteal = () => SqliteIdempotencyStore.TryAcquireCoreAsync(errSteal, null, tid, "orders", key, "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        (await actErrSteal.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("stealing SQLite");
    }

    private sealed class ScriptedSqliteDbConnection : DbConnection
    {
        public ConnectionState SimulatedState { get; set; } = ConnectionState.Open;
        public Queue<object> NonQueryQueue { get; } = new();
        public Queue<object> ReaderQueue { get; } = new();
        public int LastTimeout { get; set; }
        public DbTransaction? LastTransaction { get; set; }
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "memory";
        public override string DataSource => ":memory:";
        public override string ServerVersion => "3.0";
        public override ConnectionState State => SimulatedState;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() => SimulatedState = ConnectionState.Closed;
        public override void Open() => SimulatedState = ConnectionState.Open;
        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => new SqliteFakeTx(this, isolationLevel);
        protected override DbCommand CreateDbCommand() => new ScriptedSqliteDbCommand(this);
    }

    private sealed class SqliteFakeTx(DbConnection conn, System.Data.IsolationLevel iso) : DbTransaction
    {
        public override System.Data.IsolationLevel IsolationLevel => iso;
        protected override DbConnection DbConnection => conn;
        public override void Commit() { }
        public override void Rollback() { }
    }

    private sealed class ScriptedSqliteDbCommand(ScriptedSqliteDbConnection parent) : DbCommand
    {
        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection { get; } = new SimpleParameterCollection();
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new SimpleDbParameter();
        public override int ExecuteNonQuery()
        {
            parent.LastTimeout = CommandTimeout;
            parent.LastTransaction = DbTransaction;
            var next = parent.NonQueryQueue.Dequeue();
            if (next is Exception ex) throw ex;
            return (int)next;
        }
        public override object? ExecuteScalar() => ExecuteNonQuery();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            parent.LastTimeout = CommandTimeout;
            parent.LastTransaction = DbTransaction;
            var next = parent.ReaderQueue.Dequeue();
            if (next is Exception ex) throw ex;
            return new CustomSqliteReader(((string, object)[])next);
        }
    }

    private sealed class CustomSqliteReader((string Name, object Value)[] cols) : DbDataReader
    {
        private int _row = -1;
        public override int FieldCount => cols.Length;
        public override bool HasRows => cols.Length > 0;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override int Depth => 0;
        public override object this[int ordinal] => cols[ordinal].Value;
        public override object this[string name] => cols[GetOrdinal(name)].Value;
        public override bool Read() => cols.Length > 0 && ++_row == 0;
        public override string GetName(int ordinal) => cols[ordinal].Name;
        public override int GetOrdinal(string name)
        {
            for (var i = 0; i < cols.Length; i++) if (string.Equals(cols[i].Name, name, StringComparison.OrdinalIgnoreCase)) return i;
            throw new KeyNotFoundException(name);
        }
        public override object GetValue(int ordinal) => cols[ordinal].Value;
        public override bool IsDBNull(int ordinal) => cols[ordinal].Value == DBNull.Value;
        public override Guid GetGuid(int ordinal) => Guid.Parse((string)cols[ordinal].Value);
        public override string GetString(int ordinal) => (string)cols[ordinal].Value;
        public override byte GetByte(int ordinal) => (byte)cols[ordinal].Value;
        public override int GetInt32(int ordinal) => (int)cols[ordinal].Value;
        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override char GetChar(int ordinal) => throw new NotSupportedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override string GetDataTypeName(int ordinal) => cols[ordinal].Value.GetType().Name;
        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
        public override double GetDouble(int ordinal) => throw new NotSupportedException();
        public override Type GetFieldType(int ordinal) => cols[ordinal].Value.GetType();
        public override float GetFloat(int ordinal) => throw new NotSupportedException();
        public override short GetInt16(int ordinal) => throw new NotSupportedException();
        public override long GetInt64(int ordinal) => throw new NotSupportedException();
        public override int GetValues(object[] values) => throw new NotSupportedException();
        public override bool NextResult() => false;
        public override System.Collections.IEnumerator GetEnumerator() => throw new NotSupportedException();
    }

    private sealed class SqliteNonDbConnection(ConnectionState state) : IDbConnection
    {
        [AllowNull]
        public string ConnectionString { get; set; } = string.Empty;
        public int ConnectionTimeout => 0;
        public string Database => "non";
        public ConnectionState State => state;
        public IDbTransaction BeginTransaction() => new SqliteNonDbTransaction(this);
        public IDbTransaction BeginTransaction(System.Data.IsolationLevel il) => new SqliteNonDbTransaction(this);
        public void ChangeDatabase(string databaseName) { }
        public void Close() { }
        public IDbCommand CreateCommand() => throw new NotSupportedException();
        public void Dispose() { }
        public void Open() { }
    }

    private sealed class SqliteNonDbTransaction(IDbConnection conn) : IDbTransaction
    {
        public IDbConnection? Connection => conn;
        public System.Data.IsolationLevel IsolationLevel => System.Data.IsolationLevel.ReadCommitted;
        public void Commit() { }
        public void Dispose() { }
        public void Rollback() { }
    }

    [Fact]
    public async Task TransactionScopeHelper_InsideAmbientTransaction_SuppressesEnrollmentAcrossAllOverloads()
    {
        using var scope = new TransactionScope(TransactionScopeOption.Required, TransactionScopeAsyncFlowOption.Enabled);
        Transaction.Current.Should().NotBeNull();

        await using var conn1 = new CapturingTransactionDbConnection();
        await TransactionScopeHelper.OpenAutonomousConnectionAsync(conn1);
        conn1.ObservedTransactionCurrentInsideOpen.Should().BeNull();

        await using var conn2 = await TransactionScopeHelper.OpenAutonomousConnectionAsync(
            new Func<CancellationToken, Task<SqliteConnection>>(async ct =>
            {
                Transaction.Current.Should().BeNull();
                var c = new SqliteConnection("Data Source=:memory:");
                await c.OpenAsync(ct);
                return c;
            }));
        conn2.State.Should().Be(ConnectionState.Open);

        await using var conn3 = await TransactionScopeHelper.OpenAutonomousConnectionAsync(
            new Func<CancellationToken, ValueTask<SqliteConnection>>(async ct =>
            {
                Transaction.Current.Should().BeNull();
                var c = new SqliteConnection("Data Source=:memory:");
                await c.OpenAsync(ct);
                return c;
            }));
        conn3.State.Should().Be(ConnectionState.Open);

        scope.Complete();
    }

    private sealed class CapturingTransactionDbConnection : DbConnection
    {
        public Transaction? ObservedTransactionCurrentInsideOpen { get; private set; } = new CommittableTransaction();
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "memory";
        public override string DataSource => ":memory:";
        public override string ServerVersion => "3.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() => ObservedTransactionCurrentInsideOpen = Transaction.Current;
        public override Task OpenAsync(CancellationToken cancellationToken)
        {
            ObservedTransactionCurrentInsideOpen = Transaction.Current;
            return Task.CompletedTask;
        }
        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }

    private sealed class RecordingDbConnection : DbConnection
    {
        public int LastCommandTimeout { get; set; }
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "memory";
        public override string DataSource => ":memory:";
        public override string ServerVersion => "3.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new RecordingDbCommand(this);
    }

    private sealed class RecordingDbCommand(RecordingDbConnection owner) : DbCommand
    {
        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection { get; } = new SimpleParameterCollection();
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery() { owner.LastCommandTimeout = CommandTimeout; return 1; }
        public override object? ExecuteScalar() { owner.LastCommandTimeout = CommandTimeout; return 1; }
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new SimpleDbParameter();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();
    }

    private sealed class ThrowingBusyDbConnection : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "memory";
        public override string DataSource => ":memory:";
        public override string ServerVersion => "3.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new ThrowingBusyDbCommand();
    }

    private sealed class ThrowingBusyDbCommand : DbCommand
    {
        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection { get; } = new SimpleParameterCollection();
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery() => throw new SqliteException("Database is locked", 5);
        public override object? ExecuteScalar() => throw new SqliteException("Database is locked", 5);
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new SimpleDbParameter();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new SqliteException("Database is locked", 5);
    }

    private sealed class SimpleParameterCollection : DbParameterCollection
    {
        private readonly List<object> _items = [];
        public override int Count => _items.Count;
        public override object SyncRoot => _items;
        public override int Add(object value) { _items.Add(value); return _items.Count - 1; }
        public override void AddRange(Array values) { foreach (var v in values) { _items.Add(v); } }
        public override void Clear() => _items.Clear();
        public override bool Contains(object value) => _items.Contains(value);
        public override bool Contains(string value) => false;
        public override void CopyTo(Array array, int index) => throw new NotSupportedException();
        public override System.Collections.IEnumerator GetEnumerator() => _items.GetEnumerator();
        protected override DbParameter GetParameter(int index) => (DbParameter)_items[index];
        protected override DbParameter GetParameter(string parameterName) => throw new NotSupportedException();
        public override int IndexOf(object value) => _items.IndexOf(value);
        public override int IndexOf(string parameterName) => -1;
        public override void Insert(int index, object value) => _items.Insert(index, value);
        public override void Remove(object value) => _items.Remove(value);
        public override void RemoveAt(int index) => _items.RemoveAt(index);
        public override void RemoveAt(string parameterName) { }
        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;
        protected override void SetParameter(string parameterName, DbParameter value) { }
    }

    private sealed class SimpleDbParameter : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }
        [AllowNull]
        public override string ParameterName { get; set; } = string.Empty;
        public override int Size { get; set; }
        [AllowNull]
        public override string SourceColumn { get; set; } = string.Empty;
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }
        public override void ResetDbType() { }
    }
}
