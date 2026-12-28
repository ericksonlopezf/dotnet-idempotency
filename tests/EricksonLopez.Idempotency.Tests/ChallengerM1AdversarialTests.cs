// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EricksonLopez.Idempotency.Tests;

/// <summary>
/// Empirical challenge suite for Milestone 1: Core Contracts & Pipeline Unification.
/// Stress-tests concurrency race conditions, HTTP 204 replays, lease expiration, and fault handling.
/// </summary>
public sealed class ChallengerM1AdversarialTests
{
    private readonly InMemoryIdempotencyStore _store = new();
    private readonly IdempotencyOptions _options = new();
    private readonly DefaultIdempotencyPolicy _policy;
    private readonly SystemTextJsonIdempotencySerializer _serializer = new();
    private readonly TrackingContextAccessor _accessor = new();
    private readonly IdempotencyEngine _engine;

    public ChallengerM1AdversarialTests()
    {
        _policy = new DefaultIdempotencyPolicy(_options);
        _engine = new IdempotencyEngine(_store, _policy, _serializer, _accessor, NullLogger<IdempotencyEngine>.Instance);
    }

    #region Challenge 1: Concurrency Race Conditions

    [Fact]
    public async Task Challenge1_Simultaneous100Claims_ExactlyOneExecutes_99Conflict_ExecutionDelegateOnce()
    {
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("race-adv-100");
        var fingerprint = "fp-race-adv";
        var delegateInvocations = 0;

        var delegateHoldGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstEnteredGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var readySignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var results = new ConcurrentBag<IdempotencyPipelineResult>();

        var tasks = Enumerable.Range(0, 100).Select(async _ =>
        {
            await readySignal.Task;
            var res = await _engine.ExecutePipelineAsync(
                tenantId,
                "orders",
                key,
                fingerprint,
                TimeSpan.FromSeconds(30),
                TimeSpan.FromDays(7),
                async ctx =>
                {
                    Interlocked.Increment(ref delegateInvocations);
                    firstEnteredGate.TrySetResult();
                    await delegateHoldGate.Task;
                    return new ExecutionResponse
                    {
                        StatusCode = 200,
                        Headers = new Dictionary<string, string[]>(),
                        Body = new byte[] { 1, 2, 3 }
                    };
                });
            results.Add(res);
        }).ToList();

        // Release all 100 tasks simultaneously
        readySignal.SetResult();

        // Wait until winner has entered delegate
        await firstEnteredGate.Task;

        // Allow some time for all other 99 threads to hit TryAcquireAsync and receive conflict
        await Task.Delay(100);

        // Now release the winner to complete
        delegateHoldGate.SetResult();
        await Task.WhenAll(tasks);

        delegateInvocations.Should().Be(1, "The execution delegate must be invoked exactly once across 100 racing threads");
        results.Count.Should().Be(100);

        var executedCount = results.Count(r => r.Outcome == IdempotencyPipelineOutcome.Executed);
        var conflictCount = results.Count(r => r.Outcome == IdempotencyPipelineOutcome.InFlightConflict);

        executedCount.Should().Be(1, "Exactly one thread must execute successfully");
        conflictCount.Should().Be(99, "99 racing threads must receive InFlightConflict while the winner is executing");

        // Immediately following, 20 subsequent requests must all replay without executing delegate
        var replayResults = new List<IdempotencyPipelineResult>();
        for (int i = 0; i < 20; i++)
        {
            var replayRes = await _engine.ExecutePipelineAsync(
                tenantId,
                "orders",
                key,
                fingerprint,
                TimeSpan.FromSeconds(30),
                TimeSpan.FromDays(7),
                ctx =>
                {
                    Interlocked.Increment(ref delegateInvocations);
                    return Task.FromResult(new ExecutionResponse { StatusCode = 200 });
                });
            replayResults.Add(replayRes);
        }

        delegateInvocations.Should().Be(1, "Replay must never invoke delegate");
        replayResults.All(r => r.Outcome == IdempotencyPipelineOutcome.Replayed).Should().BeTrue();
        replayResults.All(r => r.IsReplay).Should().BeTrue();
    }

    #endregion

    #region Challenge 2: HTTP 204 Replay Behavior

    [Fact]
    public async Task Challenge2_Http204NullBodyReplay_WorksWithoutNRE_AndDoesNotAcquireLease()
    {
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("http-204-key");
        var fingerprint = "fp-204";

        var initialResult = await _engine.ExecutePipelineAsync(
            tenantId,
            "delete-resource",
            key,
            fingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx => Task.FromResult(new ExecutionResponse
            {
                StatusCode = 204,
                Headers = new Dictionary<string, string[]> { ["X-Deleted"] = ["true"] },
                Body = ReadOnlyMemory<byte>.Empty
            }));

        initialResult.Outcome.Should().Be(IdempotencyPipelineOutcome.Executed);
        initialResult.StatusCode.Should().Be(204);
        initialResult.Body.IsEmpty.Should().BeTrue();

        // Replay via custom store that explicitly returns ClaimResultStatus.CompletedReplay with null CachedResponse
        var mockNullCachedStore = new MockCompletedWithNullCachedStore();
        var nullEngine = new IdempotencyEngine(mockNullCachedStore, _policy, _serializer, _accessor, NullLogger<IdempotencyEngine>.Instance);

        var nullCachedResult = await nullEngine.ExecutePipelineAsync(
            tenantId,
            "delete-resource",
            key,
            fingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx => throw new InvalidOperationException("Should never be called on replay"));

        nullCachedResult.Outcome.Should().Be(IdempotencyPipelineOutcome.Replayed);
        nullCachedResult.IsReplay.Should().BeTrue();
        nullCachedResult.Body.IsEmpty.Should().BeTrue();
        nullCachedResult.Headers.Should().NotBeNull();
        mockNullCachedStore.MarkCompletedCalled.Should().BeFalse("Replay must never attempt to mark completed or acquire lease");
        mockNullCachedStore.MarkFailedCalled.Should().BeFalse();
    }

    #endregion

    #region Challenge 3: Lease Expiration on MarkCompletedAsync

    [Fact]
    public async Task Challenge3_LeaseExpiredOnMarkCompleted_ThrowsIdempotencyLeaseExpiredException_AndCleansAccessor()
    {
        var mockFailingStore = new MockFailingMarkCompletedStore();
        var engine = new IdempotencyEngine(mockFailingStore, _policy, _serializer, _accessor, NullLogger<IdempotencyEngine>.Instance);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("expired-lease-key");
        var fingerprint = "fp-expired";

        var act = () => engine.ExecutePipelineAsync(
            tenantId,
            "orders",
            key,
            fingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx => Task.FromResult(new ExecutionResponse
            {
                StatusCode = 200,
                Headers = new Dictionary<string, string[]>(),
                Body = new byte[] { 42 }
            }));

        var ex = await act.Should().ThrowAsync<IdempotencyLeaseExpiredException>();
        ex.Which.Key.Should().Be("expired-lease-key");

        // Assert ambient context is cleaned up
        _accessor.IdempotencyContext.Should().BeNull();
    }

    #endregion

    #region Challenge 4: Fault Handling & MarkFailedAsync

    [Fact]
    public async Task Challenge4_DelegateThrowsException_InvokesMarkFailedAsync_AndRethrowsOriginal()
    {
        var recordingStore = new RecordingStore();
        var engine = new IdempotencyEngine(recordingStore, _policy, _serializer, _accessor, NullLogger<IdempotencyEngine>.Instance);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("fault-handling-key");
        var fingerprint = "fp-fault";

        var expectedException = new InvalidOperationException("Fatal domain error");

        var act = () => engine.ExecutePipelineAsync(
            tenantId,
            "orders",
            key,
            fingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx => throw expectedException);

        var ex = await act.Should().ThrowAsync<InvalidOperationException>();
        ex.Which.Should().BeSameAs(expectedException);

        recordingStore.MarkFailedCallCount.Should().Be(1);
        recordingStore.LastFailedTenantId.Should().Be(tenantId);
        recordingStore.LastFailedScope.Should().Be("orders");
        recordingStore.LastFailedKey.Should().Be(key);
        recordingStore.LastFailedOwnerToken.Should().NotBeNull();
        recordingStore.LastFailedConcurrencyVersion.Should().NotBeNull();

        _accessor.IdempotencyContext.Should().BeNull();
    }

    [Fact]
    public async Task Challenge4_DelegateThrowsException_WhenMarkFailedAsyncAlsoThrows_RethrowsOriginalDelegateException()
    {
        var catastrophicStore = new MockMarkFailedThrowsStore();
        var engine = new IdempotencyEngine(catastrophicStore, _policy, _serializer, _accessor, NullLogger<IdempotencyEngine>.Instance);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("catastrophic-fault-key");
        var fingerprint = "fp-catastrophic";

        var businessException = new TimeoutException("Payment gateway timeout");

        var act = () => engine.ExecutePipelineAsync(
            tenantId,
            "orders",
            key,
            fingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx => throw businessException);

        var thrown = await act.Should().ThrowAsync<TimeoutException>();
        thrown.Which.Should().BeSameAs(businessException, "Database failure in MarkFailedAsync must NOT mask the original exception");

        _accessor.IdempotencyContext.Should().BeNull();
    }

    [Fact]
    public async Task Challenge4_NonCacheableStatusCode_CallsMarkFailedAsync_AndReturnsUncached()
    {
        var recordingStore = new RecordingStore();
        var engine = new IdempotencyEngine(recordingStore, _policy, _serializer, _accessor, NullLogger<IdempotencyEngine>.Instance);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("uncached-400-key");
        var fingerprint = "fp-400";

        var result = await engine.ExecutePipelineAsync(
            tenantId,
            "orders",
            key,
            fingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx => Task.FromResult(new ExecutionResponse
            {
                StatusCode = 400,
                Headers = new Dictionary<string, string[]>(),
                Body = System.Text.Encoding.UTF8.GetBytes("Bad Request")
            }));

        result.Outcome.Should().Be(IdempotencyPipelineOutcome.UncachedFailure);
        result.StatusCode.Should().Be(400);

        recordingStore.MarkFailedCallCount.Should().Be(1, "Non-cacheable status must free the lease via MarkFailedAsync");
        recordingStore.MarkCompletedCallCount.Should().Be(0);
        _accessor.IdempotencyContext.Should().BeNull();
    }

    [Fact]
    public async Task Challenge4_DelegateThrowsOperationCanceledException_CallsMarkFailedWithCancellationTokenNone()
    {
        var recordingStore = new RecordingStore();
        var engine = new IdempotencyEngine(recordingStore, _policy, _serializer, _accessor, NullLogger<IdempotencyEngine>.Instance);

        using var cts = new CancellationTokenSource();

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("cancel-key");
        var fingerprint = "fp-cancel";

        var act = () => engine.ExecutePipelineAsync(
            tenantId,
            "orders",
            key,
            fingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx =>
            {
                cts.Cancel(); // Cancel while executing
                throw new OperationCanceledException(cts.Token);
            },
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();

        recordingStore.MarkFailedCallCount.Should().Be(1, "MarkFailedAsync must be called with CancellationToken.None even when request is canceled");
        recordingStore.LastMarkFailedCancellationToken.IsCancellationRequested.Should().BeFalse(
            "CancellationToken passed to MarkFailedAsync must NOT be cancelled (CancellationToken.None)");
    }

    #endregion

    #region Mock / Spy Stores

    private sealed class MockCompletedWithNullCachedStore : IIdempotencyStore
    {
        public bool MarkCompletedCalled { get; private set; }
        public bool MarkFailedCalled { get; private set; }

        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.CompletedReplay, null, null, null, null));
        }

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            MarkCompletedCalled = true;
            return Task.FromResult(true);
        }

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default)
        {
            MarkFailedCalled = true;
            return Task.FromResult(true);
        }

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class MockFailingMarkCompletedStore : IIdempotencyStore
    {
        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null));
        }

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            // Simulates stolen lease
            return Task.FromResult(false);
        }

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class MockMarkFailedThrowsStore : IIdempotencyStore
    {
        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null));
        }

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("Catastrophic database connection failure during rollback");
        }

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class RecordingStore : IIdempotencyStore
    {
        private readonly InMemoryIdempotencyStore _inner = new();

        public int MarkFailedCallCount { get; private set; }
        public int MarkCompletedCallCount { get; private set; }
        public Guid? LastFailedTenantId { get; private set; }
        public string? LastFailedScope { get; private set; }
        public IdempotencyKey? LastFailedKey { get; private set; }
        public Guid? LastFailedOwnerToken { get; private set; }
        public int? LastFailedConcurrencyVersion { get; private set; }
        public CancellationToken LastMarkFailedCancellationToken { get; private set; }

        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            return _inner.TryAcquireAsync(tenantId, scope, key, fingerprint, leaseDuration, retentionDuration, cancellationToken);
        }

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            MarkCompletedCallCount++;
            return _inner.MarkCompletedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, statusCode, headers, responseBody, retentionDuration, cancellationToken);
        }

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default)
        {
            MarkFailedCallCount++;
            LastFailedTenantId = tenantId;
            LastFailedScope = scope;
            LastFailedKey = key;
            LastFailedOwnerToken = ownerToken;
            LastFailedConcurrencyVersion = concurrencyVersion;
            LastMarkFailedCancellationToken = cancellationToken;
            return _inner.MarkFailedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, cancellationToken);
        }

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default)
        {
            return _inner.CleanupExpiredRecordsAsync(utcNow, batchSize, cancellationToken);
        }
    }

    private sealed class TrackingContextAccessor : IIdempotencyContextAccessor
    {
        public IdempotencyContext? IdempotencyContext { get; set; }
    }

    #endregion
}
