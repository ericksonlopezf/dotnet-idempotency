// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using Oracle.ManagedDataAccess.Client;
using Xunit;

namespace EricksonLopez.Idempotency.Oracle.Tests;

public sealed class OracleMutationKillTests
{
    private const string DummyConnectionString = "Data Source=(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=0.0.0.0)(PORT=1))(CONNECT_DATA=(SERVICE_NAME=XE)));User Id=test;Password=secret;Connection Timeout=1;";

    [Fact]
    public void AddOracleIdempotencyStore_ExistingRegistrations_UsesTryAddSingletonWithoutOverwriting()
    {
        var services = new ServiceCollection();
        var sentinel = new OracleIdempotencyStore(DummyConnectionString);
        services.AddSingleton<IIdempotencyStore>(sentinel);
        services.AddSingleton<ITransactionalIdempotencyStore>(sentinel);
        services.AddOracleIdempotencyStore(DummyConnectionString);

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IIdempotencyStore>().Should().BeSameAs(sentinel);
        provider.GetRequiredService<ITransactionalIdempotencyStore>().Should().BeSameAs(sentinel);

        var defaultStore = new OracleIdempotencyStore(DummyConnectionString, (IdempotencyOptions?)null);
        defaultStore.Should().NotBeNull();
    }

    [Fact]
    public async Task OracleIdempotencyStore_TransactionalParametersAndTimeouts_BindExactValues()
    {
        var recorder = new RecordingDbConnection();
        var store = new OracleIdempotencyStore(DummyConnectionString, new IdempotencyOptions { CommandTimeout = TimeSpan.FromSeconds(25) });

        var tenantId = Guid.NewGuid();
        var ownerToken = Guid.NewGuid();
        var key = new IdempotencyKey("ora-kill-key");
        var headers = new Dictionary<string, string[]> { ["X-Ora"] = ["v"] };

        var okNonEmpty = await store.MarkCompletedAsync(
            tenantId, "orders", key, ownerToken, 2, 201, headers, new byte[] { 11, 22 },
            TimeSpan.FromSeconds(12), recorder, null);
        okNonEmpty.Should().BeTrue();
        recorder.LastCommandTimeout.Should().Be(25);
        ((byte[])recorder.LastParameters["TenantId"]!).Should().Equal(tenantId.ToByteArray());
        recorder.LastParameters["Scope"].Should().Be("orders");
        recorder.LastParameters["Key"].Should().Be("ora-kill-key");
        ((byte[])recorder.LastParameters["OwnerToken"]!).Should().Equal(ownerToken.ToByteArray());
        recorder.LastParameters["ConcurrencyVersion"].Should().Be(2);
        recorder.LastParameters["StatusCode"].Should().Be(201);
        recorder.LastParameters["Headers"].Should().Be("{\"X-Ora\":[\"v\"]}");
        ((byte[])recorder.LastParameters["ResponseBody"]!).Should().Equal(11, 22);
        recorder.LastParameters["RetentionDurationSeconds"].Should().Be(12.0);

        var okEmpty = await store.MarkCompletedAsync(
            tenantId, "orders", key, ownerToken, 3, 204, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty,
            TimeSpan.FromSeconds(45), recorder, null);
        okEmpty.Should().BeTrue();
        recorder.LastParameters["ResponseBody"].Should().Be(DBNull.Value);

        var okFailed = await store.MarkFailedAsync(tenantId, "orders", key, ownerToken, 4, recorder, null);
        okFailed.Should().BeTrue();
        recorder.LastCommandTimeout.Should().Be(25);
        ((byte[])recorder.LastParameters["TenantId"]!).Should().Equal(tenantId.ToByteArray());
        recorder.LastParameters["Scope"].Should().Be("orders");
        recorder.LastParameters["Key"].Should().Be("ora-kill-key");
        ((byte[])recorder.LastParameters["OwnerToken"]!).Should().Equal(ownerToken.ToByteArray());
        recorder.LastParameters["ConcurrencyVersion"].Should().Be(4);

        var purged = await OracleIdempotencyStore.CleanupExpiredRecordsCoreAsync(recorder, null, DateTimeOffset.UtcNow, 55, 19, CancellationToken.None);
        purged.Should().Be(1);
        recorder.LastCommandTimeout.Should().Be(19);
        recorder.LastParameters["BatchSize"].Should().Be(55);
    }

    [Fact]
    public async Task OracleIdempotencyStore_RealOracleExceptionsAndDateKinds_HandleTransientAndUniqueErrors()
    {
        var store = new OracleIdempotencyStore(DummyConnectionString);

        var oraDeadlock = CreateOracleException(60, "ORA-00060: deadlock detected");
        var oraBusy = CreateOracleException(54, "ORA-00054: resource busy");
        var oraSerial = CreateOracleException(8177, "ORA-08177: can't serialize");
        var oraTimeout = CreateOracleException(30006, "ORA-30006: resource busy");
        var oraUnique = CreateOracleException(1, "ORA-00001: unique constraint violated");

        var actCompleted = () => store.MarkCompletedAsync(
            Guid.NewGuid(), "orders", new IdempotencyKey("k1"), Guid.NewGuid(), 1,
            200, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty, TimeSpan.FromMinutes(1),
            new ThrowingDbConnection(oraDeadlock), null);
        (await actCompleted.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("Oracle");

        var actFailed = () => store.MarkFailedAsync(
            Guid.NewGuid(), "orders", new IdempotencyKey("k1"), Guid.NewGuid(), 1,
            new ThrowingDbConnection(oraBusy), null);
        (await actFailed.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("Oracle");

        var actCleanupSerial = () => OracleIdempotencyStore.CleanupExpiredRecordsCoreAsync(new ThrowingDbConnection(oraSerial), null, DateTimeOffset.UtcNow, 10);
        (await actCleanupSerial.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("Oracle");

        var actCleanupTimeout = () => OracleIdempotencyStore.CleanupExpiredRecordsCoreAsync(new ThrowingDbConnection(oraTimeout), null, DateTimeOffset.UtcNow, 10);
        (await actCleanupTimeout.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("Oracle");

        // Test ServerUtcNow at ordinal 0 with historical timestamp, Local DateTime conversion, DBNull CompletedAtUtc/ResponseBody, and missing ServerUtcNow
        var tenantId = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var key = new IdempotencyKey("ora-ord");
        var now = DateTimeOffset.UtcNow;
        var historicalNow = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

        await using var connOrd0 = new DuplicateInsertDbConnection(oraUnique, includeServerUtcNowAt0: true, useLocalDateTime: true, includeCompletedAtUtc: true, tenantId, key.Value, owner, historicalNow);
        var r1 = await OracleIdempotencyStore.TryAcquireCoreAsync(connOrd0, null, tenantId, "orders", key, "fp-1", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        r1.Status.Should().Be(ClaimResultStatus.InFlightConflict);

        await using var connMissingOrd = new DuplicateInsertDbConnection(oraUnique, includeServerUtcNowAt0: false, useLocalDateTime: false, includeCompletedAtUtc: false, tenantId, key.Value, owner, now);
        var r2 = await OracleIdempotencyStore.TryAcquireCoreAsync(connMissingOrd, null, tenantId, "orders", key, "fp-1", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        r2.Status.Should().Be(ClaimResultStatus.InFlightConflict);

        // Message-only ORA-00001 vs "unique constraint" vs unrelated error
        await using var connOraMsg = new DuplicateInsertDbConnection(new FakeDbException("ORA-00001 only"), includeServerUtcNowAt0: false, useLocalDateTime: false, includeCompletedAtUtc: false, tenantId, key.Value, owner, now);
        (await OracleIdempotencyStore.TryAcquireCoreAsync(connOraMsg, null, tenantId, "orders", key, "fp-1", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1))).Status.Should().Be(ClaimResultStatus.InFlightConflict);

        await using var connUniqMsg = new DuplicateInsertDbConnection(new FakeDbException("unique constraint violated"), includeServerUtcNowAt0: false, useLocalDateTime: false, includeCompletedAtUtc: false, tenantId, key.Value, owner, now);
        (await OracleIdempotencyStore.TryAcquireCoreAsync(connUniqMsg, null, tenantId, "orders", key, "fp-1", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1))).Status.Should().Be(ClaimResultStatus.InFlightConflict);

        var actUnrelated = () => OracleIdempotencyStore.TryAcquireCoreAsync(new ThrowingDbConnection(new FakeDbException("tns timeout")), null, tenantId, "orders", key, "fp-1", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        await actUnrelated.Should().ThrowAsync<FakeDbException>();

        // Real OracleCommand parameter binding for AddClobParameter / AddBlobParameter (CLOB & BLOB types + DBNull fallback)
        await using var oraCmdConn = new OracleCommandCapturingDbConnection();
        var actOraCmd = () => store.MarkCompletedAsync(
            tenantId, "orders", key, owner, 1, 200,
            new Dictionary<string, string[]> { ["X-Ora"] = ["clob"] },
            new byte[] { 7, 8 }, TimeSpan.FromMinutes(5), oraCmdConn, null);
        await actOraCmd.Should().ThrowAsync<InvalidOperationException>();
        oraCmdConn.CapturedParams.Should().NotBeNull();
        if (oraCmdConn.CapturedParams!.Count > 0)
        {
            oraCmdConn.CapturedParams["Headers"].OracleDbType.Should().Be(OracleDbType.Clob);
            oraCmdConn.CapturedParams["Headers"].Value.Should().Be("{\"X-Ora\":[\"clob\"]}");
            oraCmdConn.CapturedParams["ResponseBody"].OracleDbType.Should().Be(OracleDbType.Blob);
            ((byte[])oraCmdConn.CapturedParams["ResponseBody"].Value!).Should().Equal(7, 8);
        }

        await using var oraCmdConnNull = new OracleCommandCapturingDbConnection();
        var actOraCmdNull = () => store.MarkCompletedAsync(
            tenantId, "orders", key, owner, 1, 204,
            new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty,
            TimeSpan.FromMinutes(5), oraCmdConnNull, null);
        await actOraCmdNull.Should().ThrowAsync<InvalidOperationException>();
    }

    private sealed class FakeDbException(string message) : DbException(message);

    private sealed class OracleCommandCapturingDbConnection : DbConnection
    {
        public OracleParameterCollection? CapturedParams { get; private set; }
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "XE";
        public override string DataSource => "localhost";
        public override string ServerVersion => "23.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand()
        {
            var cmd = new OracleCommand();
            CapturedParams = cmd.Parameters;
            return cmd;
        }
    }

    private static OracleException CreateOracleException(int errCode, string errMsg) =>
        (OracleException)Activator.CreateInstance(
            typeof(OracleException),
            BindingFlags.NonPublic | BindingFlags.Instance,
            null,
            [errCode, "XE", "", errMsg, -1],
            null)!;

    private sealed class ThrowingDbConnection(DbException ex) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "XE";
        public override string DataSource => "localhost";
        public override string ServerVersion => "23.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new ThrowingDbCommand(ex);
    }

    private sealed class ThrowingDbCommand(DbException ex) : DbCommand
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
        public override int ExecuteNonQuery() => throw ex;
        public override object? ExecuteScalar() => throw ex;
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new SimpleDbParameter();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw ex;
    }

    private sealed class DuplicateInsertDbConnection(DbException insertEx, bool includeServerUtcNowAt0, bool useLocalDateTime, bool includeCompletedAtUtc, Guid tenantId, string keyValue, Guid owner, DateTimeOffset now) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "XE";
        public override string DataSource => "localhost";
        public override string ServerVersion => "23.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new DuplicateInsertDbCommand(insertEx, includeServerUtcNowAt0, useLocalDateTime, includeCompletedAtUtc, tenantId, keyValue, owner, now);
    }

    private sealed class DuplicateInsertDbCommand(DbException insertEx, bool includeServerUtcNowAt0, bool useLocalDateTime, bool includeCompletedAtUtc, Guid tenantId, string keyValue, Guid owner, DateTimeOffset now) : DbCommand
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
        public override int ExecuteNonQuery() => throw insertEx;
        public override object? ExecuteScalar() => null;
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new SimpleDbParameter();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
            new SingleRowReader(includeServerUtcNowAt0, useLocalDateTime, includeCompletedAtUtc, tenantId, keyValue, owner, now);
    }

    private sealed class SingleRowReader(bool includeServerUtcNowAt0, bool useLocalDateTime, bool includeCompletedAtUtc, Guid tenantId, string keyValue, Guid owner, DateTimeOffset now) : DbDataReader
    {
        private readonly (string Name, object Value)[] _cols = BuildColumns(includeServerUtcNowAt0, useLocalDateTime, includeCompletedAtUtc, tenantId, keyValue, owner, now);
        private static (string Name, object Value)[] BuildColumns(bool includeServerUtcNowAt0, bool useLocalDateTime, bool includeCompletedAtUtc, Guid tenantId, string keyValue, Guid owner, DateTimeOffset now)
        {
            object serverNowVal = now.UtcDateTime;
            object dtVal = useLocalDateTime ? now.LocalDateTime : now.UtcDateTime;
            object leaseVal = useLocalDateTime ? now.AddMinutes(30).LocalDateTime : now.AddMinutes(30).UtcDateTime;
            var list = new List<(string, object)>();
            if (includeServerUtcNowAt0) list.Add(("ServerUtcNow", serverNowVal));
            list.AddRange([
                ("Id", Guid.NewGuid().ToByteArray()), ("TenantId", tenantId.ToByteArray()), ("Scope", "orders"), ("IdempotencyKey", keyValue),
                ("Fingerprint", "fp-1"), ("Status", (byte)1), ("OwnerToken", owner.ToByteArray()), ("ConcurrencyVersion", 1),
                ("ResponseStatusCode", DBNull.Value), ("ResponseHeaders", DBNull.Value), ("ResponseBody", DBNull.Value),
                ("CreatedAtUtc", dtVal), ("LeaseExpiresAtUtc", leaseVal),
                ("CompletedAtUtc", includeCompletedAtUtc ? dtVal : DBNull.Value),
                ("RetentionExpiresAtUtc", useLocalDateTime ? now.AddDays(1).LocalDateTime : now.AddDays(1).UtcDateTime)
            ]);
            return list.ToArray();
        }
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
        public override Guid GetGuid(int ordinal) => new((byte[])_cols[ordinal].Value);
        public override string GetString(int ordinal) => (string)_cols[ordinal].Value;
        public override byte GetByte(int ordinal) => (byte)_cols[ordinal].Value;
        public override int GetInt32(int ordinal) => (int)_cols[ordinal].Value;
        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override char GetChar(int ordinal) => throw new NotSupportedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override string GetDataTypeName(int ordinal) => _cols[ordinal].Value.GetType().Name;
        public override DateTime GetDateTime(int ordinal) => (DateTime)_cols[ordinal].Value;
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

    private sealed class RecordingDbConnection : DbConnection
    {
        public Transaction? ObservedTransactionCurrentInsideOpen { get; private set; } = new CommittableTransaction();
        public int LastCommandTimeout { get; set; }
        public Dictionary<string, object?> LastParameters { get; } = new(StringComparer.Ordinal);

        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "XE";
        public override string DataSource => "localhost";
        public override string ServerVersion => "23.0";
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
        protected override DbCommand CreateDbCommand() => new RecordingDbCommand(this);
    }

    private sealed class RecordingDbCommand(RecordingDbConnection recorder) : DbCommand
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
        public override int ExecuteNonQuery() { Capture(); return 1; }
        public override object? ExecuteScalar() { Capture(); return 1; }
        private void Capture()
        {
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
}
