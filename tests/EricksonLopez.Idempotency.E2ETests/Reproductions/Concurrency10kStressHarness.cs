// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Sqlite;
using EricksonLopez.Idempotency.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace EricksonLopez.Idempotency.Auditing.Reproductions.Concurrency;

/// <summary>
/// Stepped contention and deterministic interleaving stress harness (bursts up to 10,000 concurrent in-flight operations)
/// verifying single execution, zero payload cross-contamination, and multi-tenant isolation.
/// </summary>
public static class Concurrency10kStressHarness
{
    public static async Task RunAllMatrixAsync()
    {
        foreach (var burst in new[] { 2, 16, 128, 1024, 10_000 })
        {
            await RunHotKeySingleExecutionBurstAsync(burst).ConfigureAwait(false);
        }

        await RunAlternatingIncompatiblePayloadsBurstAsync(1024).ConfigureAwait(false);
        await RunMultiTenant1000KeysParallelMatrixAsync().ConfigureAwait(false);
        await RunSqliteConcurrentAcquireAndStealAsync().ConfigureAwait(false);
    }

    private static async Task RunHotKeySingleExecutionBurstAsync(int concurrency)
    {
        var store = new InMemoryIdempotencyStore();
        var policy = new DefaultIdempotencyPolicy(new IdempotencyOptions());
        var serializer = new SystemTextJsonIdempotencySerializer();
        var accessor = new AsyncLocalIdempotencyContextAccessor();
        var engine = new IdempotencyEngine(store, policy, serializer, accessor, NullLogger<IdempotencyEngine>.Instance);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey($"hot-key-{concurrency}");
        var executions = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = new Task<IdempotencyPipelineOutcome>[concurrency];
        for (var i = 0; i < concurrency; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                await gate.Task.ConfigureAwait(false);
                var res = await engine.ExecutePipelineAsync(
                    tenantId,
                    "payments",
                    key,
                    "FP-IDENTICAL",
                    TimeSpan.FromMinutes(5),
                    TimeSpan.FromDays(1),
                    _ =>
                    {
                        Interlocked.Increment(ref executions);
                        return Task.FromResult(new ExecutionResponse
                        {
                            StatusCode = 200,
                            Body = new byte[] { 0x01, 0x02 }
                        });
                    }).ConfigureAwait(false);
                return res.Outcome;
            });
        }

        gate.SetResult();
        var outcomes = await Task.WhenAll(tasks).ConfigureAwait(false);

        executions.Should().Be(1, $"Burst of {concurrency} concurrent calls on one hot key must execute delegate exactly once");
        outcomes.Count(o => o == IdempotencyPipelineOutcome.Executed).Should().Be(1);
        outcomes.All(o => o is IdempotencyPipelineOutcome.Executed or IdempotencyPipelineOutcome.InFlightConflict or IdempotencyPipelineOutcome.Replayed)
            .Should().BeTrue();
    }

    private static async Task RunAlternatingIncompatiblePayloadsBurstAsync(int concurrency)
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("hot-key-alternating-fp");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = new Task<IdempotencyClaimResult>[concurrency];
        for (var i = 0; i < concurrency; i++)
        {
            var fp = (i & 1) == 0 ? "FP-EVEN" : "FP-ODD";
            tasks[i] = Task.Run(async () =>
            {
                await gate.Task.ConfigureAwait(false);
                return await store.TryAcquireAsync(tenantId, "transfers", key, fp, TimeSpan.FromMinutes(5), TimeSpan.FromDays(1)).ConfigureAwait(false);
            });
        }

        gate.SetResult();
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);

        results.Count(r => r.IsAcquired).Should().Be(1);
        results.Count(r => r.Status == ClaimResultStatus.FingerprintMismatch).Should().Be(concurrency / 2);
    }

    private static async Task RunMultiTenant1000KeysParallelMatrixAsync()
    {
        var store = new InMemoryIdempotencyStore();
        var tenants = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray();

        var tasks = new List<Task<IdempotencyClaimResult>>(1000);
        for (var i = 0; i < 1000; i++)
        {
            var tenant = tenants[i % tenants.Length];
            var key = new IdempotencyKey($"key-{i / tenants.Length}");
            var fp = $"fp-{tenant:N}-{key.Value}";
            tasks.Add(Task.Run(() => store.TryAcquireAsync(tenant, "billing", key, fp, TimeSpan.FromMinutes(5), TimeSpan.FromDays(1))));
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        results.All(r => r.Status == ClaimResultStatus.AcquiredNew).Should().BeTrue();
    }

    private static async Task RunSqliteConcurrentAcquireAndStealAsync()
    {
        var cs = $"Data Source=file:conc_harness_{Guid.NewGuid():N}?mode=memory&cache=shared";
        await using var master = new SqliteConnection(cs);
        await master.OpenAsync().ConfigureAwait(false);
        await using (var cmd = master.CreateCommand())
        {
            cmd.CommandText = SqliteScripts.CreateTableScript;
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        var store = new SqliteIdempotencyStore(cs);
        var tenant = Guid.NewGuid();
        var key = new IdempotencyKey("sqlite-burst-key");

        var tasks = Enumerable.Range(0, 32)
            .Select(_ => Task.Run(() => store.TryAcquireAsync(tenant, "orders", key, "fp-sql", TimeSpan.FromMinutes(5), TimeSpan.FromDays(1))))
            .ToArray();

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        results.Count(r => r.Status == ClaimResultStatus.AcquiredNew).Should().Be(1);
        results.Count(r => r.Status == ClaimResultStatus.InFlightConflict).Should().Be(31);
    }
}
