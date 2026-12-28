// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace EricksonLopez.Idempotency.Auditing.Reproductions.Failures;

/// <summary>
/// Chaos and failure-window reproduction harness validating lease-loss rollback, primary store outage fallback,
/// and two-phase post-execution cancellation resilience.
/// </summary>
public static class FailureAndChaosReproductionHarness
{
    public static async Task RunAllAsync()
    {
        await VerifyZombieWorkerLeaseLossRejectsAndRollsBackAsync().ConfigureAwait(false);
        await VerifyPrimaryOutageServesVerifiedFallbackReplayOnlyOnMatchingFingerprintAsync().ConfigureAwait(false);
        await VerifyPostExecutionCancellationStillPersistsCompletionAsync().ConfigureAwait(false);
    }

    private static async Task VerifyZombieWorkerLeaseLossRejectsAndRollsBackAsync()
    {
        var cs = $"Data Source=file:chaos_zombie_{Guid.NewGuid():N}?mode=memory&cache=shared";
        await using var master = new Microsoft.Data.Sqlite.SqliteConnection(cs);
        await master.OpenAsync().ConfigureAwait(false);
        await using (var setup = master.CreateCommand())
        {
            setup.CommandText = EricksonLopez.Idempotency.Sqlite.SqliteScripts.CreateTableScript;
            await setup.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        var store = new EricksonLopez.Idempotency.Sqlite.SqliteIdempotencyStore(cs);
        var policy = new DefaultIdempotencyPolicy(new IdempotencyOptions());
        var serializer = new SystemTextJsonIdempotencySerializer();
        var accessor = new AsyncLocalIdempotencyContextAccessor();
        var engine = new IdempotencyEngine(store, policy, serializer, accessor, NullLogger<IdempotencyEngine>.Instance);

        var tenant = Guid.NewGuid();
        var key = new IdempotencyKey("chaos-zombie-key");
        await using var txConn = new Microsoft.Data.Sqlite.SqliteConnection(cs);
        await txConn.OpenAsync().ConfigureAwait(false);
        Microsoft.Data.Sqlite.SqliteTransaction? tx = null;
        RecordingTransactionContext? txContext = null;

        try
        {
            Func<Task> act = () => engine.ExecutePipelineAsync(
                tenant,
                "settlements",
                key,
                "fp-settle",
                TimeSpan.FromMilliseconds(40),
                TimeSpan.FromHours(1),
                async _ =>
                {
                    await Task.Delay(90).ConfigureAwait(false);
                    var stolen = await store.TryAcquireAsync(tenant, "settlements", key, "fp-settle", TimeSpan.FromSeconds(30), TimeSpan.FromHours(1)).ConfigureAwait(false);
                    stolen.Status.Should().Be(ClaimResultStatus.AcquiredStale);
                    await store.MarkCompletedAsync(
                        tenant,
                        "settlements",
                        key,
                        stolen.OwnerToken!.Value,
                        stolen.ConcurrencyVersion!.Value,
                        200,
                        new Dictionary<string, string[]>(),
                        new byte[] { 0x99 },
                        TimeSpan.FromHours(1)).ConfigureAwait(false);

                    // Begin Worker 1's domain commit transaction right after the simulated pause so SQLite single-writer lock is free during Worker 2's steal
                    tx = (Microsoft.Data.Sqlite.SqliteTransaction)await txConn.BeginTransactionAsync().ConfigureAwait(false);
                    txContext = new RecordingTransactionContext(txConn, tx);

                    return new ExecutionResponse
                    {
                        StatusCode = 200,
                        Body = new byte[] { 0x01 },
                        TransactionContext = txContext
                    };
                });

            await act.Should().ThrowAsync<IdempotencyLeaseExpiredException>().ConfigureAwait(false);
            txContext.Should().NotBeNull();
            txContext!.RolledBack.Should().BeTrue();
            txContext.Committed.Should().BeFalse();
        }
        finally
        {
            if (tx is not null)
            {
                await tx.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task VerifyPrimaryOutageServesVerifiedFallbackReplayOnlyOnMatchingFingerprintAsync()
    {
        var toggleStore = new ToggleOutageStore(new InMemoryIdempotencyStore());
        var fallback = new MemoryFallbackCache();
        var policy = new DefaultIdempotencyPolicy(new IdempotencyOptions());
        var serializer = new SystemTextJsonIdempotencySerializer();
        var accessor = new AsyncLocalIdempotencyContextAccessor();
        var engine = new IdempotencyEngine(toggleStore, policy, serializer, accessor, NullLogger<IdempotencyEngine>.Instance, fallback);

        var tenant = Guid.NewGuid();
        var key = new IdempotencyKey("chaos-outage-key");

        var first = await engine.ExecutePipelineAsync(
            tenant,
            "orders",
            key,
            "fp-valid",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(1),
            _ => Task.FromResult(new ExecutionResponse { StatusCode = 201, Body = new byte[] { 0x42 } })).ConfigureAwait(false);
        first.Outcome.Should().Be(IdempotencyPipelineOutcome.Executed);

        // Trip primary store outage
        toggleStore.IsDown = true;

        var replay = await engine.ExecutePipelineAsync(
            tenant,
            "orders",
            key,
            "fp-valid",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(1),
            _ => throw new InvalidOperationException("Must not execute on fallback replay")).ConfigureAwait(false);
        replay.Outcome.Should().Be(IdempotencyPipelineOutcome.Replayed);
        replay.StatusCode.Should().Be(201);

        var tampered = await engine.ExecutePipelineAsync(
            tenant,
            "orders",
            key,
            "fp-tampered",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(1),
            _ => throw new InvalidOperationException("Must not execute on tampered fallback")).ConfigureAwait(false);
        tampered.Outcome.Should().Be(IdempotencyPipelineOutcome.FingerprintMismatch);
    }

    private static async Task VerifyPostExecutionCancellationStillPersistsCompletionAsync()
    {
        var store = new InMemoryIdempotencyStore();
        var policy = new DefaultIdempotencyPolicy(new IdempotencyOptions());
        var serializer = new SystemTextJsonIdempotencySerializer();
        var accessor = new AsyncLocalIdempotencyContextAccessor();
        var engine = new IdempotencyEngine(store, policy, serializer, accessor, NullLogger<IdempotencyEngine>.Instance);

        using var cts = new CancellationTokenSource();
        var tenant = Guid.NewGuid();
        var key = new IdempotencyKey("chaos-cancel-after-exec");

        var res = await engine.ExecutePipelineAsync(
            tenant,
            "orders",
            key,
            "fp-cancel",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(1),
            _ =>
            {
                cts.Cancel(); // Client disconnects right after business side effect completes
                return Task.FromResult(new ExecutionResponse { StatusCode = 200, Body = new byte[] { 0x07 } });
            },
            cts.Token).ConfigureAwait(false);

        res.Outcome.Should().Be(IdempotencyPipelineOutcome.Executed);

        var retry = await store.TryAcquireAsync(tenant, "orders", key, "fp-cancel", TimeSpan.FromSeconds(30), TimeSpan.FromHours(1)).ConfigureAwait(false);
        retry.Status.Should().Be(ClaimResultStatus.CompletedReplay);
    }

    private sealed class ControllableTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;
        public ControllableTimeProvider(DateTimeOffset start) => _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class RecordingTransactionContext : ITransactionContext
    {
        public RecordingTransactionContext(System.Data.IDbConnection connection, System.Data.IDbTransaction? transaction)
        {
            Connection = connection;
            Transaction = transaction;
        }

        public System.Data.IDbConnection Connection { get; }
        public System.Data.IDbTransaction? Transaction { get; }
        public bool Committed { get; private set; }
        public bool RolledBack { get; private set; }
        public async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            Committed = true;
            if (Transaction is System.Data.Common.DbTransaction dbTx)
            {
                await dbTx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                Transaction?.Commit();
            }
        }
        public async Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            RolledBack = true;
            if (Transaction is System.Data.Common.DbTransaction dbTx)
            {
                await dbTx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                Transaction?.Rollback();
            }
        }
    }

    private sealed class ToggleOutageStore : IIdempotencyStore
    {
        private readonly IIdempotencyStore _inner;
        public ToggleOutageStore(IIdempotencyStore inner) => _inner = inner;
        public bool IsDown { get; set; }

        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            IsDown ? throw new IdempotencyTransientException("Simulated DB outage") : _inner.TryAcquireAsync(tenantId, scope, key, fingerprint, leaseDuration, retentionDuration, cancellationToken);

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            IsDown ? throw new IdempotencyTransientException("Simulated DB outage") : _inner.MarkCompletedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, statusCode, headers, responseBody, retentionDuration, cancellationToken);

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) =>
            IsDown ? throw new IdempotencyTransientException("Simulated DB outage") : _inner.MarkFailedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, cancellationToken);

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
            IsDown ? throw new IdempotencyTransientException("Simulated DB outage") : _inner.CleanupExpiredRecordsAsync(utcNow, batchSize, cancellationToken);
    }
}
