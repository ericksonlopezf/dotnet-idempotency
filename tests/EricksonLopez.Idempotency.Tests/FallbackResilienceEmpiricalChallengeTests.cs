// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EricksonLopez.Idempotency.Tests;

/// <summary>
/// Empirical Challenger suite targeting MemoryFallbackCache concurrency, TTL/eviction, and Two-Phase Resilience.
/// </summary>
public sealed class FallbackResilienceEmpiricalChallengeTests
{
    private readonly DefaultIdempotencyPolicy _policy = new(new IdempotencyOptions());
    private readonly SystemTextJsonIdempotencySerializer _serializer = new();
    private readonly AsyncLocalIdempotencyContextAccessor _accessor = new();

    #region Challenge 1: Concurrency Stress Tests

    [Fact]
    public async Task Challenge1_HighConcurrency_ConcurrentReadsWritesAndEvictions_NoDataCorruptionOrDeadlocks()
    {
        // Setup cache with small capacity to force continuous concurrent evictions during writes
        const int capacity = 50;
        const int workers = 32;
        const int iterationsPerWorker = 50;
        var cache = new MemoryFallbackCache(TimeProvider.System, maxCapacity: capacity);

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var corruptions = new ConcurrentBag<string>();
        var exceptions = new ConcurrentBag<Exception>();

        var tasks = Enumerable.Range(0, workers).Select(workerId => Task.Run(() =>
        {
            startGate.Task.GetAwaiter().GetResult();

            for (var i = 0; i < iterationsPerWorker; i++)
            {
                var key = $"concurrent-key-{workerId % 10}-{i % 20}";
                var expectedPayload = $"worker-{workerId}-payload-{i}";
                var expectedFp = $"fp-{workerId}-{i}";

                try
                {
                    // Write
                    var entry = new FallbackCacheEntry(
                        expectedFp,
                        200 + (i % 5),
                        new Dictionary<string, string[]> { ["X-Worker"] = [workerId.ToString()] },
                        Encoding.UTF8.GetBytes(expectedPayload),
                        DateTimeOffset.UtcNow,
                        DateTimeOffset.UtcNow.AddMinutes(5));

                    cache.Set(key, entry, TimeSpan.FromMinutes(5));

                    // Read
                    if (cache.TryGet(key, out var retrieved))
                    {
                        var bodyStr = Encoding.UTF8.GetString(retrieved.Body.Span);
                        if (!bodyStr.StartsWith("worker-", StringComparison.Ordinal) || !retrieved.Fingerprint.StartsWith("fp-", StringComparison.Ordinal))
                        {
                            corruptions.Add($"Corrupted entry for key {key}: body={bodyStr}, fp={retrieved.Fingerprint}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                }
            }
        })).ToArray();

        startGate.SetResult();
        await Task.WhenAll(tasks);

        exceptions.Should().BeEmpty();
        corruptions.Should().BeEmpty();
    }

    [Fact]
    public async Task Challenge1_HighConcurrency_LeaseContention_ExactlyOneAcquires_AllOthersFail()
    {
        const int contenderCount = 50;
        var cache = new MemoryFallbackCache(TimeProvider.System);
        const string key = "strictly-contended-key";
        const string fingerprint = "fp-contended";

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var successTokens = new ConcurrentBag<Guid>();
        var failedCount = 0;

        var tasks = Enumerable.Range(0, contenderCount).Select(_ => Task.Run(() =>
        {
            startGate.Task.GetAwaiter().GetResult();

            if (cache.TryAcquire(key, fingerprint, TimeSpan.FromSeconds(30), out var token))
            {
                successTokens.Add(token);
            }
            else
            {
                Interlocked.Increment(ref failedCount);
            }
        })).ToArray();

        startGate.SetResult();
        await Task.WhenAll(tasks);

        successTokens.Count.Should().Be(1);
        failedCount.Should().Be(contenderCount - 1);

        // Winner releases lease
        var winnerToken = successTokens.First();
        winnerToken.Should().NotBe(Guid.Empty);
        cache.Release(key, winnerToken);

        // Immediate subsequent acquire must now succeed
        var reacquired = cache.TryAcquire(key, fingerprint, TimeSpan.FromSeconds(30), out var nextToken);
        reacquired.Should().BeTrue();
        nextToken.Should().NotBe(Guid.Empty);
        nextToken.Should().NotBe(winnerToken);
    }

    [Fact]
    public async Task Challenge1_HighConcurrency_SetWinsOverInFlightLease_PreventsSubsequentAcquisition()
    {
        var cache = new MemoryFallbackCache(TimeProvider.System);
        const string key = "racing-set-acquire-key";
        const string fingerprint = "fp-racing";

        // Acquire lease first
        var acquired = cache.TryAcquire(key, fingerprint, TimeSpan.FromSeconds(30), out var token);
        acquired.Should().BeTrue();

        // While lease is held, set completed response
        var completedEntry = new FallbackCacheEntry(
            fingerprint,
            200,
            new Dictionary<string, string[]>(),
            Encoding.UTF8.GetBytes("done"),
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMinutes(10));

        cache.Set(key, completedEntry, TimeSpan.FromMinutes(10));

        // Now TryAcquire MUST return false even from another thread
        var secondAcquire = cache.TryAcquire(key, fingerprint, TimeSpan.FromSeconds(30), out var secondToken);
        secondAcquire.Should().BeFalse();
        secondToken.Should().Be(Guid.Empty);

        // TryGet returns the completed entry
        cache.TryGet(key, out var retrieved).Should().BeTrue();
        retrieved.Should().NotBeNull();
        retrieved!.StatusCode.Should().Be(200);
    }

    #endregion

    #region Challenge 2: TTL and Eviction Stress Tests

    [Fact]
    public void Challenge2_TTL_ExpiredEntriesAreNeverReturnedAndPurged()
    {
        var timeProvider = new ManualTimeProvider();
        var cache = new MemoryFallbackCache(timeProvider, maxCapacity: 100);

        void AddEntry(string k, int ttlSeconds)
        {
            var e = new FallbackCacheEntry(
                $"fp-{k}",
                200,
                new Dictionary<string, string[]>(),
                ReadOnlyMemory<byte>.Empty,
                timeProvider.GetUtcNow(),
                timeProvider.GetUtcNow().AddSeconds(ttlSeconds));
            cache.Set(k, e, TimeSpan.FromSeconds(ttlSeconds));
        }

        AddEntry("k-10s", 10);
        AddEntry("k-30s", 30);
        AddEntry("k-60s", 60);

        // At T = 0
        cache.TryGet("k-10s", out _).Should().BeTrue();
        cache.TryGet("k-30s", out _).Should().BeTrue();
        cache.TryGet("k-60s", out _).Should().BeTrue();

        // Advance to T = 15s (k-10s expired)
        timeProvider.Advance(TimeSpan.FromSeconds(15));
        cache.TryGet("k-10s", out var r1).Should().BeFalse();
        r1.Should().BeNull();
        cache.TryGet("k-30s", out _).Should().BeTrue();
        cache.TryGet("k-60s", out _).Should().BeTrue();

        // Advance to T = 35s (k-30s expired)
        timeProvider.Advance(TimeSpan.FromSeconds(20));
        cache.TryGet("k-10s", out _).Should().BeFalse();
        cache.TryGet("k-30s", out var r2).Should().BeFalse();
        r2.Should().BeNull();
        cache.TryGet("k-60s", out _).Should().BeTrue();

        // Advance to T = 65s (all expired)
        timeProvider.Advance(TimeSpan.FromSeconds(30));
        cache.TryGet("k-10s", out _).Should().BeFalse();
        cache.TryGet("k-30s", out _).Should().BeFalse();
        cache.TryGet("k-60s", out var r3).Should().BeFalse();
        r3.Should().BeNull();
    }

    [Fact]
    public void Challenge2_LeaseTTL_ExpiredLeaseCanBeReacquiredWithoutExplicitRelease()
    {
        var timeProvider = new ManualTimeProvider();
        var cache = new MemoryFallbackCache(timeProvider);
        const string key = "lease-auto-expire-key";

        // Acquire lease for 10 seconds
        var firstAcquired = cache.TryAcquire(key, "fp-1", TimeSpan.FromSeconds(10), out var token1);
        firstAcquired.Should().BeTrue();
        token1.Should().NotBe(Guid.Empty);

        // Advance 5 seconds (still active)
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        var midwayAcquire = cache.TryAcquire(key, "fp-1", TimeSpan.FromSeconds(10), out var tokenMidway);
        midwayAcquire.Should().BeFalse();
        tokenMidway.Should().Be(Guid.Empty);

        // Advance 6 more seconds (total 11s, expired)
        timeProvider.Advance(TimeSpan.FromSeconds(6));
        var expiredReacquire = cache.TryAcquire(key, "fp-2", TimeSpan.FromSeconds(10), out var token2);
        expiredReacquire.Should().BeTrue();
        token2.Should().NotBe(Guid.Empty);
        token2.Should().NotBe(token1);
    }

    [Fact]
    public void Challenge2_CapacityBoundaries_EvictsOldestWhenFullWithoutMemoryLeak()
    {
        var timeProvider = new ManualTimeProvider();
        const int maxCapacity = 20;
        var cache = new MemoryFallbackCache(timeProvider, maxCapacity: maxCapacity);

        // Insert 20 entries at 1-second intervals
        for (var i = 0; i < maxCapacity; i++)
        {
            var entry = new FallbackCacheEntry(
                $"fp-{i}",
                200,
                new Dictionary<string, string[]>(),
                ReadOnlyMemory<byte>.Empty,
                timeProvider.GetUtcNow(),
                timeProvider.GetUtcNow().AddHours(1));

            cache.Set($"key-{i:D3}", entry, TimeSpan.FromHours(1));
            timeProvider.Advance(TimeSpan.FromSeconds(1));
        }

        // All 20 exist
        for (var i = 0; i < maxCapacity; i++)
        {
            cache.TryGet($"key-{i:D3}", out _).Should().BeTrue();
        }

        // Insert 21st entry -> triggers EnforceCapacity.
        // Eviction batch: maxCapacity / 10 = 2 oldest keys (key-000, key-001)
        var overflowEntry = new FallbackCacheEntry(
            "fp-20",
            200,
            new Dictionary<string, string[]>(),
            ReadOnlyMemory<byte>.Empty,
            timeProvider.GetUtcNow(),
            timeProvider.GetUtcNow().AddHours(1));
        cache.Set("key-020", overflowEntry, TimeSpan.FromHours(1));

        // key-000 and key-001 must be evicted
        cache.TryGet("key-000", out _).Should().BeFalse();
        cache.TryGet("key-001", out _).Should().BeFalse();

        // Newer entries must remain intact
        cache.TryGet("key-002", out _).Should().BeTrue();
        cache.TryGet("key-019", out _).Should().BeTrue();
        cache.TryGet("key-020", out _).Should().BeTrue();

        // Memory churn test: write 500 entries continuously
        for (var i = 21; i < 500; i++)
        {
            var churnEntry = new FallbackCacheEntry(
                $"fp-{i}",
                200,
                new Dictionary<string, string[]>(),
                ReadOnlyMemory<byte>.Empty,
                timeProvider.GetUtcNow(),
                timeProvider.GetUtcNow().AddHours(1));

            cache.Set($"key-{i:D3}", churnEntry, TimeSpan.FromHours(1));
            timeProvider.Advance(TimeSpan.FromSeconds(1));
        }

        // Verify the latest entries exist and oldest are evicted
        cache.TryGet("key-499", out _).Should().BeTrue();
        cache.TryGet("key-050", out _).Should().BeFalse();
    }

    [Fact]
    public void Challenge2_CapacityEnforcement_PurgesExpiredFirstBeforeEvictingValidOldest()
    {
        var timeProvider = new ManualTimeProvider();
        const int maxCapacity = 10;
        var cache = new MemoryFallbackCache(timeProvider, maxCapacity: maxCapacity);

        // Add 5 entries with short TTL (10s)
        for (var i = 0; i < 5; i++)
        {
            var shortLived = new FallbackCacheEntry(
                $"fp-short-{i}",
                200,
                new Dictionary<string, string[]>(),
                ReadOnlyMemory<byte>.Empty,
                timeProvider.GetUtcNow(),
                timeProvider.GetUtcNow().AddSeconds(10));
            cache.Set($"short-{i}", shortLived, TimeSpan.FromSeconds(10));
        }

        // Add 5 entries with long TTL (1 hour)
        for (var i = 0; i < 5; i++)
        {
            var longLived = new FallbackCacheEntry(
                $"fp-long-{i}",
                200,
                new Dictionary<string, string[]>(),
                ReadOnlyMemory<byte>.Empty,
                timeProvider.GetUtcNow(),
                timeProvider.GetUtcNow().AddHours(1));
            cache.Set($"long-{i}", longLived, TimeSpan.FromHours(1));
        }

        // Advance 15 seconds: the short-lived entries are now expired
        timeProvider.Advance(TimeSpan.FromSeconds(15));

        // Insert 1 new entry to hit capacity trigger
        var newEntry = new FallbackCacheEntry(
            "fp-new",
            200,
            new Dictionary<string, string[]>(),
            ReadOnlyMemory<byte>.Empty,
            timeProvider.GetUtcNow(),
            timeProvider.GetUtcNow().AddHours(1));
        cache.Set("new-key", newEntry, TimeSpan.FromHours(1));

        // All long-lived entries MUST survive because expired items took the brunt of the eviction
        for (var i = 0; i < 5; i++)
        {
            cache.TryGet($"long-{i}", out _).Should().BeTrue();
        }
        cache.TryGet("new-key", out _).Should().BeTrue();

        // Expired items must not be returned
        for (var i = 0; i < 5; i++)
        {
            cache.TryGet($"short-{i}", out _).Should().BeFalse();
        }
    }

    #endregion

    #region Challenge 3: Two-Phase Resilience Simulation

    [Fact]
    public async Task Challenge3_TwoPhaseResilience_Engine_StoreOutage_IdenticalFingerprintReplaysCachedPayload()
    {
        var tenantId = Guid.NewGuid();
        const string scope = "payments";
        var key = new IdempotencyKey("resilient-order-999");
        const string fingerprint = "fp-order-999";
        var cacheKey = $"{tenantId:D}:{scope}:{key.Value}";

        var fallbackCache = new MemoryFallbackCache();
        var cachedPayload = Encoding.UTF8.GetBytes("{\"orderId\":999,\"status\":\"Paid\"}");
        var cachedHeaders = new Dictionary<string, string[]>
        {
            ["X-Transaction-Id"] = ["TXN-999"]
        };

        var entry = new FallbackCacheEntry(
            fingerprint,
            200,
            cachedHeaders,
            cachedPayload,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddHours(24));

        fallbackCache.Set(cacheKey, entry, TimeSpan.FromHours(24));

        var failingStore = new FailingIdempotencyStore();
        var engine = new IdempotencyEngine(
            failingStore,
            _policy,
            _serializer,
            _accessor,
            NullLogger<IdempotencyEngine>.Instance,
            fallbackCache);

        var delegateExecuted = false;
        var result = await engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            fingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(24),
            ctx =>
            {
                delegateExecuted = true;
                return Task.FromResult(new ExecutionResponse(201));
            });

        // Verification
        delegateExecuted.Should().BeFalse();
        result.Outcome.Should().Be(IdempotencyPipelineOutcome.Replayed);
        result.StatusCode.Should().Be(200);
        result.Headers.Should().ContainKey("X-Transaction-Id");
        Encoding.UTF8.GetString(result.Body.Span).Should().Be("{\"orderId\":999,\"status\":\"Paid\"}");
    }

    [Fact]
    public async Task Challenge3_TwoPhaseResilience_Engine_StoreOutage_MismatchedFingerprintReturnsConflict()
    {
        var tenantId = Guid.NewGuid();
        const string scope = "payments";
        var key = new IdempotencyKey("resilient-order-tamper");
        const string originalFingerprint = "fp-original-hash";
        const string tamperedFingerprint = "fp-tampered-hash";
        var cacheKey = $"{tenantId:D}:{scope}:{key.Value}";

        var fallbackCache = new MemoryFallbackCache();
        var entry = new FallbackCacheEntry(
            originalFingerprint,
            200,
            new Dictionary<string, string[]>(),
            ReadOnlyMemory<byte>.Empty,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddHours(24));

        fallbackCache.Set(cacheKey, entry, TimeSpan.FromHours(24));

        var failingStore = new FailingIdempotencyStore();
        var engine = new IdempotencyEngine(
            failingStore,
            _policy,
            _serializer,
            _accessor,
            NullLogger<IdempotencyEngine>.Instance,
            fallbackCache);

        var delegateExecuted = false;
        var result = await engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            tamperedFingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(24),
            ctx =>
            {
                delegateExecuted = true;
                return Task.FromResult(new ExecutionResponse(200));
            });

        // Verification
        delegateExecuted.Should().BeFalse();
        result.Outcome.Should().Be(IdempotencyPipelineOutcome.FingerprintMismatch);
        result.ExistingFingerprint.Should().Be(originalFingerprint);
        result.IncomingFingerprint.Should().Be(tamperedFingerprint);
    }

    [Fact]
    public async Task Challenge3_TwoPhaseResilience_Engine_StoreOutage_CacheMissPropagatesTransientException()
    {
        var tenantId = Guid.NewGuid();
        const string scope = "payments";
        var key = new IdempotencyKey("uncached-during-outage");
        const string fingerprint = "fp-uncached";

        var emptyFallbackCache = new MemoryFallbackCache();
        var failingStore = new FailingIdempotencyStore();
        var engine = new IdempotencyEngine(
            failingStore,
            _policy,
            _serializer,
            _accessor,
            NullLogger<IdempotencyEngine>.Instance,
            emptyFallbackCache);

        var action = () => engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            fingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(24),
            ctx => Task.FromResult(new ExecutionResponse(200)));

        await action.Should().ThrowAsync<IdempotencyTransientException>();
    }

    #endregion

    #region Challenge 4: Deep Adversarial Stress Tests (Remediation Verification)

    [Fact]
    public async Task Challenge4_ExtremeConcurrency_EvictionPressure_64Threads_ZeroExceptions()
    {
        const int capacity = 20;
        const int workers = 64;
        const int iterationsPerWorker = 50;
        var cache = new MemoryFallbackCache(TimeProvider.System, maxCapacity: capacity);

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exceptions = new ConcurrentBag<Exception>();

        var tasks = Enumerable.Range(0, workers).Select(workerId => Task.Run(() =>
        {
            startGate.Task.GetAwaiter().GetResult();

            for (var i = 0; i < iterationsPerWorker; i++)
            {
                var key = $"extreme-key-{workerId % 8}-{i}";
                var payload = $"payload-{workerId}-{i}";

                try
                {
                    var entry = new FallbackCacheEntry(
                        $"fp-{workerId}-{i}",
                        200,
                        new Dictionary<string, string[]>(),
                        Encoding.UTF8.GetBytes(payload),
                        DateTimeOffset.UtcNow,
                        DateTimeOffset.UtcNow.AddMinutes(5));

                    cache.Set(key, entry, TimeSpan.FromMinutes(5));
                    cache.TryGet(key, out _);
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                }
            }
        })).ToArray();

        startGate.SetResult();
        await Task.WhenAll(tasks);

        exceptions.Should().BeEmpty("Zero exceptions must occur even under 64 concurrent threads hammering eviction lock");
    }

    [Fact]
    public async Task Challenge4_CapacityBounding_HighVolumeChurn_BoundedMemory()
    {
        const int capacity = 50;
        const int workers = 16;
        const int iterationsPerWorker = 100;
        var cache = new MemoryFallbackCache(TimeProvider.System, maxCapacity: capacity);

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exceptions = new ConcurrentBag<Exception>();

        var tasks = Enumerable.Range(0, workers).Select(workerId => Task.Run(() =>
        {
            startGate.Task.GetAwaiter().GetResult();

            for (var i = 0; i < iterationsPerWorker; i++)
            {
                var key = $"churn-key-{workerId}-{i}";
                try
                {
                    var entry = new FallbackCacheEntry(
                        $"fp-{workerId}-{i}",
                        200,
                        new Dictionary<string, string[]>(),
                        Encoding.UTF8.GetBytes("bounded-data"),
                        DateTimeOffset.UtcNow,
                        DateTimeOffset.UtcNow.AddMinutes(10));

                    cache.Set(key, entry, TimeSpan.FromMinutes(10));
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                }
            }
        })).ToArray();

        startGate.SetResult();
        await Task.WhenAll(tasks);

        exceptions.Should().BeEmpty();

        // Final set to trigger eviction check in quiescent state
        cache.Set("quiescent-key", new FallbackCacheEntry(
            "fp-final",
            200,
            new Dictionary<string, string[]>(),
            Encoding.UTF8.GetBytes("final"),
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMinutes(10)),
            TimeSpan.FromMinutes(10));

        // Introspect internal dictionary size via reflection
        var entriesField = typeof(MemoryFallbackCache).GetField("_entries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        entriesField.Should().NotBeNull();
        var internalDict = entriesField!.GetValue(cache) as System.Collections.ICollection;
        internalDict.Should().NotBeNull();

        // Count should not exceed capacity significantly (at most capacity + small margin during concurrent window)
        internalDict!.Count.Should().BeLessThanOrEqualTo(capacity + 1, "Cache entries must remain strictly bounded around maxCapacity");
    }

    [Fact]
    public void Challenge4_ActiveLeasePruning_ExpiredLeasesArePhysicallyPurgedDuringEviction()
    {
        var timeProvider = new ManualTimeProvider();
        const int capacity = 5;
        var cache = new MemoryFallbackCache(timeProvider, maxCapacity: capacity);

        // 1. Acquire 5 leases with 10s duration
        for (var i = 0; i < 5; i++)
        {
            var acquired = cache.TryAcquire($"lease-key-{i}", $"fp-{i}", TimeSpan.FromSeconds(10), out _);
            acquired.Should().BeTrue();
        }

        // Introspect _leases dictionary
        var leasesField = typeof(MemoryFallbackCache).GetField("_leases", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        leasesField.Should().NotBeNull();
        var leasesDict = leasesField!.GetValue(cache) as System.Collections.ICollection;
        leasesDict.Should().NotBeNull();
        leasesDict!.Count.Should().Be(5);

        // 2. Advance time beyond lease expiry (15s)
        timeProvider.Advance(TimeSpan.FromSeconds(15));

        // 3. Insert entries up to capacity to trigger EnforceCapacity
        for (var i = 0; i <= capacity; i++)
        {
            var entry = new FallbackCacheEntry(
                $"fp-entry-{i}",
                200,
                new Dictionary<string, string[]>(),
                ReadOnlyMemory<byte>.Empty,
                timeProvider.GetUtcNow(),
                timeProvider.GetUtcNow().AddHours(1));

            cache.Set($"entry-key-{i}", entry, TimeSpan.FromHours(1));
        }

        // 4. Verify that expired leases were actively pruned during eviction
        leasesDict.Count.Should().Be(0, "All 5 expired leases must have been actively pruned from the internal dictionary during EnforceCapacity");
    }

    [Fact]
    public async Task Challenge4_Lease_ConcurrentReleaseAndReacquireRace_NeverMultipleHolders()
    {
        var cache = new MemoryFallbackCache(TimeProvider.System);
        const string key = "racing-lease-key";
        const string fingerprint = "fp-race";
        const int threadCount = 20;

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeHolders = 0;
        var maxSimultaneousHolders = 0;
        var totalAcquisitions = 0;

        var tasks = Enumerable.Range(0, threadCount).Select(_ => Task.Run(async () =>
        {
            startGate.Task.GetAwaiter().GetResult();

            for (var i = 0; i < 20; i++)
            {
                if (cache.TryAcquire(key, fingerprint, TimeSpan.FromSeconds(5), out var token))
                {
                    var current = Interlocked.Increment(ref activeHolders);
                    Interlocked.Increment(ref totalAcquisitions);

                    // Track maximum simultaneous holders observed
                    int initialMax, newMax;
                    do
                    {
                        initialMax = maxSimultaneousHolders;
                        newMax = Math.Max(initialMax, current);
                    } while (Interlocked.CompareExchange(ref maxSimultaneousHolders, newMax, initialMax) != initialMax);

                    // Tiny delay while holding lease
                    await Task.Delay(1);

                    Interlocked.Decrement(ref activeHolders);
                    cache.Release(key, token);
                }
                else
                {
                    await Task.Delay(1);
                }
            }
        })).ToArray();

        startGate.SetResult();
        await Task.WhenAll(tasks);

        maxSimultaneousHolders.Should().Be(1, "There must NEVER be more than 1 active lease holder at any time");
        totalAcquisitions.Should().BeGreaterThan(0, "At least some acquisitions must have occurred");
    }

    #endregion
}

