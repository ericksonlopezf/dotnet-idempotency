// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EricksonLopez.Idempotency.IntegrationTests;

/// <summary>
/// Real database ACID transactional, concurrency burst, and zombie worker fencing integration tests
/// executed against a live SQLite engine (FND-E2E-001, RULE-05).
/// </summary>
public sealed class RealSqliteTransactionalIntegrationTests
{
    [Fact]
    public async Task SharedTransaction_WhenZombieLosesLeaseBeforeCommit_RollsBackBusinessMutationAtomically()
    {
        var cs = $"Data Source=file:int_sqlite_tx_{Guid.NewGuid():N}?mode=memory&cache=shared";
        await using var master = new SqliteConnection(cs);
        await master.OpenAsync();
        await InitializeSchemaAsync(master);

        var store = new SqliteIdempotencyStore(cs);
        var options = new IdempotencyOptions { DefaultLeaseDuration = TimeSpan.FromMilliseconds(30) };
        var engine = new IdempotencyEngine(
            store,
            new DefaultIdempotencyPolicy(options),
            new SystemTextJsonIdempotencySerializer(),
            new AsyncLocalIdempotencyContextAccessor(),
            NullLogger<IdempotencyEngine>.Instance);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("tx-zombie-fence");
        var fp = "fp-payment-100";

        using var worker1EnteredGate = new ManualResetEventSlim(false);
        using var worker2CompletedGate = new ManualResetEventSlim(false);

        var worker1Task = Task.Run(async () =>
        {
            await engine.ExecutePipelineAsync(
                tenantId,
                "ledger",
                key,
                fp,
                TimeSpan.FromMilliseconds(30),
                TimeSpan.FromHours(1),
                async ctx =>
                {
                    // Simulate GC pause / slow external call BEFORE opening the single-writer SQLite commit transaction
                    worker1EnteredGate.Set();
                    worker2CompletedGate.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();

                    var txCtx = await SqliteTxContext.BeginAsync(cs);
                    using (var insertLedger = txCtx.SqliteConnection.CreateCommand())
                    {
                        insertLedger.Transaction = txCtx.SqliteTransaction;
                        insertLedger.CommandText = "INSERT INTO business_ledger (entry_id, amount) VALUES ('worker-1-zombie', 100);";
                        await insertLedger.ExecuteNonQueryAsync();
                    }

                    return new ExecutionResponse(201, null, "w1"u8.ToArray())
                    {
                        TransactionContext = txCtx
                    };
                });
        });

        worker1EnteredGate.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
        await Task.Delay(60); // Exceed worker 1's 30ms lease

        // Worker 2 steals expired lease, writes business row + idempotency completion in one shared ACID transaction
        var worker2Result = await engine.ExecutePipelineAsync(
            tenantId,
            "ledger",
            key,
            fp,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(1),
            async _ =>
            {
                var txCtx = await SqliteTxContext.BeginAsync(cs);
                using (var insertLedger = txCtx.SqliteConnection.CreateCommand())
                {
                    insertLedger.Transaction = txCtx.SqliteTransaction;
                    insertLedger.CommandText = "INSERT INTO business_ledger (entry_id, amount) VALUES ('worker-2-winner', 100);";
                    await insertLedger.ExecuteNonQueryAsync();
                }

                return new ExecutionResponse(201, null, "w2"u8.ToArray())
                {
                    TransactionContext = txCtx
                };
            });

        worker2Result.Outcome.Should().Be(IdempotencyPipelineOutcome.Executed);
        worker2CompletedGate.Set();

        await Assert.ThrowsAsync<IdempotencyLeaseExpiredException>(() => worker1Task);

        // Verify in real SQLite that ONLY worker-2-winner committed to business_ledger!
        using var countCmd = master.CreateCommand();
        countCmd.CommandText = "SELECT COUNT(*), MIN(entry_id) FROM business_ledger;";
        using var reader = await countCmd.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetInt32(0).Should().Be(1, "Zombie worker's shared SQL transaction MUST be rolled back when fencing check fails");
        reader.GetString(1).Should().Be("worker-2-winner");
    }

    [Fact]
    public async Task ConcurrentLeaseSteal_With32ParallelContendersOnRealSqlite_ExactlyOneWinsAcquiredStaleWithVersion2()
    {
        var cs = $"Data Source=file:int_sqlite_steal_{Guid.NewGuid():N}?mode=memory&cache=shared";
        await using var master = new SqliteConnection(cs);
        await master.OpenAsync();
        await InitializeSchemaAsync(master);

        var store = new SqliteIdempotencyStore(cs);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("steal-race-32");
        var fp = "fp-steal-32";

        var initial = await store.TryAcquireAsync(tenantId, "orders", key, fp, TimeSpan.FromMilliseconds(15), TimeSpan.FromHours(1));
        initial.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        await Task.Delay(40);

        var claims = new ConcurrentBag<IdempotencyClaimResult>();
        using var barrier = new Barrier(32);

        var tasks = Enumerable.Range(0, 32).Select(_ => Task.Run(async () =>
        {
            barrier.SignalAndWait();
            var claim = await store.TryAcquireAsync(tenantId, "orders", key, fp, TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));
            claims.Add(claim);
        }));

        await Task.WhenAll(tasks);

        claims.Count(c => c.Status == ClaimResultStatus.AcquiredStale).Should().Be(1);
        claims.Single(c => c.Status == ClaimResultStatus.AcquiredStale).ConcurrencyVersion.Should().Be(2);
        claims.Count(c => c.Status == ClaimResultStatus.InFlightConflict).Should().Be(31);
    }

    private static async Task InitializeSchemaAsync(SqliteConnection master)
    {
        using var cmd = master.CreateCommand();
        cmd.CommandText = SqliteScripts.EnableWalPragmaScript + "\n" + SqliteScripts.CreateTableScript + """
            CREATE TABLE IF NOT EXISTS business_ledger (
                entry_id TEXT PRIMARY KEY,
                amount INTEGER NOT NULL
            );
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class SqliteTxContext : ITransactionContext
    {
        public SqliteConnection SqliteConnection { get; }
        public SqliteTransaction SqliteTransaction { get; }
        public System.Data.IDbConnection Connection => SqliteConnection;
        public System.Data.IDbTransaction Transaction => SqliteTransaction;

        private SqliteTxContext(SqliteConnection conn, SqliteTransaction tx)
        {
            SqliteConnection = conn;
            SqliteTransaction = tx;
        }

        public static async Task<SqliteTxContext> BeginAsync(string cs)
        {
            var conn = new SqliteConnection(cs);
            await conn.OpenAsync();
            using (var pragma = conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA busy_timeout = 5000;";
                await pragma.ExecuteNonQueryAsync();
            }
            var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
            return new SqliteTxContext(conn, tx);
        }

        public async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            await SqliteTransaction.CommitAsync(cancellationToken);
            await SqliteTransaction.DisposeAsync();
            await SqliteConnection.DisposeAsync();
        }

        public async Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            await SqliteTransaction.RollbackAsync(cancellationToken);
            await SqliteTransaction.DisposeAsync();
            await SqliteConnection.DisposeAsync();
        }
    }
}

file static class SqliteScriptTestExtensions
{
    public static string EnableWalPragmaScriptIfPresent() => "PRAGMA journal_mode = WAL; PRAGMA busy_timeout = 5000;";
}
