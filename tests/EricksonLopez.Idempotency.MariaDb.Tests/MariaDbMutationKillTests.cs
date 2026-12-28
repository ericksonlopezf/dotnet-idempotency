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
using MySqlConnector;
using Xunit;

namespace EricksonLopez.Idempotency.MariaDb.Tests;

public sealed class MariaDbMutationKillTests
{
    private const string DummyConnectionString = "Server=0.0.0.0;Port=1;Database=test;Uid=root;Pwd=test;ConnectionTimeout=1;";

    [Fact]
    public void AddMariaDbIdempotencyStore_ExistingRegistrations_UsesTryAddSingletonWithoutOverwriting()
    {
        var services = new ServiceCollection();
        var ds = new MySqlDataSource(DummyConnectionString);
        var sentinel = new MariaDbIdempotencyStore(ds);
        services.AddSingleton(ds);
        services.AddSingleton<IIdempotencyStore>(sentinel);
        services.AddSingleton<ITransactionalIdempotencyStore>(sentinel);
        services.AddMariaDbIdempotencyStore();

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IIdempotencyStore>().Should().BeSameAs(sentinel);
        provider.GetRequiredService<ITransactionalIdempotencyStore>().Should().BeSameAs(sentinel);

        var defaultStore = new MariaDbIdempotencyStore(ds, (IdempotencyOptions?)null);
        defaultStore.Should().NotBeNull();
    }

    [Fact]
    public async Task MariaDbIdempotencyStore_TransactionalParametersAndTimeouts_BindExactValues()
    {
        var recorder = new RecordingDbConnection();
        var ds = new MySqlDataSource(DummyConnectionString);
        var store = new MariaDbIdempotencyStore(ds, new IdempotencyOptions { CommandTimeout = TimeSpan.FromSeconds(25) });

        var tenantId = Guid.NewGuid();
        var ownerToken = Guid.NewGuid();
        var key = new IdempotencyKey("maria-kill-key");
        var headers = new Dictionary<string, string[]> { ["X-Maria"] = ["v"] };

        var okNonEmpty = await store.MarkCompletedAsync(
            tenantId, "orders", key, ownerToken, 2, 201, headers, new byte[] { 5, 6 },
            TimeSpan.FromMilliseconds(150), recorder, null);
        okNonEmpty.Should().BeTrue();
        recorder.LastCommandTimeout.Should().Be(25);
        recorder.LastParameters["@TenantId"].Should().Be(tenantId);
        recorder.LastParameters["@Scope"].Should().Be("orders");
        recorder.LastParameters["@Key"].Should().Be("maria-kill-key");
        recorder.LastParameters["@OwnerToken"].Should().Be(ownerToken);
        recorder.LastParameters["@ConcurrencyVersion"].Should().Be(2);
        recorder.LastParameters["@StatusCode"].Should().Be(201);
        recorder.LastParameters["@Headers"].Should().Be("{\"X-Maria\":[\"v\"]}");
        ((byte[])recorder.LastParameters["@ResponseBody"]!).Should().Equal(5, 6);
        recorder.LastParameters["@RetentionDurationSeconds"].Should().Be(1L);

        var okEmpty = await store.MarkCompletedAsync(
            tenantId, "orders", key, ownerToken, 3, 204, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty,
            TimeSpan.FromSeconds(45), recorder, null);
        okEmpty.Should().BeTrue();
        recorder.LastParameters["@ResponseBody"].Should().Be(DBNull.Value);
        recorder.LastParameters["@RetentionDurationSeconds"].Should().Be(45L);

        var okFailed = await store.MarkFailedAsync(tenantId, "orders", key, ownerToken, 4, recorder, null);
        okFailed.Should().BeTrue();
        recorder.LastCommandTimeout.Should().Be(25);
        recorder.LastParameters["@TenantId"].Should().Be(tenantId);
        recorder.LastParameters["@Scope"].Should().Be("orders");
        recorder.LastParameters["@Key"].Should().Be("maria-kill-key");
        recorder.LastParameters["@OwnerToken"].Should().Be(ownerToken);
        recorder.LastParameters["@ConcurrencyVersion"].Should().Be(4);

        var purged = await MariaDbIdempotencyStore.CleanupExpiredRecordsCoreAsync(recorder, null, DateTimeOffset.UtcNow, 55, 19, CancellationToken.None);
        purged.Should().Be(1);
        recorder.LastCommandTimeout.Should().Be(19);
        recorder.LastParameters["@BatchSize"].Should().Be(55);
    }

    [Fact]
    public async Task MariaDbIdempotencyStore_RealMySqlExceptionsAndServerUtcNowOrdinals_HandleTransientAndUniqueErrors()
    {
        var realDeadlockEx = CreateMySqlException(MySqlErrorCode.LockDeadlock, "Deadlock");
        var realTimeoutEx = CreateMySqlException(MySqlErrorCode.LockWaitTimeout, "Lock wait");
        var realUniqueEx = CreateMySqlException(MySqlErrorCode.DuplicateKeyEntry, "Duplicate entry");
        var ds = new MySqlDataSource(DummyConnectionString);
        var store = new MariaDbIdempotencyStore(ds);

        var throwing = new ThrowingDbConnection(realDeadlockEx);
        var actCompleted = () => store.MarkCompletedAsync(
            Guid.NewGuid(), "orders", new IdempotencyKey("k1"), Guid.NewGuid(), 1,
            200, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty, TimeSpan.FromMinutes(1), throwing, null);
        (await actCompleted.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("MariaDB");

        var actFailed = () => store.MarkFailedAsync(Guid.NewGuid(), "orders", new IdempotencyKey("k1"), Guid.NewGuid(), 1, throwing, null);
        (await actFailed.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("MariaDB");

        var actCleanup = () => MariaDbIdempotencyStore.CleanupExpiredRecordsCoreAsync(new ThrowingDbConnection(realTimeoutEx), null, DateTimeOffset.UtcNow, 10);
        (await actCleanup.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("MariaDB");

        // ServerUtcNow at ordinal 0 with historical timestamp (kills serverNowOrd > 0 / null / TryGetOrdinal mutations!)
        var tenantId = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var key = new IdempotencyKey("maria-ord");
        var now = DateTimeOffset.UtcNow;
        var historicalNow = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

        await using var connOrd0 = new DuplicateInsertDbConnection(realUniqueEx, includeServerUtcNowAt0: true, includeCompletedAtUtc: true, tenantId, key.Value, owner, historicalNow);
        var r1 = await MariaDbIdempotencyStore.TryAcquireCoreAsync(connOrd0, null, tenantId, "orders", key, "fp-1", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        r1.Status.Should().Be(ClaimResultStatus.InFlightConflict);

        await using var connMsgOnly = new DuplicateInsertDbConnection(new FakeDbException("Duplicate entry only"), includeServerUtcNowAt0: false, includeCompletedAtUtc: false, tenantId, key.Value, owner, now);
        var r2 = await MariaDbIdempotencyStore.TryAcquireCoreAsync(connMsgOnly, null, tenantId, "orders", key, "fp-1", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        r2.Status.Should().Be(ClaimResultStatus.InFlightConflict);

        await using var connCodeOnly = new DuplicateInsertDbConnection(new FakeDbException("1062 error only"), includeServerUtcNowAt0: false, includeCompletedAtUtc: false, tenantId, key.Value, owner, now);
        var r3 = await MariaDbIdempotencyStore.TryAcquireCoreAsync(connCodeOnly, null, tenantId, "orders", key, "fp-1", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        r3.Status.Should().Be(ClaimResultStatus.InFlightConflict);

        // Unrelated DbException must rethrow (not be treated as unique constraint violation)
        await using var connUnrelated = new ThrowingDbConnection(new FakeDbException("connection reset by peer"));
        var actUnrelated = () => MariaDbIdempotencyStore.TryAcquireCoreAsync(connUnrelated, null, tenantId, "orders", key, "fp-1", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        await actUnrelated.Should().ThrowAsync<FakeDbException>();
    }

    [Fact]
    public async Task MariaDbIdempotencyStore_TryAcquireStagesParametersBoundariesAndGuards_EnforceContracts()
    {
        var ds = new MySqlDataSource(DummyConnectionString);
        var zeroTimeoutStore = new MariaDbIdempotencyStore(ds, TimeSpan.Zero);
        var customTimeoutStore = new MariaDbIdempotencyStore(ds, TimeSpan.FromSeconds(25));
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("maria-full-acq");

        // 1. CreateCommand guards (null conn, non-DbConnection, closed conn, non-DbTransaction, foreign tx, valid tx)
        var actNull = () => zeroTimeoutStore.MarkFailedAsync(tenantId, "orders", key, Guid.NewGuid(), 1, null!, null);
        await actNull.Should().ThrowAsync<ArgumentNullException>();

        var actNonDbConn = () => zeroTimeoutStore.MarkFailedAsync(tenantId, "orders", key, Guid.NewGuid(), 1, new NonDbConnection(ConnectionState.Open), null);
        (await actNonDbConn.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("DbConnection");

        await using var closedDbConn = new ScriptedMariaDbConnection { SimulatedState = ConnectionState.Closed };
        var actClosed = () => zeroTimeoutStore.MarkFailedAsync(tenantId, "orders", key, Guid.NewGuid(), 1, closedDbConn, null);
        (await actClosed.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Open");

        await using var openConn = new ScriptedMariaDbConnection();
        var actNonDbTx = () => zeroTimeoutStore.MarkFailedAsync(tenantId, "orders", key, Guid.NewGuid(), 1, openConn, new NonDbTransaction(openConn));
        (await actNonDbTx.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("DbTransaction");

        await using var foreignConn = new ScriptedMariaDbConnection();
        await using var foreignTx = foreignConn.BeginTransaction();
        var actForeignTx = () => zeroTimeoutStore.MarkFailedAsync(tenantId, "orders", key, Guid.NewGuid(), 1, openConn, foreignTx);
        (await actForeignTx.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("belong");

        // 2. AcquiredNew + timeout floor (TimeSpan.Zero -> 1s) + sub-ms/sub-s floor vs scaled lease/retention + valid tx
        await using var validTx = openConn.BeginTransaction();
        openConn.NonQueryQueue.Enqueue(1);
        var acqMin = await zeroTimeoutStore.TryAcquireAsync(
            tenantId, "orders", key, "fp-min", TimeSpan.Zero, TimeSpan.FromMilliseconds(50), openConn, validTx);
        acqMin.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        acqMin.OwnerToken.Should().NotBeNull().And.NotBe(Guid.Empty);
        acqMin.ConcurrencyVersion.Should().Be(1);
        var insMin = openConn.Captured[0];
        insMin.CommandTimeout.Should().Be(1);
        insMin.Transaction.Should().BeSameAs(validTx);
        ((Guid)insMin.Parameters["@Id"]!).Should().NotBe(Guid.Empty).And.NotBe(tenantId).And.NotBe(acqMin.OwnerToken!.Value);
        insMin.Parameters["@TenantId"].Should().Be(tenantId);
        insMin.Parameters["@Scope"].Should().Be("orders");
        insMin.Parameters["@Key"].Should().Be("maria-full-acq");
        insMin.Parameters["@Fingerprint"].Should().Be("fp-min");
        insMin.Parameters["@OwnerToken"].Should().Be(acqMin.OwnerToken.Value);
        insMin.Parameters["@LeaseDurationMicroseconds"].Should().Be(1000L);
        insMin.Parameters["@RetentionDurationSeconds"].Should().Be(1L);

        openConn.Captured.Clear();
        openConn.NonQueryQueue.Enqueue(1);
        var acqScaled = await customTimeoutStore.TryAcquireAsync(
            tenantId, "orders", key, "fp-scaled", TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(42), openConn, null);
        acqScaled.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        openConn.Captured[0].CommandTimeout.Should().Be(25);
        openConn.Captured[0].Parameters["@LeaseDurationMicroseconds"].Should().Be(3_000_000L);
        openConn.Captured[0].Parameters["@RetentionDurationSeconds"].Should().Be(42L);

        // 3. Stage-specific transient MySqlException on INSERT, SELECT, and STEAL
        var deadlockEx = CreateMySqlException(MySqlErrorCode.LockDeadlock, "Deadlock");
        var uniqueEx = CreateMySqlException(MySqlErrorCode.DuplicateKeyEntry, "Duplicate entry");
        var fixedNow = new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);

        await using var errInsConn = new ScriptedMariaDbConnection();
        errInsConn.NonQueryQueue.Enqueue(deadlockEx);
        var actErrIns = () => MariaDbIdempotencyStore.TryAcquireCoreAsync(errInsConn, null, tenantId, "orders", key, "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        (await actErrIns.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("acquiring MariaDB");

        await using var errSelConn = new ScriptedMariaDbConnection();
        errSelConn.NonQueryQueue.Enqueue(uniqueEx);
        errSelConn.ReaderQueue.Enqueue(deadlockEx);
        var actErrSel = () => MariaDbIdempotencyStore.TryAcquireCoreAsync(errSelConn, null, tenantId, "orders", key, "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        (await actErrSel.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("querying existing MariaDB");

        await using var errStealConn = new ScriptedMariaDbConnection();
        errStealConn.NonQueryQueue.Enqueue(uniqueEx);
        errStealConn.ReaderQueue.Enqueue(BuildRow(tenantId, key.Value, "fp-old", 3, 7, fixedNow.AddMinutes(-5), fixedNow.AddMinutes(-5), fixedNow, fixedNow));
        errStealConn.NonQueryQueue.Enqueue(deadlockEx);
        var actErrSteal = () => MariaDbIdempotencyStore.TryAcquireCoreAsync(errStealConn, null, tenantId, "orders", key, "fp-new", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        (await actErrSteal.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("stealing MariaDB");

        // 4. Exact equality boundaries (Completed RetentionExpiresAtUtc == ServerUtcNow & Processing LeaseExpiresAtUtc == ServerUtcNow)
        await using var eqCompletedConn = new ScriptedMariaDbConnection();
        eqCompletedConn.NonQueryQueue.Enqueue(uniqueEx);
        eqCompletedConn.ReaderQueue.Enqueue(BuildRow(tenantId, key.Value, "fp-eq", 2, 4, fixedNow, fixedNow, fixedNow, fixedNow));
        var replayClaim = await MariaDbIdempotencyStore.TryAcquireCoreAsync(eqCompletedConn, null, tenantId, "orders", key, "fp-eq", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        replayClaim.Status.Should().Be(ClaimResultStatus.CompletedReplay);
        eqCompletedConn.Captured[1].Parameters["@TenantId"].Should().Be(tenantId);
        eqCompletedConn.Captured[1].Parameters["@Scope"].Should().Be("orders");
        eqCompletedConn.Captured[1].Parameters["@Key"].Should().Be("maria-full-acq");

        await using var mismatchCompletedConn = new ScriptedMariaDbConnection();
        mismatchCompletedConn.NonQueryQueue.Enqueue(uniqueEx);
        mismatchCompletedConn.ReaderQueue.Enqueue(BuildRow(tenantId, key.Value, "fp-stored", 2, 4, fixedNow, fixedNow, fixedNow, fixedNow));
        var mmClaim = await MariaDbIdempotencyStore.TryAcquireCoreAsync(mismatchCompletedConn, null, tenantId, "orders", key, "fp-different", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        mmClaim.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);

        await using var eqProcessingConn = new ScriptedMariaDbConnection();
        eqProcessingConn.NonQueryQueue.Enqueue(uniqueEx);
        eqProcessingConn.ReaderQueue.Enqueue(BuildRow(tenantId, key.Value, "fp-proc", 1, 4, fixedNow, fixedNow.AddDays(1), null, fixedNow));
        var procClaim = await MariaDbIdempotencyStore.TryAcquireCoreAsync(eqProcessingConn, null, tenantId, "orders", key, "fp-proc", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        procClaim.Status.Should().Be(ClaimResultStatus.InFlightConflict);

        // 5. STEAL stage parameters (min floor & scaled)
        await using var stealMinConn = new ScriptedMariaDbConnection();
        stealMinConn.NonQueryQueue.Enqueue(uniqueEx);
        stealMinConn.ReaderQueue.Enqueue(BuildRow(tenantId, key.Value, "fp-old", 3, 7, fixedNow.AddMinutes(-1), fixedNow.AddDays(1), fixedNow, fixedNow));
        stealMinConn.NonQueryQueue.Enqueue(1);
        var stealMin = await MariaDbIdempotencyStore.TryAcquireCoreAsync(stealMinConn, null, tenantId, "orders", key, "fp-steal-min", TimeSpan.Zero, TimeSpan.FromMilliseconds(20));
        stealMin.Status.Should().Be(ClaimResultStatus.AcquiredStale);
        stealMin.ConcurrencyVersion.Should().Be(8);
        var stCmdMin = stealMinConn.Captured[2];
        stCmdMin.Parameters["@TenantId"].Should().Be(tenantId);
        stCmdMin.Parameters["@Scope"].Should().Be("orders");
        stCmdMin.Parameters["@Key"].Should().Be("maria-full-acq");
        stCmdMin.Parameters["@ExpectedVersion"].Should().Be(7);
        stCmdMin.Parameters["@NewOwnerToken"].Should().Be(stealMin.OwnerToken!.Value);
        stCmdMin.Parameters["@Fingerprint"].Should().Be("fp-steal-min");
        stCmdMin.Parameters["@LeaseDurationMicroseconds"].Should().Be(1000L);
        stCmdMin.Parameters["@RetentionDurationSeconds"].Should().Be(1L);

        await using var stealScaledConn = new ScriptedMariaDbConnection();
        stealScaledConn.NonQueryQueue.Enqueue(uniqueEx);
        stealScaledConn.ReaderQueue.Enqueue(BuildRow(tenantId, key.Value, "fp-old", 1, 9, fixedNow.AddSeconds(-1), fixedNow.AddDays(1), null, fixedNow));
        stealScaledConn.NonQueryQueue.Enqueue(1);
        var stealScaled = await MariaDbIdempotencyStore.TryAcquireCoreAsync(stealScaledConn, null, tenantId, "orders", key, "fp-steal-sc", TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(95));
        stealScaled.Status.Should().Be(ClaimResultStatus.AcquiredStale);
        stealScaled.ConcurrencyVersion.Should().Be(10);
        stealScaledConn.Captured[2].Parameters["@LeaseDurationMicroseconds"].Should().Be(4_000_000L);
        stealScaledConn.Captured[2].Parameters["@RetentionDurationSeconds"].Should().Be(95L);
    }

    private static (string Name, object Value)[] BuildRow(
        Guid tenantId, string keyVal, string fp, byte status, int ver,
        DateTime leaseExp, DateTime retExp, DateTime? completedAt, DateTime serverNow) =>
    [
        ("Id", Guid.NewGuid()), ("TenantId", tenantId), ("Scope", "orders"), ("IdempotencyKey", keyVal),
        ("Fingerprint", fp), ("Status", status), ("OwnerToken", Guid.NewGuid()), ("ConcurrencyVersion", ver),
        ("ResponseStatusCode", 200), ("ResponseHeaders", "{\"X-Ok\":[\"1\"]}"), ("ResponseBody", new byte[] { 1 }),
        ("CreatedAtUtc", serverNow.AddMinutes(-2)), ("LeaseExpiresAtUtc", leaseExp),
        ("CompletedAtUtc", completedAt.HasValue ? (object)completedAt.Value : DBNull.Value),
        ("RetentionExpiresAtUtc", retExp), ("ServerUtcNow", serverNow)
    ];

    private sealed record MariaCapturedCmd(int CommandTimeout, DbTransaction? Transaction, Dictionary<string, object?> Parameters);

    private sealed class ScriptedMariaDbConnection : DbConnection
    {
        public ConnectionState SimulatedState { get; set; } = ConnectionState.Open;
        public Queue<object> NonQueryQueue { get; } = new();
        public Queue<object> ReaderQueue { get; } = new();
        public List<MariaCapturedCmd> Captured { get; } = [];
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "test";
        public override string DataSource => "localhost";
        public override string ServerVersion => "10.11";
        public override ConnectionState State => SimulatedState;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() => SimulatedState = ConnectionState.Closed;
        public override void Open() => SimulatedState = ConnectionState.Open;
        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => new MariaFakeTx(this, isolationLevel);
        protected override DbCommand CreateDbCommand() => new ScriptedMariaDbCommand(this);
    }

    private sealed class MariaFakeTx(DbConnection conn, System.Data.IsolationLevel iso) : DbTransaction
    {
        public override System.Data.IsolationLevel IsolationLevel => iso;
        protected override DbConnection DbConnection => conn;
        public override void Commit() { }
        public override void Rollback() { }
    }

    private sealed class ScriptedMariaDbCommand(ScriptedMariaDbConnection parent) : DbCommand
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
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new SimpleDbParameter();
        private void Record()
        {
            var d = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (SimpleDbParameter p in _params) d[p.ParameterName] = p.Value;
            parent.Captured.Add(new MariaCapturedCmd(CommandTimeout, DbTransaction, d));
        }
        public override int ExecuteNonQuery()
        {
            Record();
            var next = parent.NonQueryQueue.Dequeue();
            if (next is Exception ex) throw ex;
            return (int)next;
        }
        public override object? ExecuteScalar() => ExecuteNonQuery();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            Record();
            var next = parent.ReaderQueue.Dequeue();
            if (next is Exception ex) throw ex;
            return new CustomColumnsReader(((string, object)[])next);
        }
    }

    private sealed class CustomColumnsReader((string Name, object Value)[] cols) : DbDataReader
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
        public override Guid GetGuid(int ordinal) => (Guid)cols[ordinal].Value;
        public override string GetString(int ordinal) => (string)cols[ordinal].Value;
        public override byte GetByte(int ordinal) => (byte)cols[ordinal].Value;
        public override int GetInt32(int ordinal) => (int)cols[ordinal].Value;
        public override DateTime GetDateTime(int ordinal) => (DateTime)cols[ordinal].Value;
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

    private sealed class NonDbConnection(ConnectionState state) : IDbConnection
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

    private sealed class NonDbTransaction(IDbConnection conn) : IDbTransaction
    {
        public IDbConnection? Connection => conn;
        public System.Data.IsolationLevel IsolationLevel => System.Data.IsolationLevel.ReadCommitted;
        public void Commit() { }
        public void Dispose() { }
        public void Rollback() { }
    }

    private static MySqlException CreateMySqlException(MySqlErrorCode code, string message) =>
        (MySqlException)Activator.CreateInstance(
            typeof(MySqlException),
            BindingFlags.NonPublic | BindingFlags.Instance,
            null,
            [code, message],
            null)!;

    private sealed class FakeDbException(string message) : DbException(message);

    private sealed class ThrowingDbConnection(DbException ex) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "test";
        public override string DataSource => "localhost";
        public override string ServerVersion => "10.11";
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

    private sealed class DuplicateInsertDbConnection(DbException insertEx, bool includeServerUtcNowAt0, bool includeCompletedAtUtc, Guid tenantId, string keyValue, Guid owner, DateTimeOffset now) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "test";
        public override string DataSource => "localhost";
        public override string ServerVersion => "10.11";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new DuplicateInsertDbCommand(insertEx, includeServerUtcNowAt0, includeCompletedAtUtc, tenantId, keyValue, owner, now);
    }

    private sealed class DuplicateInsertDbCommand(DbException insertEx, bool includeServerUtcNowAt0, bool includeCompletedAtUtc, Guid tenantId, string keyValue, Guid owner, DateTimeOffset now) : DbCommand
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
            new SingleRowReader(includeServerUtcNowAt0, includeCompletedAtUtc, tenantId, keyValue, owner, now);
    }

    private sealed class SingleRowReader(bool includeServerUtcNowAt0, bool includeCompletedAtUtc, Guid tenantId, string keyValue, Guid owner, DateTimeOffset now) : DbDataReader
    {
        private readonly (string Name, object Value)[] _cols = BuildColumns(includeServerUtcNowAt0, includeCompletedAtUtc, tenantId, keyValue, owner, now);
        private static (string Name, object Value)[] BuildColumns(bool includeServerUtcNowAt0, bool includeCompletedAtUtc, Guid tenantId, string keyValue, Guid owner, DateTimeOffset now)
        {
            var list = new List<(string, object)>();
            if (includeServerUtcNowAt0) list.Add(("ServerUtcNow", now.UtcDateTime));
            list.AddRange([
                ("Id", Guid.NewGuid()), ("TenantId", tenantId), ("Scope", "orders"), ("IdempotencyKey", keyValue),
                ("Fingerprint", "fp-1"), ("Status", (byte)1), ("OwnerToken", owner), ("ConcurrencyVersion", 1),
                ("ResponseStatusCode", DBNull.Value), ("ResponseHeaders", DBNull.Value), ("ResponseBody", DBNull.Value),
                ("CreatedAtUtc", now.UtcDateTime), ("LeaseExpiresAtUtc", now.UtcDateTime.AddMinutes(1)),
                ("CompletedAtUtc", includeCompletedAtUtc ? (object)now.UtcDateTime : DBNull.Value),
                ("RetentionExpiresAtUtc", now.UtcDateTime.AddDays(1))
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
        public override Guid GetGuid(int ordinal) => (Guid)_cols[ordinal].Value;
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
        public override string Database => "test";
        public override string DataSource => "localhost";
        public override string ServerVersion => "10.11";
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
