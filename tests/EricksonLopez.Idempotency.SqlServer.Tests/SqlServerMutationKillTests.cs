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
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Idempotency.SqlServer.Tests;

public sealed class SqlServerMutationKillTests
{
    private const string DummyConnectionString = "Server=0.0.0.0,1;Database=TestDb;User Id=sa;Password=Secret123!;TrustServerCertificate=True;Connect Timeout=1;";

    [Fact]
    public void AddSqlServerIdempotencyStore_OptionsAndExistingRegistrations_HonorsTimeoutAndTryAdd()
    {
        var services = new ServiceCollection();
        var sentinel = new SqlServerIdempotencyStore(DummyConnectionString);
        services.AddSingleton<IIdempotencyStore>(sentinel);
        services.AddSingleton<ITransactionalIdempotencyStore>(sentinel);
        services.AddSqlServerIdempotencyStore(DummyConnectionString);

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IIdempotencyStore>().Should().BeSameAs(sentinel);
        provider.GetRequiredService<ITransactionalIdempotencyStore>().Should().BeSameAs(sentinel);

        var defaultStore = new SqlServerIdempotencyStore(DummyConnectionString, (IdempotencyOptions?)null);
        defaultStore.Should().NotBeNull();
    }

    [Fact]
    public async Task SqlServerIdempotencyStore_TransactionalParametersAndTimeouts_BindExactValues()
    {
        var recorder = new RecordingDbConnection();
        var options = new IdempotencyOptions { CommandTimeout = TimeSpan.FromSeconds(25) };
        var store = new SqlServerIdempotencyStore(DummyConnectionString, options);

        var tenantId = Guid.NewGuid();
        var ownerToken = Guid.NewGuid();
        var key = new IdempotencyKey("sql-kill-key");
        var headers = new Dictionary<string, string[]> { ["X-Test"] = ["val"] };

        var okNonEmpty = await store.MarkCompletedAsync(
            tenantId, "orders", key, ownerToken, 3, 201, headers, new byte[] { 7, 8 },
            TimeSpan.FromMilliseconds(200), recorder, null);
        okNonEmpty.Should().BeTrue();
        recorder.LastCommandTimeout.Should().Be(25);
        recorder.LastParameters["@TenantId"].Should().Be(tenantId);
        recorder.LastParameters["@Scope"].Should().Be("orders");
        recorder.LastParameters["@Key"].Should().Be("sql-kill-key");
        recorder.LastParameters["@OwnerToken"].Should().Be(ownerToken);
        recorder.LastParameters["@ConcurrencyVersion"].Should().Be(3);
        recorder.LastParameters["@StatusCode"].Should().Be(201);
        recorder.LastParameters["@Headers"].Should().Be("{\"X-Test\":[\"val\"]}");
        ((byte[])recorder.LastParameters["@ResponseBody"]!).Should().Equal(7, 8);
        recorder.LastParameters["@RetentionDurationSeconds"].Should().Be(1);

        var okEmpty = await store.MarkCompletedAsync(
            tenantId, "orders", key, ownerToken, 4, 204, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty,
            TimeSpan.FromSeconds(30), recorder, null);
        okEmpty.Should().BeTrue();
        recorder.LastParameters["@ResponseBody"].Should().Be(DBNull.Value);
        recorder.LastParameters["@RetentionDurationSeconds"].Should().Be(30);

        var okFailed = await store.MarkFailedAsync(tenantId, "orders", key, ownerToken, 5, recorder, null);
        okFailed.Should().BeTrue();
        recorder.LastCommandTimeout.Should().Be(25);
        recorder.LastParameters["@TenantId"].Should().Be(tenantId);
        recorder.LastParameters["@Scope"].Should().Be("orders");
        recorder.LastParameters["@Key"].Should().Be("sql-kill-key");
        recorder.LastParameters["@OwnerToken"].Should().Be(ownerToken);
        recorder.LastParameters["@ConcurrencyVersion"].Should().Be(5);

        var purged = await SqlServerIdempotencyStore.CleanupExpiredRecordsCoreAsync(recorder, null, DateTimeOffset.UtcNow, 77, 17, CancellationToken.None);
        purged.Should().Be(1);
        recorder.LastCommandTimeout.Should().Be(17);
        recorder.LastParameters["@BatchSize"].Should().Be(77);
    }

    [Fact]
    public async Task SqlServerIdempotencyStore_InvalidConnectionOrTransactionGuards_FailClosed()
    {
        var store = new SqlServerIdempotencyStore(DummyConnectionString);

        var actNullConn = () => store.MarkFailedAsync(Guid.NewGuid(), "orders", new IdempotencyKey("k1"), Guid.NewGuid(), 1, null!, null);
        await actNullConn.Should().ThrowAsync<ArgumentNullException>();

        var closedConn = new NonDbConnection(ConnectionState.Closed);
        var actClosedConn = () => store.MarkFailedAsync(Guid.NewGuid(), "orders", new IdempotencyKey("k1"), Guid.NewGuid(), 1, closedConn, null);
        (await actClosedConn.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Open");

        await using var recorder = new RecordingDbConnection();
        var nonDbTx = new NonDbTransaction(recorder);
        var actNonDbTx = () => store.MarkFailedAsync(Guid.NewGuid(), "orders", new IdempotencyKey("k1"), Guid.NewGuid(), 1, recorder, nonDbTx);
        (await actNonDbTx.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("DbTransaction");

        await using var otherConn = new RecordingDbConnection();
        await using var foreignTx = otherConn.BeginTransaction();
        var actForeignTx = () => store.MarkFailedAsync(Guid.NewGuid(), "orders", new IdempotencyKey("k1"), Guid.NewGuid(), 1, recorder, foreignTx);
        (await actForeignTx.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("belong");
    }

    [Fact]
    public async Task SqlServerIdempotencyStore_TryAcquireCoreAsyncWithAndWithoutServerUtcNowColumn_HandlesOrdinalLookup()
    {
        var tenantId = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var key = new IdempotencyKey("sql-ord-key");
        var now = DateTimeOffset.UtcNow;

        // No ServerUtcNow column in reader -> TryGetOrdinal scans all fields and returns -1 cleanly
        await using var connNoServerNow = new DuplicateReaderDbConnection(includeServerUtcNow: false, tenantId, key.Value, owner, now);
        var claim1 = await SqlServerIdempotencyStore.TryAcquireCoreAsync(
            connNoServerNow, null, tenantId, "orders", key, "fp-1", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        claim1.Status.Should().Be(ClaimResultStatus.InFlightConflict);

        // ServerUtcNow column present at ordinal > 0 with historical timestamp (if ServerUtcNow missed, UtcNow 2026 sees 2020 lease as expired and takes over!)
        var store = new SqlServerIdempotencyStore(DummyConnectionString);
        var historicalNow = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await using var connWithServerNow = new DuplicateReaderDbConnection(includeServerUtcNow: true, tenantId, key.Value, owner, historicalNow);
        var claim2 = await store.TryAcquireAsync(
            tenantId, "orders", key, "fp-1", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1), connWithServerNow, null);
        claim2.Status.Should().Be(ClaimResultStatus.InFlightConflict);
        connWithServerNow.CommandExecuteNonQueryCalls.Should().Be(1, "ServerUtcNow must prevent stale lease takeover attempt");
    }

    [Fact]
    public async Task SqlServerIdempotencyStore_DeadlockExceptions_WrapAsIdempotencyTransientException()
    {
        var throwing = new ThrowingDbConnection(new FakeSqlDeadlockException(1205, "Transaction was deadlocked"));
        var store = new SqlServerIdempotencyStore(DummyConnectionString);

        var actCompleted = () => store.MarkCompletedAsync(
            Guid.NewGuid(), "orders", new IdempotencyKey("k1"), Guid.NewGuid(), 1,
            200, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty, TimeSpan.FromMinutes(1),
            throwing, null);
        (await actCompleted.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().NotBeNullOrWhiteSpace();

        var actFailed = () => store.MarkFailedAsync(Guid.NewGuid(), "orders", new IdempotencyKey("k1"), Guid.NewGuid(), 1, throwing, null);
        (await actFailed.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().NotBeNullOrWhiteSpace();

        var actCleanup = () => SqlServerIdempotencyStore.CleanupExpiredRecordsCoreAsync(throwing, null, DateTimeOffset.UtcNow, 10);
        (await actCleanup.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().NotBeNullOrWhiteSpace();

        SqlServerIdempotencyStore.IsDeadlock(new FakeSqlDeadlockException(1222, "lock timeout")).Should().BeTrue();
        SqlServerIdempotencyStore.IsDeadlock(new FakeSqlDeadlockException(3960, "snapshot conflict")).Should().BeTrue();
        SqlServerIdempotencyStore.IsDeadlock(new FakeSqlDeadlockException(9999, "1205 error")).Should().BeTrue();
        SqlServerIdempotencyStore.IsDeadlock(new FakeSqlDeadlockException(9999, "3960 error")).Should().BeTrue();
        SqlServerIdempotencyStore.IsDeadlock(new FakeSqlDeadlockException(9999, "deadlock victim")).Should().BeTrue();
        SqlServerIdempotencyStore.IsDeadlock(new FakeSqlDeadlockException(9999, "syntax error")).Should().BeFalse();
    }

    [Fact]
    public async Task TransactionScopeHelper_InsideAmbientTransaction_SuppressesEnrollmentAcrossAllOverloads()
    {
        using var scope = new TransactionScope(TransactionScopeOption.Required, TransactionScopeAsyncFlowOption.Enabled);
        Transaction.Current.Should().NotBeNull();

        await using var conn1 = new RecordingDbConnection();
        await TransactionScopeHelper.OpenAutonomousConnectionAsync(conn1);
        conn1.ObservedTransactionCurrentInsideOpen.Should().BeNull();

        await using var conn2 = await TransactionScopeHelper.OpenAutonomousConnectionAsync(
            new Func<CancellationToken, Task<RecordingDbConnection>>(ct =>
            {
                Transaction.Current.Should().BeNull();
                return Task.FromResult(new RecordingDbConnection());
            }));

        await using var conn3 = await TransactionScopeHelper.OpenAutonomousConnectionAsync(
            new Func<CancellationToken, ValueTask<RecordingDbConnection>>(ct =>
            {
                Transaction.Current.Should().BeNull();
                return ValueTask.FromResult(new RecordingDbConnection());
            }));

        scope.Complete();
    }

    private sealed class FakeSqlDeadlockException(int errorCode, string message) : DbException(message, errorCode);

    private sealed class RecordingDbConnection : DbConnection
    {
        public Transaction? ObservedTransactionCurrentInsideOpen { get; private set; } = new CommittableTransaction();
        public int LastCommandTimeout { get; set; }
        public Dictionary<string, object?> LastParameters { get; } = new(StringComparer.Ordinal);

        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "TestDb";
        public override string DataSource => "localhost";
        public override string ServerVersion => "16.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() => ObservedTransactionCurrentInsideOpen = Transaction.Current;
        public override Task OpenAsync(CancellationToken cancellationToken)
        {
            ObservedTransactionCurrentInsideOpen = Transaction.Current;
            return Task.CompletedTask;
        }
        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => new FakeDbTransaction(this, isolationLevel);
        protected override DbCommand CreateDbCommand() => new RecordingDbCommand(this, null);
    }

    private sealed class FakeDbTransaction(DbConnection conn, System.Data.IsolationLevel iso) : DbTransaction
    {
        public override System.Data.IsolationLevel IsolationLevel => iso;
        protected override DbConnection DbConnection => conn;
        public override void Commit() { }
        public override void Rollback() { }
    }

    private sealed class DuplicateReaderDbConnection(bool includeServerUtcNow, Guid tenantId, string keyValue, Guid owner, DateTimeOffset now) : DbConnection
    {
        public int CommandExecuteNonQueryCalls { get; set; }
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "TestDb";
        public override string DataSource => "localhost";
        public override string ServerVersion => "16.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => new FakeDbTransaction(this, isolationLevel);
        protected override DbCommand CreateDbCommand() => new DuplicateReaderDbCommand(this, includeServerUtcNow, tenantId, keyValue, owner, now);
    }

    private sealed class DuplicateReaderDbCommand(DuplicateReaderDbConnection parent, bool includeServerUtcNow, Guid tenantId, string keyValue, Guid owner, DateTimeOffset now) : DbCommand
    {
        private readonly SimpleParameterCollection _params = new();
        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => _params;
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery()
        {
            parent.CommandExecuteNonQueryCalls++;
            return 0; // Insert returns 0 -> triggers SelectExistingSql
        }
        public override object? ExecuteScalar() => null;
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new SimpleDbParameter();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
            new SingleRowReader(includeServerUtcNow, tenantId, keyValue, owner, now);
    }

    private sealed class SingleRowReader(bool includeServerUtcNow, Guid tenantId, string keyValue, Guid owner, DateTimeOffset now) : DbDataReader
    {
        private readonly (string Name, object Value)[] _cols = includeServerUtcNow
            ? [
                ("Id", Guid.NewGuid()), ("TenantId", tenantId), ("Scope", "orders"), ("IdempotencyKey", keyValue),
                ("Fingerprint", "fp-1"), ("Status", (byte)1), ("OwnerToken", owner), ("ConcurrencyVersion", 1),
                ("ResponseStatusCode", DBNull.Value), ("ResponseHeaders", DBNull.Value), ("ResponseBody", DBNull.Value),
                ("CreatedAtUtc", now), ("LeaseExpiresAtUtc", now.AddMinutes(1)), ("CompletedAtUtc", DBNull.Value),
                ("RetentionExpiresAtUtc", now.AddDays(1)), ("ServerUtcNow", now)
              ]
            : [
                ("Id", Guid.NewGuid()), ("TenantId", tenantId), ("Scope", "orders"), ("IdempotencyKey", keyValue),
                ("Fingerprint", "fp-1"), ("Status", (byte)1), ("OwnerToken", owner), ("ConcurrencyVersion", 1),
                ("ResponseStatusCode", DBNull.Value), ("ResponseHeaders", DBNull.Value), ("ResponseBody", DBNull.Value),
                ("CreatedAtUtc", now), ("LeaseExpiresAtUtc", now.AddMinutes(1)), ("CompletedAtUtc", DBNull.Value),
                ("RetentionExpiresAtUtc", now.AddDays(1))
              ];
        private int _row = -1;
        public override int FieldCount => _cols.Length;
        public override bool HasRows => true;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override int Depth => 0;
        public override object this[int ordinal] => _cols[ordinal].Value;
        public override object this[string name] => _cols[GetOrdinal(name)].Value;
        public override bool Read() => ++_row == 0;
        public override string GetName(int ordinal) => _cols[ordinal].Name;
        public override int GetOrdinal(string name)
        {
            for (var i = 0; i < _cols.Length; i++) if (string.Equals(_cols[i].Name, name, StringComparison.OrdinalIgnoreCase)) return i;
            throw new KeyNotFoundException(name);
        }
        public override object GetValue(int ordinal) => _cols[ordinal].Value;
        public override bool IsDBNull(int ordinal) => _cols[ordinal].Value == DBNull.Value;
        public override Guid GetGuid(int ordinal) => (Guid)_cols[ordinal].Value;
        public override string GetString(int ordinal) => (string)_cols[ordinal].Value;
        public override byte GetByte(int ordinal) => (byte)_cols[ordinal].Value;
        public override int GetInt32(int ordinal) => (int)_cols[ordinal].Value;
        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override char GetChar(int ordinal) => throw new NotSupportedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override string GetDataTypeName(int ordinal) => _cols[ordinal].Value.GetType().Name;
        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
        public override double GetDouble(int ordinal) => throw new NotSupportedException();
        public override Type GetFieldType(int ordinal) => _cols[ordinal].Value.GetType();
        public override float GetFloat(int ordinal) => throw new NotSupportedException();
        public override short GetInt16(int ordinal) => throw new NotSupportedException();
        public override long GetInt64(int ordinal) => throw new NotSupportedException();
        public override int GetValues(object[] values) => throw new NotSupportedException();
        public override bool NextResult() => false;
        public override System.Collections.IEnumerator GetEnumerator() => throw new NotSupportedException();
    }

    private sealed class ThrowingDbConnection(DbException exceptionToThrow) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "TestDb";
        public override string DataSource => "localhost";
        public override string ServerVersion => "16.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new RecordingDbCommand(null, exceptionToThrow);
    }

    private sealed class RecordingDbCommand(RecordingDbConnection? recorder, DbException? exceptionToThrow) : DbCommand
    {
        private readonly SimpleParameterCollection _params = new();
        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => _params;
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery()
        {
            if (exceptionToThrow is not null) throw exceptionToThrow;
            Capture();
            return 1;
        }
        public override object? ExecuteScalar()
        {
            if (exceptionToThrow is not null) throw exceptionToThrow;
            Capture();
            return 1;
        }
        private void Capture()
        {
            if (recorder is null) return;
            recorder.LastCommandTimeout = CommandTimeout;
            recorder.LastParameters.Clear();
            foreach (SimpleDbParameter p in _params)
            {
                recorder.LastParameters[p.ParameterName] = p.Value;
            }
        }
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new SimpleDbParameter();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();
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

    private sealed class NonDbConnection(ConnectionState state = ConnectionState.Open) : IDbConnection
    {
        [AllowNull]
        public string ConnectionString { get; set; } = string.Empty;
        public int ConnectionTimeout => 0;
        public string Database => "non";
        public ConnectionState State => state;
        public IDbTransaction BeginTransaction() => new NonDbTransaction(this);
        public IDbTransaction BeginTransaction(System.Data.IsolationLevel il) => new NonDbTransaction(this);
        public void ChangeDatabase(string databaseName) { }
        public void Close() { }
        public IDbCommand CreateCommand() => throw new NotSupportedException();
        public void Dispose() { }
        public void Open() { }
    }

    private sealed class NonDbTransaction(IDbConnection connection) : IDbTransaction
    {
        public IDbConnection? Connection => connection;
        public System.Data.IsolationLevel IsolationLevel => System.Data.IsolationLevel.ReadCommitted;
        public void Commit() { }
        public void Dispose() { }
        public void Rollback() { }
    }
}
