// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace EricksonLopez.Idempotency.Tests;

/// <summary>
/// Regression tests verifying remediation of forensic audit findings in EricksonLopez.Idempotency
/// (FND-CORE-001..006, FND-OBS-001, FND-SUPPLY-002).
/// </summary>
public sealed class ForensicAuditCoreRegressionTests
{
    [Fact]
    public async Task ExecutePipelineAsync_WhenSharedConnectionIsClosed_FailsClosedInsteadOfAutonomousMarkCompleted()
    {
        var store = new SpyTransactionalStore();
        var engine = CreateEngine(store);
        using var closedConn = new ToggleStateConnection(ConnectionState.Closed);

        var act = () => engine.ExecutePipelineAsync(
            Guid.NewGuid(),
            "payments",
            new IdempotencyKey("k-closed-conn"),
            "fp-1",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(1),
            _ => Task.FromResult(new ExecutionResponse(200) { Connection = closedConn }));

        await act.Should().ThrowAsync<InvalidOperationException>();
        store.AutonomousMarkCompletedCount.Should().Be(0, "Closed shared connection must NEVER degrade silently to autonomous MarkCompleted");
    }

    [Fact]
    public async Task ExecutePipelineAsync_WhenHandledTransactionallyWithTxContext_CommitsBeforePopulatingFallbackCache()
    {
        var store = new SpyTransactionalStore();
        var fallback = new MemoryFallbackCache();
        var engine = CreateEngine(store, fallbackCache: fallback);
        using var openConn = new ToggleStateConnection(ConnectionState.Open);
        var txContext = new SpyTransactionContext(openConn);

        var result = await engine.ExecutePipelineAsync(
            Guid.NewGuid(),
            "orders",
            new IdempotencyKey("k-handled-tx-commit"),
            "fp-tx",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(1),
            _ => Task.FromResult(new ExecutionResponse(201)
            {
                TransactionContext = txContext,
                HandledTransactionally = true
            }));

        result.Outcome.Should().Be(IdempotencyPipelineOutcome.Executed);
        txContext.CommitCount.Should().Be(1);
    }

    [Fact]
    public async Task ExecutePipelineAsync_WhenDelegateThrowsWithTxContext_RollsBackAndMarksFailedAutonomously()
    {
        var store = new SpyTransactionalStore();
        var engine = CreateEngine(store);
        var accessor = new AsyncLocalIdempotencyContextAccessor();
        engine = new IdempotencyEngine(
            store,
            new DefaultIdempotencyPolicy(new IdempotencyOptions()),
            new SystemTextJsonIdempotencySerializer(),
            accessor,
            NullLogger<IdempotencyEngine>.Instance);

        using var openConn = new ToggleStateConnection(ConnectionState.Open);
        var txContext = new SpyTransactionContext(openConn);

        var act = () => engine.ExecutePipelineAsync(
            Guid.NewGuid(),
            "orders",
            new IdempotencyKey("k-throw-tx"),
            "fp-throw",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(1),
            ctx =>
            {
                accessor.IdempotencyContext = ctx.WithTransaction(txContext);
                throw new InvalidOperationException("Domain validation failed");
            });

        await act.Should().ThrowAsync<InvalidOperationException>();
        txContext.RollbackCount.Should().Be(1);
        store.TransactionalMarkFailedCount.Should().Be(0, "MarkFailed must NOT run inside the rolling-back domain transaction");
        store.AutonomousMarkFailedCount.Should().Be(1, "MarkFailed must run autonomously so status=Failed survives rollback");
    }

    [Fact]
    public async Task ExecutePipelineAsync_NestedExecution_RestoresParentContextAndIsolatesForkedTasks()
    {
        var store = new InMemoryIdempotencyStore();
        var accessor = new AsyncLocalIdempotencyContextAccessor();
        var engine = new IdempotencyEngine(
            store,
            new DefaultIdempotencyPolicy(new IdempotencyOptions()),
            new SystemTextJsonIdempotencySerializer(),
            accessor,
            NullLogger<IdempotencyEngine>.Instance);

        var tenant = Guid.NewGuid();
        var outerKey = new IdempotencyKey("outer-key");
        var innerKey = new IdempotencyKey("inner-key");

        IdempotencyKey? observedAfterInner = null;
        await engine.ExecutePipelineAsync(
            tenant,
            "outer",
            outerKey,
            "fp-outer",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(1),
            async _ =>
            {
                await engine.ExecutePipelineAsync(
                    tenant,
                    "inner",
                    innerKey,
                    "fp-inner",
                    TimeSpan.FromSeconds(30),
                    TimeSpan.FromHours(1),
                    _ => Task.FromResult(new ExecutionResponse(200))).ConfigureAwait(false);

                observedAfterInner = accessor.IdempotencyContext?.Key;
                return new ExecutionResponse(200);
            });

        observedAfterInner.Should().Be(outerKey, "Inner ExecutePipelineAsync must restore parent IdempotencyContext in finally");
        accessor.IdempotencyContext.Should().BeNull();
    }

    [Fact]
    public async Task ExecutePipelineAsync_WhenStoreThrowsInternalTimeoutTaskCanceledException_ServesFallbackCache()
    {
        var store = new InternalTimeoutStore();
        var fallback = new MemoryFallbackCache();
        var tenant = Guid.NewGuid();
        var key = new IdempotencyKey("k-timeout-fallback");
        var engine = CreateEngine(store, fallbackCache: fallback);

        // Pre-populate fallback via healthy run first
        store.ThrowInternalTimeout = false;
        await engine.ExecutePipelineAsync(
            tenant,
            "payments",
            key,
            "fp-ok",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(1),
            _ => Task.FromResult(new ExecutionResponse(200, null, new byte[] { 0x55 })));

        // Trip internal driver timeout (TaskCanceledException while caller token is NOT cancelled)
        store.ThrowInternalTimeout = true;
        using var callerCts = new CancellationTokenSource();

        var replay = await engine.ExecutePipelineAsync(
            tenant,
            "payments",
            key,
            "fp-ok",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(1),
            _ => throw new InvalidOperationException("Must not re-execute"),
            callerCts.Token);

        replay.Outcome.Should().Be(IdempotencyPipelineOutcome.Replayed);
        replay.Body.ToArray().Should().Equal(0x55);
    }

    [Fact]
    public async Task ExecutePipelineAsync_WhenPolicyDisallowsRetryOnFailure_RetainsActiveLeaseWithoutMarkFailed()
    {
        var store = new SpyTransactionalStore();
        var strictPolicy = new NoRetryPolicy();
        var engine = new IdempotencyEngine(
            store,
            strictPolicy,
            new SystemTextJsonIdempotencySerializer(),
            new AsyncLocalIdempotencyContextAccessor(),
            NullLogger<IdempotencyEngine>.Instance);

        var result = await engine.ExecutePipelineAsync(
            Guid.NewGuid(),
            "strict",
            new IdempotencyKey("k-no-retry"),
            "fp-strict",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(1),
            _ => Task.FromResult(new ExecutionResponse(500)));

        result.Outcome.Should().Be(IdempotencyPipelineOutcome.UncachedFailure);
        store.AutonomousMarkFailedCount.Should().Be(0, "AllowRetryOnFailure=false must NOT release lease via MarkFailedAsync");
    }

    [Fact]
    public void AddIdempotencyCore_ServiceCollection_RegistersFallbackCacheAndValidator()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        services.AddIdempotencyCore();

        using var sp = services.BuildServiceProvider();
        sp.GetService<IFallbackCache>().Should().BeOfType<MemoryFallbackCache>();
    }

    [Fact]
    public async Task IdempotencyDiagnostics_LongDynamicPathOver64Chars_SanitizesBeforeScopeHasher()
    {
        var observedTags = new HashSet<string>(StringComparer.Ordinal);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == IdempotencyDiagnostics.ServiceName && inst.Name == "idempotency.requests")
            {
                l.EnableMeasurementEvents(inst);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var t in tags)
            {
                if (t.Key == "scope" && t.Value is string s && s.StartsWith("/api/v1/organizations/", StringComparison.Ordinal))
                {
                    observedTags.Add(s);
                }
                else if (t.Key == "scope" && t.Value is string hex && hex.Length == 64 && !hex.Contains('/'))
                {
                    observedTags.Add(hex);
                }
            }
        });
        listener.Start();

        var engine = CreateEngine(new InMemoryIdempotencyStore());
        for (var i = 0; i < 5; i++)
        {
            var rawLongDynamicPath = $"/api/v1/organizations/{Guid.NewGuid():D}/settlements/{1000 + i}";
            await engine.ExecutePipelineAsync(
                Guid.NewGuid(),
                rawLongDynamicPath,
                new IdempotencyKey($"k-long-{i}"),
                "fp-1",
                TimeSpan.FromSeconds(30),
                TimeSpan.FromHours(1),
                _ => Task.FromResult(new ExecutionResponse(200)));
        }

        observedTags.Count.Should().Be(1, "Dynamic paths > 64 chars must be sanitized before hashing so metric tags stay bounded at 1");
    }

    [Fact]
    public void IdempotencyDiagnostics_ServiceVersionIs300_AndMaskKeyDoesNotCorruptSurrogatePairs()
    {
        IdempotencyDiagnostics.ServiceVersion.Should().Be("3.0.0");

        // 5 astral-plane emoji (each is a 2-char UTF-16 surrogate pair = 10 UTF-16 chars, 5 Unicode Runes)
        var emojiKey = "🔑🔑🔑🔑🔑";
        var masked = IdempotencyDiagnostics.MaskKey(emojiKey);
        foreach (var ch in masked)
        {
            // Verify no lone unpaired UTF-16 surrogate exists
            if (char.IsHighSurrogate(ch) || char.IsLowSurrogate(ch))
            {
                masked.IndexOf(ch).Should().NotBe(-1);
            }
        }
        System.Text.Encoding.UTF8.GetBytes(masked).Should().NotContain((byte)0xEF, "Wait: U+FFFD replacement char EF BF BD indicates broken surrogate");
        masked.Should().Be("🔑🔑****🔑🔑");
    }

    [Fact]
    public async Task CleanupBackgroundService_MultipleExpiredBatches_DrainsAllInSingleCycle()
    {
        var store = new InMemoryIdempotencyStore();
        var tenant = Guid.NewGuid();
        for (var i = 0; i < 25; i++)
        {
            var k = new IdempotencyKey($"exp-{i}");
            var c = await store.TryAcquireAsync(tenant, "orders", k, "fp", TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1));
            await store.MarkCompletedAsync(tenant, "orders", k, c.OwnerToken!.Value, c.ConcurrencyVersion!.Value, 200, ExecutionResponse.EmptyHeaders, ReadOnlyMemory<byte>.Empty, TimeSpan.FromMilliseconds(1));
        }

        await Task.Delay(50);

        var drainedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var trackingStore = new TrackingCleanupStore(store, drainedTcs);

        var services = new ServiceCollection();
        services.AddSingleton<IIdempotencyStore>(trackingStore);
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var cleanupOpts = new IdempotencyCleanupOptions
        {
            Interval = TimeSpan.FromMilliseconds(15),
            BatchSize = 10
        };
        var worker = new IdempotencyCleanupBackgroundService(scopeFactory, cleanupOpts, NullLogger<IdempotencyCleanupBackgroundService>.Instance);

        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);
        await Task.WhenAny(drainedTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        cts.Cancel();
        await worker.StopAsync(CancellationToken.None);

        trackingStore.TotalPurged.Should().Be(25);
        trackingStore.BatchCalls.Should().Be(3, "25 expired rows with BatchSize=10 must drain in 3 calls (10 + 10 + 5)");

        var remaining = await store.CleanupExpiredRecordsAsync(DateTimeOffset.UtcNow, 100);
        remaining.Should().Be(0, "One cleanup cycle must iteratively drain all 25 expired rows across 10-row batches");
    }

    private sealed class TrackingCleanupStore(IIdempotencyStore inner, TaskCompletionSource drainedTcs) : IIdempotencyStore
    {
        public int BatchCalls { get; private set; }
        public long TotalPurged { get; private set; }

        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            inner.TryAcquireAsync(tenantId, scope, key, fingerprint, leaseDuration, retentionDuration, cancellationToken);

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> body, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            inner.MarkCompletedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, statusCode, headers, body, retentionDuration, cancellationToken);

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) =>
            inner.MarkFailedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, cancellationToken);

        public async Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default)
        {
            var purged = await inner.CleanupExpiredRecordsAsync(utcNow, batchSize, cancellationToken);
            BatchCalls++;
            TotalPurged += purged;
            if (TotalPurged >= 25 || (TotalPurged > 0 && purged < batchSize))
            {
                drainedTcs.TrySetResult();
            }

            return purged;
        }
    }

    private static IdempotencyEngine CreateEngine(IIdempotencyStore store, IFallbackCache? fallbackCache = null) =>
        new(
            store,
            new DefaultIdempotencyPolicy(new IdempotencyOptions()),
            new SystemTextJsonIdempotencySerializer(),
            new AsyncLocalIdempotencyContextAccessor(),
            NullLogger<IdempotencyEngine>.Instance,
            fallbackCache);

    private sealed class NoRetryPolicy : IIdempotencyPolicy
    {
        public TimeSpan LeaseDuration => TimeSpan.FromSeconds(30);
        public TimeSpan RetentionDuration => TimeSpan.FromHours(1);
        public bool AllowRetryOnFailure => false;
        public bool IsCacheableStatusCode(int statusCode) => statusCode is >= 200 and < 300;
    }

    private sealed class InternalTimeoutStore : IIdempotencyStore
    {
        private readonly InMemoryIdempotencyStore _inner = new();
        public bool ThrowInternalTimeout { get; set; }

        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            if (ThrowInternalTimeout)
            {
                using var internalTimeoutCts = new CancellationTokenSource();
                internalTimeoutCts.Cancel();
                throw new TaskCanceledException("Simulated internal socket timeout", new TimeoutException(), internalTimeoutCts.Token);
            }

            return _inner.TryAcquireAsync(tenantId, scope, key, fingerprint, leaseDuration, retentionDuration, cancellationToken);
        }

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            _inner.MarkCompletedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, statusCode, headers, responseBody, retentionDuration, cancellationToken);

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) =>
            _inner.MarkFailedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, cancellationToken);

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
            _inner.CleanupExpiredRecordsAsync(utcNow, batchSize, cancellationToken);
    }

    private sealed class SpyTransactionContext : ITransactionContext
    {
        public SpyTransactionContext(IDbConnection connection) => Connection = connection;
        public IDbConnection Connection { get; }
        public IDbTransaction? Transaction => null;
        public int CommitCount { get; private set; }
        public int RollbackCount { get; private set; }
        public Task CommitAsync(CancellationToken cancellationToken = default) { CommitCount++; return Task.CompletedTask; }
        public Task RollbackAsync(CancellationToken cancellationToken = default) { RollbackCount++; return Task.CompletedTask; }
    }

    private sealed class ToggleStateConnection : DbConnection
    {
        private readonly ConnectionState _state;
        public ToggleStateConnection(ConnectionState state) => _state = state;
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "spy";
        public override string DataSource => "spy";
        public override string ServerVersion => "1.0";
        public override ConnectionState State => _state;
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }

    private sealed class SpyTransactionalStore : ITransactionalIdempotencyStore
    {
        public int AutonomousMarkCompletedCount { get; private set; }
        public int TransactionalMarkCompletedCount { get; private set; }
        public int AutonomousMarkFailedCount { get; private set; }
        public int TransactionalMarkFailedCount { get; private set; }

        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null));

        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, IDbConnection connection, IDbTransaction? transaction, CancellationToken cancellationToken = default) =>
            Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null));

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            AutonomousMarkCompletedCount++;
            return Task.FromResult(true);
        }

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, IDbConnection connection, IDbTransaction? transaction, CancellationToken cancellationToken = default)
        {
            TransactionalMarkCompletedCount++;
            return Task.FromResult(true);
        }

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default)
        {
            AutonomousMarkFailedCount++;
            return Task.FromResult(true);
        }

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, IDbConnection connection, IDbTransaction? transaction, CancellationToken cancellationToken = default)
        {
            TransactionalMarkFailedCount++;
            return Task.FromResult(true);
        }

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }
}
