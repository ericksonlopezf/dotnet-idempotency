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

namespace EricksonLopez.Idempotency.MySql.Tests;

public sealed class MySqlMutationKillTests
{
    private const string DummyConnectionString = "Server=0.0.0.0;Port=1;Database=test;Uid=root;Pwd=test;ConnectionTimeout=1;";

    [Fact]
    public void AddMySqlIdempotencyStore_ExistingRegistrations_UsesTryAddSingletonWithoutOverwriting()
    {
        var services = new ServiceCollection();
        var ds = new MySqlDataSource(DummyConnectionString);
        var sentinel = new MySqlIdempotencyStore(ds);
        services.AddSingleton(ds);
        services.AddSingleton<IIdempotencyStore>(sentinel);
        services.AddSingleton<ITransactionalIdempotencyStore>(sentinel);
        services.AddMySqlIdempotencyStore();

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IIdempotencyStore>().Should().BeSameAs(sentinel);
        provider.GetRequiredService<ITransactionalIdempotencyStore>().Should().BeSameAs(sentinel);

        var defaultStore = new MySqlIdempotencyStore(ds, (IdempotencyOptions?)null);
        defaultStore.Should().NotBeNull();
    }

    [Fact]
    public async Task MySqlIdempotencyStore_TransactionalParametersAndTimeouts_BindExactValues()
    {
        var recorder = new RecordingDbConnection();
        var ds = new MySqlDataSource(DummyConnectionString);
        var store = new MySqlIdempotencyStore(ds, new IdempotencyOptions { CommandTimeout = TimeSpan.FromSeconds(25) });

        var tenantId = Guid.NewGuid();
        var ownerToken = Guid.NewGuid();
        var key = new IdempotencyKey("mysql-kill-key");
        var headers = new Dictionary<string, string[]> { ["X-MySql"] = ["v"] };

        var okNonEmpty = await store.MarkCompletedAsync(
            tenantId, "orders", key, ownerToken, 2, 201, headers, new byte[] { 3, 4 },
            TimeSpan.FromMilliseconds(150), recorder, null);
        okNonEmpty.Should().BeTrue();
        recorder.LastCommandTimeout.Should().Be(25);
        recorder.LastParameters["@TenantId"].Should().Be(tenantId.ToString());
        recorder.LastParameters["@Scope"].Should().Be("orders");
        recorder.LastParameters["@Key"].Should().Be("mysql-kill-key");
        recorder.LastParameters["@OwnerToken"].Should().Be(ownerToken.ToString());
        recorder.LastParameters["@ConcurrencyVersion"].Should().Be(2);
        recorder.LastParameters["@StatusCode"].Should().Be(201);
        recorder.LastParameters["@Headers"].Should().Be("{\"X-MySql\":[\"v\"]}");
        ((byte[])recorder.LastParameters["@ResponseBody"]!).Should().Equal(3, 4);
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
        recorder.LastParameters["@TenantId"].Should().Be(tenantId.ToString());
        recorder.LastParameters["@Scope"].Should().Be("orders");
        recorder.LastParameters["@Key"].Should().Be("mysql-kill-key");
        recorder.LastParameters["@OwnerToken"].Should().Be(ownerToken.ToString());
        recorder.LastParameters["@ConcurrencyVersion"].Should().Be(4);

        var purged = await MySqlIdempotencyStore.CleanupExpiredRecordsCoreAsync(recorder, null, DateTimeOffset.UtcNow, 55, 19, CancellationToken.None);
        purged.Should().Be(1);
        recorder.LastCommandTimeout.Should().Be(19);
        recorder.LastParameters["@BatchSize"].Should().Be(55);
    }

    [Fact]
    public async Task MySqlIdempotencyStore_InvalidConnectionOrTransactionGuards_FailClosed()
    {
        var ds = new MySqlDataSource(DummyConnectionString);
        var store = new MySqlIdempotencyStore(ds);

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
    public async Task MySqlIdempotencyStore_RealMySqlExceptionsAndMissingServerUtcNow_HandleTransientAndUniqueErrors()
    {
        var ds = new MySqlDataSource(DummyConnectionString);
        var store = new MySqlIdempotencyStore(ds);

        var realDeadlockEx = CreateMySqlException(MySqlErrorCode.LockDeadlock, "Deadlock");
        var realTimeoutEx = CreateMySqlException(MySqlErrorCode.LockWaitTimeout, "Lock wait");
        var realUniqueEx = CreateMySqlException(MySqlErrorCode.DuplicateKeyEntry, "Duplicate entry");
        var nonDeadlockEx = CreateMySqlException(MySqlErrorCode.AccessDenied, "Access denied");

        MySqlIdempotencyStore.IsDeadlock(realDeadlockEx).Should().BeTrue();
        MySqlIdempotencyStore.IsDeadlock(realTimeoutEx).Should().BeTrue();
        MySqlIdempotencyStore.IsDeadlock(nonDeadlockEx).Should().BeFalse();

        // Trigger unique constraint via message-only ("Duplicate entry" without "1062") and real MySqlException(1062)
        var tenantId = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var key = new IdempotencyKey("mysql-uniq");
        var now = DateTimeOffset.UtcNow;

        await using var connMsgOnly = new DuplicateInsertDbConnection(new FakeMySqlDeadlockException(0, "Duplicate entry for key"), includeServerUtcNow: false, tenantId, key.Value, owner, now);
        var r1 = await MySqlIdempotencyStore.TryAcquireCoreAsync(connMsgOnly, null, tenantId, "orders", key, "fp-1", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        r1.Status.Should().Be(ClaimResultStatus.InFlightConflict);

        await using var connRealUnique = new DuplicateInsertDbConnection(realUniqueEx, includeServerUtcNow: true, tenantId, key.Value, owner, now);
        var r2 = await MySqlIdempotencyStore.TryAcquireCoreAsync(connRealUnique, null, tenantId, "orders", key, "fp-1", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        r2.Status.Should().Be(ClaimResultStatus.InFlightConflict);
    }

    [Fact]
    public async Task MySqlIdempotencyStore_TryAcquireStagesParametersOrdinalsAndBoundaries_EnforceContracts()
    {
        var ds = new MySqlDataSource(DummyConnectionString);
        var zeroTimeoutStore = new MySqlIdempotencyStore(ds, TimeSpan.Zero);
        var customTimeoutStore = new MySqlIdempotencyStore(ds, TimeSpan.FromSeconds(25));
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("mysql-full-acq");

        // 1. AcquiredNew + timeout floor (TimeSpan.Zero -> 1s) + min floor vs scaled lease/retention
        await using var openConn = new ScriptedMySqlDbConnection();
        await using var validTx = openConn.BeginTransaction();
        openConn.NonQueryQueue.Enqueue(1);
        var acqMin = await zeroTimeoutStore.TryAcquireAsync(
            tenantId, "orders", key, "fp-min", TimeSpan.Zero, TimeSpan.FromMilliseconds(50), openConn, validTx);
        acqMin.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        acqMin.OwnerToken.Should().NotBeNull().And.NotBe(Guid.Empty);
        var insMin = openConn.Captured[0];
        insMin.CommandTimeout.Should().Be(1);
        insMin.Transaction.Should().BeSameAs(validTx);
        Guid.Parse((string)insMin.Parameters["@Id"]!).Should().NotBe(Guid.Empty).And.NotBe(tenantId).And.NotBe(acqMin.OwnerToken!.Value);
        insMin.Parameters["@TenantId"].Should().Be(tenantId.ToString());
        insMin.Parameters["@Scope"].Should().Be("orders");
        insMin.Parameters["@Key"].Should().Be("mysql-full-acq");
        insMin.Parameters["@Fingerprint"].Should().Be("fp-min");
        insMin.Parameters["@OwnerToken"].Should().Be(acqMin.OwnerToken.Value.ToString());
        insMin.Parameters["@LeaseDurationMicroseconds"].Should().Be(1000L);
        insMin.Parameters["@RetentionDurationSeconds"].Should().Be(1L);

        openConn.Captured.Clear();
        openConn.NonQueryQueue.Enqueue(1);
        var acqScaled = await customTimeoutStore.TryAcquireAsync(
            tenantId, "orders", key, "fp-sc", TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(60), openConn, null);
        acqScaled.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        openConn.Captured[0].CommandTimeout.Should().Be(25);
        openConn.Captured[0].Parameters["@LeaseDurationMicroseconds"].Should().Be(3_000_000L);
        openConn.Captured[0].Parameters["@RetentionDurationSeconds"].Should().Be(60L);

        // 2. Stage-specific deadlock errors on INSERT, SELECT, and STEAL
        var deadlockEx = CreateMySqlException(MySqlErrorCode.LockDeadlock, "Deadlock");
        var uniqueEx = CreateMySqlException(MySqlErrorCode.DuplicateKeyEntry, "Duplicate entry");
        var fixedNow = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

        await using var errIns = new ScriptedMySqlDbConnection();
        errIns.NonQueryQueue.Enqueue(deadlockEx);
        var actErrIns = () => MySqlIdempotencyStore.TryAcquireCoreAsync(errIns, null, tenantId, "orders", key, "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        (await actErrIns.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("MySQL");

        await using var errSel = new ScriptedMySqlDbConnection();
        errSel.NonQueryQueue.Enqueue(uniqueEx);
        errSel.ReaderQueue.Enqueue(deadlockEx);
        var actErrSel = () => MySqlIdempotencyStore.TryAcquireCoreAsync(errSel, null, tenantId, "orders", key, "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        (await actErrSel.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("MySQL");

        await using var errSteal = new ScriptedMySqlDbConnection();
        errSteal.NonQueryQueue.Enqueue(uniqueEx);
        errSteal.ReaderQueue.Enqueue(BuildMySqlRow(tenantId, key.Value, "fp", 3, 2, fixedNow.AddMinutes(-5), fixedNow.AddMinutes(-5), fixedNow, retFirst: false));
        errSteal.NonQueryQueue.Enqueue(deadlockEx);
        var actErrSteal = () => MySqlIdempotencyStore.TryAcquireCoreAsync(errSteal, null, tenantId, "orders", key, "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        (await actErrSteal.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("MySQL");

        // 3. SELECT parameters, ordinal 0 for RetentionExpiresAtUtc & ServerUtcNow, missing/DBNull RetentionExpiresAtUtc, and exact == boundaries
        await using var eqCompleted = new ScriptedMySqlDbConnection();
        eqCompleted.NonQueryQueue.Enqueue(uniqueEx);
        eqCompleted.ReaderQueue.Enqueue(BuildMySqlRow(tenantId, key.Value, "fp-eq", 2, 4, fixedNow, fixedNow, fixedNow, retFirst: true));
        var replay = await MySqlIdempotencyStore.TryAcquireCoreAsync(eqCompleted, null, tenantId, "orders", key, "fp-eq", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        replay.Status.Should().Be(ClaimResultStatus.CompletedReplay);
        eqCompleted.Captured[1].Parameters["@TenantId"].Should().Be(tenantId.ToString());
        eqCompleted.Captured[1].Parameters["@Scope"].Should().Be("orders");
        eqCompleted.Captured[1].Parameters["@Key"].Should().Be("mysql-full-acq");

        // RetentionExpiresAtUtc at ordinal 0 with expired timestamp -> must NOT fallback to AddDays(1), so it steals!
        await using var retAt0Expired = new ScriptedMySqlDbConnection();
        retAt0Expired.NonQueryQueue.Enqueue(uniqueEx);
        retAt0Expired.ReaderQueue.Enqueue(BuildMySqlRow(tenantId, key.Value, "fp-exp", 2, 5, fixedNow.AddMinutes(-1), fixedNow.AddSeconds(-1), fixedNow, retFirst: true));
        retAt0Expired.NonQueryQueue.Enqueue(1);
        var stolenRet0 = await MySqlIdempotencyStore.TryAcquireCoreAsync(retAt0Expired, null, tenantId, "orders", key, "fp-new", TimeSpan.Zero, TimeSpan.FromMilliseconds(10));
        stolenRet0.Status.Should().Be(ClaimResultStatus.AcquiredStale);
        stolenRet0.ConcurrencyVersion.Should().Be(6);
        var stMin = retAt0Expired.Captured[2];
        stMin.Parameters["@TenantId"].Should().Be(tenantId.ToString());
        stMin.Parameters["@Scope"].Should().Be("orders");
        stMin.Parameters["@Key"].Should().Be("mysql-full-acq");
        stMin.Parameters["@ExpectedVersion"].Should().Be(5);
        stMin.Parameters["@NewOwnerToken"].Should().Be(stolenRet0.OwnerToken!.Value.ToString());
        stMin.Parameters["@Fingerprint"].Should().Be("fp-new");
        stMin.Parameters["@LeaseDurationMicroseconds"].Should().Be(1000L);
        stMin.Parameters["@RetentionDurationSeconds"].Should().Be(1L);

        // Missing RetentionExpiresAtUtc column (retOrd == -1) & DBNull RetentionExpiresAtUtc -> fallback to effectiveNow.AddDays(1) -> CompletedReplay
        await using var missingRet = new ScriptedMySqlDbConnection();
        missingRet.NonQueryQueue.Enqueue(uniqueEx);
        missingRet.ReaderQueue.Enqueue(new (string, object)[]
        {
            ("ServerUtcNow", new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcDateTime),
            ("Fingerprint", "fp-m"), ("Status", (byte)2), ("ConcurrencyVersion", 1),
            ("ResponseStatusCode", 200), ("ResponseHeaders", DBNull.Value), ("ResponseBody", DBNull.Value),
            ("LeaseExpiresAtUtc", new DateTime(2020, 1, 1, 0, 5, 0, DateTimeKind.Utc))
        });
        (await MySqlIdempotencyStore.TryAcquireCoreAsync(missingRet, null, tenantId, "orders", key, "fp-m", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60)))
            .Status.Should().Be(ClaimResultStatus.CompletedReplay);

        await using var nullRet = new ScriptedMySqlDbConnection();
        nullRet.NonQueryQueue.Enqueue(uniqueEx);
        nullRet.ReaderQueue.Enqueue(new (string, object)[]
        {
            ("RetentionExpiresAtUtc", DBNull.Value), ("ServerUtcNow", DBNull.Value),
            ("Fingerprint", "fp-n"), ("Status", (byte)2), ("ConcurrencyVersion", 1),
            ("ResponseStatusCode", 200), ("ResponseHeaders", DBNull.Value), ("ResponseBody", DBNull.Value),
            ("LeaseExpiresAtUtc", DateTime.UtcNow.AddMinutes(5))
        });
        (await MySqlIdempotencyStore.TryAcquireCoreAsync(nullRet, null, tenantId, "orders", key, "fp-n", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60)))
            .Status.Should().Be(ClaimResultStatus.CompletedReplay);

        // Processing exact boundary LeaseExpiresAtUtc == ServerUtcNow (at ordinal 0 with historical 2020 timestamp) -> InFlightConflict
        var hist2020 = new DateTimeOffset(2020, 6, 1, 0, 0, 0, TimeSpan.Zero);
        await using var eqProc = new ScriptedMySqlDbConnection();
        eqProc.NonQueryQueue.Enqueue(uniqueEx);
        eqProc.ReaderQueue.Enqueue(new (string, object)[]
        {
            ("ServerUtcNow", hist2020.UtcDateTime), ("Fingerprint", "fp-p"), ("Status", (byte)1), ("ConcurrencyVersion", 2),
            ("ResponseStatusCode", DBNull.Value), ("ResponseHeaders", DBNull.Value), ("ResponseBody", DBNull.Value),
            ("LeaseExpiresAtUtc", hist2020.UtcDateTime), ("RetentionExpiresAtUtc", hist2020.AddDays(1).UtcDateTime)
        });
        (await MySqlIdempotencyStore.TryAcquireCoreAsync(eqProc, null, tenantId, "orders", key, "fp-p", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60)))
            .Status.Should().Be(ClaimResultStatus.InFlightConflict);

        // Scaled STEAL parameters
        await using var stealScaled = new ScriptedMySqlDbConnection();
        stealScaled.NonQueryQueue.Enqueue(uniqueEx);
        stealScaled.ReaderQueue.Enqueue(BuildMySqlRow(tenantId, key.Value, "fp-old", 3, 9, fixedNow.AddMinutes(-1), fixedNow.AddDays(1), fixedNow, retFirst: false));
        stealScaled.NonQueryQueue.Enqueue(1);
        var stSc = await MySqlIdempotencyStore.TryAcquireCoreAsync(stealScaled, null, tenantId, "orders", key, "fp-sc2", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(88));
        stSc.Status.Should().Be(ClaimResultStatus.AcquiredStale);
        stealScaled.Captured[2].Parameters["@LeaseDurationMicroseconds"].Should().Be(5_000_000L);
        stealScaled.Captured[2].Parameters["@RetentionDurationSeconds"].Should().Be(88L);
    }

    private static (string Name, object Value)[] BuildMySqlRow(
        Guid tenantId, string keyVal, string fp, byte status, int ver,
        DateTimeOffset leaseExp, DateTimeOffset retExp, DateTimeOffset serverNow, bool retFirst)
    {
        var list = new List<(string, object)>();
        if (retFirst) list.Add(("RetentionExpiresAtUtc", retExp.UtcDateTime));
        list.AddRange([
            ("Id", Guid.NewGuid().ToString()), ("TenantId", tenantId.ToString()), ("Scope", "orders"), ("IdempotencyKey", keyVal),
            ("Fingerprint", fp), ("Status", status), ("OwnerToken", Guid.NewGuid().ToString()), ("ConcurrencyVersion", ver),
            ("ResponseStatusCode", 200), ("ResponseHeaders", "{\"X-Ok\":[\"1\"]}"), ("ResponseBody", new byte[] { 1 }),
            ("CreatedAtUtc", serverNow.AddMinutes(-2).UtcDateTime), ("LeaseExpiresAtUtc", leaseExp.UtcDateTime),
            ("CompletedAtUtc", serverNow.UtcDateTime), ("ServerUtcNow", serverNow.UtcDateTime)
        ]);
        if (!retFirst) list.Add(("RetentionExpiresAtUtc", retExp.UtcDateTime));
        return list.ToArray();
    }

    private sealed record MySqlCapturedCmd(int CommandTimeout, DbTransaction? Transaction, Dictionary<string, object?> Parameters);

    private sealed class ScriptedMySqlDbConnection : DbConnection
    {
        public Queue<object> NonQueryQueue { get; } = new();
        public Queue<object> ReaderQueue { get; } = new();
        public List<MySqlCapturedCmd> Captured { get; } = [];
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "test";
        public override string DataSource => "localhost";
        public override string ServerVersion => "8.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => new FakeDbTransaction(this, isolationLevel);
        protected override DbCommand CreateDbCommand() => new ScriptedMySqlDbCommand(this);
    }

    private sealed class ScriptedMySqlDbCommand(ScriptedMySqlDbConnection parent) : DbCommand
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
            parent.Captured.Add(new MySqlCapturedCmd(CommandTimeout, DbTransaction, d));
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
            return new CustomMySqlReader(((string, object)[])next);
        }
    }

    private sealed class CustomMySqlReader((string Name, object Value)[] cols) : DbDataReader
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

    private static MySqlException CreateMySqlException(MySqlErrorCode code, string message) =>
        (MySqlException)Activator.CreateInstance(
            typeof(MySqlException),
            BindingFlags.NonPublic | BindingFlags.Instance,
            null,
            [code, message],
            null)!;

    [Fact]
    public async Task MySqlIdempotencyStore_DeadlockExceptions_WrapAsIdempotencyTransientException()
    {
        var throwing = new ThrowingDbConnection(new FakeMySqlDeadlockException(1213, "Deadlock found"));
        var ds = new MySqlDataSource(DummyConnectionString);
        var store = new MySqlIdempotencyStore(ds);

        var actCompleted = () => store.MarkCompletedAsync(
            Guid.NewGuid(), "orders", new IdempotencyKey("k1"), Guid.NewGuid(), 1,
            200, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty, TimeSpan.FromMinutes(1),
            throwing, null);
        (await actCompleted.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().NotBeNullOrWhiteSpace();

        var actFailed = () => store.MarkFailedAsync(Guid.NewGuid(), "orders", new IdempotencyKey("k1"), Guid.NewGuid(), 1, throwing, null);
        (await actFailed.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().NotBeNullOrWhiteSpace();

        var actCleanup = () => MySqlIdempotencyStore.CleanupExpiredRecordsCoreAsync(throwing, null, DateTimeOffset.UtcNow, 10);
        (await actCleanup.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().NotBeNullOrWhiteSpace();

        MySqlIdempotencyStore.IsDeadlock(new FakeMySqlDeadlockException(1205, "lock wait")).Should().BeTrue();
        MySqlIdempotencyStore.IsDeadlock(new FakeMySqlDeadlockException(9999, "1213 error")).Should().BeTrue();
        MySqlIdempotencyStore.IsDeadlock(new FakeMySqlDeadlockException(9999, "deadlock found")).Should().BeTrue();
        MySqlIdempotencyStore.IsDeadlock(new FakeMySqlDeadlockException(9999, "syntax error")).Should().BeFalse();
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

    private sealed class FakeMySqlDeadlockException(int errorCode, string message) : DbException(message, errorCode);

    private sealed class RecordingDbConnection : DbConnection
    {
        public Transaction? ObservedTransactionCurrentInsideOpen { get; private set; } = new CommittableTransaction();
        public int LastCommandTimeout { get; set; }
        public Dictionary<string, object?> LastParameters { get; } = new(StringComparer.Ordinal);

        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "test";
        public override string DataSource => "localhost";
        public override string ServerVersion => "8.0";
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

    private sealed class DuplicateInsertDbConnection(DbException insertEx, bool includeServerUtcNow, Guid tenantId, string keyValue, Guid owner, DateTimeOffset now) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "test";
        public override string DataSource => "localhost";
        public override string ServerVersion => "8.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => new FakeDbTransaction(this, isolationLevel);
        protected override DbCommand CreateDbCommand() => new DuplicateInsertDbCommand(insertEx, includeServerUtcNow, tenantId, keyValue, owner, now);
    }

    private sealed class DuplicateInsertDbCommand(DbException insertEx, bool includeServerUtcNow, Guid tenantId, string keyValue, Guid owner, DateTimeOffset now) : DbCommand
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
            new SingleRowReader(includeServerUtcNow, tenantId, keyValue, owner, now);
    }

    private sealed class SingleRowReader(bool includeServerUtcNow, Guid tenantId, string keyValue, Guid owner, DateTimeOffset now) : DbDataReader
    {
        private readonly (string Name, object Value)[] _cols = includeServerUtcNow
            ? [
                ("Id", Guid.NewGuid().ToString()), ("TenantId", tenantId.ToString()), ("Scope", "orders"), ("IdempotencyKey", keyValue),
                ("Fingerprint", "fp-1"), ("Status", (byte)1), ("OwnerToken", owner.ToString()), ("ConcurrencyVersion", 1),
                ("ResponseStatusCode", DBNull.Value), ("ResponseHeaders", DBNull.Value), ("ResponseBody", DBNull.Value),
                ("CreatedAtUtc", now.UtcDateTime), ("LeaseExpiresAtUtc", now.UtcDateTime.AddMinutes(1)), ("CompletedAtUtc", DBNull.Value),
                ("RetentionExpiresAtUtc", now.UtcDateTime.AddDays(1)), ("ServerUtcNow", now.UtcDateTime)
              ]
            : [
                ("Id", Guid.NewGuid().ToString()), ("TenantId", tenantId.ToString()), ("Scope", "orders"), ("IdempotencyKey", keyValue),
                ("Fingerprint", "fp-1"), ("Status", (byte)1), ("OwnerToken", owner.ToString()), ("ConcurrencyVersion", 1),
                ("ResponseStatusCode", DBNull.Value), ("ResponseHeaders", DBNull.Value), ("ResponseBody", DBNull.Value),
                ("CreatedAtUtc", now.UtcDateTime), ("LeaseExpiresAtUtc", now.UtcDateTime.AddMinutes(1)), ("CompletedAtUtc", DBNull.Value),
                ("RetentionExpiresAtUtc", now.UtcDateTime.AddDays(1))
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
        public override Guid GetGuid(int ordinal) => Guid.Parse((string)_cols[ordinal].Value);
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

    private sealed class ThrowingDbConnection(DbException exceptionToThrow) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "test";
        public override string DataSource => "localhost";
        public override string ServerVersion => "8.0";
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
