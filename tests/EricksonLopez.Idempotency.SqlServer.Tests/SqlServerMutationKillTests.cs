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
    public async Task SqlServerIdempotencyStore_TryAcquireStagesParametersOrdinalsAndRealSqlExceptions_EnforceContracts()
    {
        var zeroTimeoutStore = new SqlServerIdempotencyStore(DummyConnectionString, TimeSpan.Zero);
        var customTimeoutStore = new SqlServerIdempotencyStore(DummyConnectionString, TimeSpan.FromSeconds(25));
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("sql-full-acq");
        var fixedNow = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

        // 1. AcquiredNew + timeout floor + min floor vs scaled leaseSeconds/leaseSubMs/retentionSeconds
        await using var openConn = new ScriptedSqlDbConnection();
        await using var validTx = openConn.BeginTransaction();
        openConn.NonQueryQueue.Enqueue(1);
        var acqMin = await zeroTimeoutStore.TryAcquireAsync(
            tenantId, "orders", key, "fp-min", TimeSpan.Zero, TimeSpan.FromMilliseconds(20), openConn, validTx);
        acqMin.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        acqMin.OwnerToken.Should().NotBeNull().And.NotBe(Guid.Empty);
        var insMin = openConn.Captured[0];
        insMin.CommandTimeout.Should().Be(1);
        insMin.Transaction.Should().BeSameAs(validTx);
        ((Guid)insMin.Parameters["@Id"]!).Should().NotBe(Guid.Empty).And.NotBe(tenantId).And.NotBe(acqMin.OwnerToken!.Value);
        insMin.Parameters["@TenantId"].Should().Be(tenantId);
        insMin.Parameters["@Scope"].Should().Be("orders");
        insMin.Parameters["@Key"].Should().Be("sql-full-acq");
        insMin.Parameters["@Fingerprint"].Should().Be("fp-min");
        insMin.Parameters["@OwnerToken"].Should().Be(acqMin.OwnerToken.Value);
        insMin.Parameters["@LeaseDurationSeconds"].Should().Be(0);
        insMin.Parameters["@LeaseDurationSubMs"].Should().Be(1);
        insMin.Parameters["@RetentionDurationSeconds"].Should().Be(1);

        openConn.Captured.Clear();
        openConn.NonQueryQueue.Enqueue(1);
        await customTimeoutStore.TryAcquireAsync(
            tenantId, "orders", key, "fp-sc", TimeSpan.FromMilliseconds(3456), TimeSpan.FromSeconds(75), openConn, null);
        openConn.Captured[0].CommandTimeout.Should().Be(25);
        openConn.Captured[0].Parameters["@LeaseDurationSeconds"].Should().Be(3);
        openConn.Captured[0].Parameters["@LeaseDurationSubMs"].Should().Be(456);
        openConn.Captured[0].Parameters["@RetentionDurationSeconds"].Should().Be(75);

        // 2. Real SqlException (1205, 1222, 3960, 2627, 2601, 547) with neutral message so sqlEx.Number branch is directly verified
        var sql1205 = CreateSqlException(1205, "err");
        var sql1222 = CreateSqlException(1222, "err");
        var sql3960 = CreateSqlException(3960, "err");
        var sql2627 = CreateSqlException(2627, "err");
        var sql2601 = CreateSqlException(2601, "err");
        var sql547 = CreateSqlException(547, "err");

        SqlServerIdempotencyStore.IsDeadlock(sql1205).Should().BeTrue();
        SqlServerIdempotencyStore.IsDeadlock(sql1222).Should().BeTrue();
        SqlServerIdempotencyStore.IsDeadlock(sql3960).Should().BeTrue();
        SqlServerIdempotencyStore.IsDeadlock(sql547).Should().BeFalse();

        await using var errIns = new ScriptedSqlDbConnection();
        errIns.NonQueryQueue.Enqueue(sql1205);
        var actErrIns = () => SqlServerIdempotencyStore.TryAcquireCoreAsync(errIns, null, tenantId, "orders", key, "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        (await actErrIns.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("acquire in SQL Server");

        await using var errFk = new ScriptedSqlDbConnection();
        errFk.NonQueryQueue.Enqueue(sql547);
        var actFk = () => SqlServerIdempotencyStore.TryAcquireCoreAsync(errFk, null, tenantId, "orders", key, "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        await actFk.Should().ThrowAsync<Microsoft.Data.SqlClient.SqlException>();

        await using var errSel = new ScriptedSqlDbConnection();
        errSel.NonQueryQueue.Enqueue(sql2627);
        errSel.ReaderQueue.Enqueue(sql1222);
        var actErrSel = () => SqlServerIdempotencyStore.TryAcquireCoreAsync(errSel, null, tenantId, "orders", key, "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        (await actErrSel.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("acquire in SQL Server");

        await using var errSteal = new ScriptedSqlDbConnection();
        errSteal.NonQueryQueue.Enqueue(sql2601);
        errSteal.ReaderQueue.Enqueue(BuildSqlRow("fp", 3, 2, fixedNow.AddMinutes(-5), fixedNow.AddMinutes(-5), fixedNow, retFirst: false));
        errSteal.NonQueryQueue.Enqueue(sql3960);
        var actErrSteal = () => SqlServerIdempotencyStore.TryAcquireCoreAsync(errSteal, null, tenantId, "orders", key, "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        (await actErrSteal.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("lease steal in SQL Server");

        // 3. SELECT parameters, ordinal 0 for RetentionExpiresAtUtc & ServerUtcNow, missing/DBNull RetentionExpiresAtUtc, and exact == boundaries
        await using var eqComp = new ScriptedSqlDbConnection();
        eqComp.NonQueryQueue.Enqueue(0);
        eqComp.ReaderQueue.Enqueue(BuildSqlRow("fp-eq", 2, 4, fixedNow, fixedNow, fixedNow, retFirst: true));
        var replay = await SqlServerIdempotencyStore.TryAcquireCoreAsync(eqComp, null, tenantId, "orders", key, "fp-eq", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        replay.Status.Should().Be(ClaimResultStatus.CompletedReplay);
        eqComp.Captured[1].Parameters["@TenantId"].Should().Be(tenantId);
        eqComp.Captured[1].Parameters["@Scope"].Should().Be("orders");
        eqComp.Captured[1].Parameters["@Key"].Should().Be("sql-full-acq");

        // RetentionExpiresAtUtc at ordinal 0 with expired value -> steals!
        await using var ret0Exp = new ScriptedSqlDbConnection();
        ret0Exp.NonQueryQueue.Enqueue(0);
        ret0Exp.ReaderQueue.Enqueue(BuildSqlRow("fp-old", 2, 7, fixedNow.AddMinutes(-1), fixedNow.AddSeconds(-1), fixedNow, retFirst: true));
        ret0Exp.NonQueryQueue.Enqueue(1);
        var st = await SqlServerIdempotencyStore.TryAcquireCoreAsync(ret0Exp, null, tenantId, "orders", key, "fp-new", TimeSpan.FromMilliseconds(2500), TimeSpan.FromSeconds(85));
        st.Status.Should().Be(ClaimResultStatus.AcquiredStale);
        st.ConcurrencyVersion.Should().Be(8);
        var stCmd = ret0Exp.Captured[2];
        stCmd.Parameters["@TenantId"].Should().Be(tenantId);
        stCmd.Parameters["@Scope"].Should().Be("orders");
        stCmd.Parameters["@Key"].Should().Be("sql-full-acq");
        stCmd.Parameters["@ExpectedVersion"].Should().Be(7);
        stCmd.Parameters["@NewOwnerToken"].Should().Be(st.OwnerToken!.Value);
        stCmd.Parameters["@Fingerprint"].Should().Be("fp-new");
        stCmd.Parameters["@LeaseDurationSeconds"].Should().Be(2);
        stCmd.Parameters["@LeaseDurationSubMs"].Should().Be(500);
        stCmd.Parameters["@RetentionDurationSeconds"].Should().Be(85);

        // Missing & DBNull RetentionExpiresAtUtc + ServerUtcNow at ordinal 0 + exact LeaseExpiresAtUtc == effectiveNow boundary
        var hist2020 = new DateTimeOffset(2020, 6, 1, 0, 0, 0, TimeSpan.Zero);
        await using var missingRet = new ScriptedSqlDbConnection();
        missingRet.NonQueryQueue.Enqueue(0);
        missingRet.ReaderQueue.Enqueue(new (string, object)[]
        {
            ("ServerUtcNow", hist2020), ("Fingerprint", "fp-m"), ("Status", (byte)2), ("ConcurrencyVersion", 1),
            ("ResponseStatusCode", 200), ("ResponseHeaders", DBNull.Value), ("ResponseBody", DBNull.Value),
            ("LeaseExpiresAtUtc", hist2020.AddMinutes(5))
        });
        (await SqlServerIdempotencyStore.TryAcquireCoreAsync(missingRet, null, tenantId, "orders", key, "fp-m", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60)))
            .Status.Should().Be(ClaimResultStatus.CompletedReplay);

        await using var nullRet = new ScriptedSqlDbConnection();
        nullRet.NonQueryQueue.Enqueue(0);
        nullRet.ReaderQueue.Enqueue(new (string, object)[]
        {
            ("RetentionExpiresAtUtc", DBNull.Value), ("ServerUtcNow", hist2020), ("Fingerprint", "fp-n"), ("Status", (byte)1), ("ConcurrencyVersion", 1),
            ("ResponseStatusCode", DBNull.Value), ("ResponseHeaders", DBNull.Value), ("ResponseBody", DBNull.Value),
            ("LeaseExpiresAtUtc", hist2020)
        });
        (await SqlServerIdempotencyStore.TryAcquireCoreAsync(nullRet, null, tenantId, "orders", key, "fp-n", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60)))
            .Status.Should().Be(ClaimResultStatus.InFlightConflict);
    }

    private static Microsoft.Data.SqlClient.SqlException CreateSqlException(int number, string message)
    {
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static;
        var sqlErrorType = typeof(Microsoft.Data.SqlClient.SqlError);
        object? sqlError = null;
        foreach (var ctor in sqlErrorType.GetConstructors(flags))
        {
            var ps = ctor.GetParameters();
            if (ps.Length >= 7 && ps[0].ParameterType == typeof(int))
            {
                var args = new object?[ps.Length];
                args[0] = number;
                args[1] = (byte)1;
                args[2] = (byte)16;
                args[3] = "srv";
                args[4] = message;
                args[5] = "proc";
                args[6] = 1;
                for (var i = 7; i < ps.Length; i++)
                {
                    args[i] = ps[i].ParameterType == typeof(uint) ? 0u : null;
                }
                sqlError = ctor.Invoke(args);
                break;
            }
        }
        var colType = typeof(Microsoft.Data.SqlClient.SqlErrorCollection);
        var col = colType.GetConstructors(flags)[0].Invoke(null);
        colType.GetMethod("Add", flags)!.Invoke(col, [sqlError]);
        var createMethod = typeof(Microsoft.Data.SqlClient.SqlException).GetMethod(
            "CreateException",
            flags,
            null,
            [colType, typeof(string)],
            null)!;
        return (Microsoft.Data.SqlClient.SqlException)createMethod.Invoke(null, [col, "16.0.0"])!;
    }

    private static (string Name, object Value)[] BuildSqlRow(
        string fp, byte status, int ver, DateTimeOffset leaseExp, DateTimeOffset retExp, DateTimeOffset serverNow, bool retFirst)
    {
        var list = new List<(string, object)>();
        if (retFirst) list.Add(("RetentionExpiresAtUtc", retExp));
        list.AddRange([
            ("Fingerprint", fp), ("Status", status), ("ConcurrencyVersion", ver),
            ("ResponseStatusCode", 200), ("ResponseHeaders", "{\"X-Ok\":[\"1\"]}"), ("ResponseBody", new byte[] { 1 }),
            ("LeaseExpiresAtUtc", leaseExp), ("ServerUtcNow", serverNow)
        ]);
        if (!retFirst) list.Add(("RetentionExpiresAtUtc", retExp));
        return list.ToArray();
    }

    private sealed record SqlCapturedCmd(int CommandTimeout, DbTransaction? Transaction, Dictionary<string, object?> Parameters);

    private sealed class ScriptedSqlDbConnection : DbConnection
    {
        public Queue<object> NonQueryQueue { get; } = new();
        public Queue<object> ReaderQueue { get; } = new();
        public List<SqlCapturedCmd> Captured { get; } = [];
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
        protected override DbCommand CreateDbCommand() => new ScriptedSqlDbCommand(this);
    }

    private sealed class ScriptedSqlDbCommand(ScriptedSqlDbConnection parent) : DbCommand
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
            parent.Captured.Add(new SqlCapturedCmd(CommandTimeout, DbTransaction, d));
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
            return new CustomSqlReader(((string, object)[])next);
        }
    }

    private sealed class CustomSqlReader((string Name, object Value)[] cols) : DbDataReader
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
