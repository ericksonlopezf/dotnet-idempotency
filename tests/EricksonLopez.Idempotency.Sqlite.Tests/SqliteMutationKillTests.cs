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
