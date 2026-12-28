// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Mediator;
using EricksonLopez.Idempotency.Testing;
using EricksonLopez.Mediator;
using Xunit;

namespace EricksonLopez.Idempotency.Mediator.Tests;

public sealed class FindingEco002MediatorAmbientContextTests
{
    private sealed record UserScopedCommand(
        IdempotencyKey IdempotencyKey,
        Guid TenantId,
        string? AuthenticatedSubject,
        string Data) : IIdempotentRequest;

    private readonly struct TestNext<T> : INext<T>
    {
        private readonly Func<ValueTask<T>> _func;
        public TestNext(Func<ValueTask<T>> func) => _func = func;
        public ValueTask<T> InvokeAsync() => _func();
    }

    [Fact]
    public async Task Handle_WithContextAccessor_PopulatesAmbientContextDuringExecution_AndClearsAfterwards()
    {
        var store = new InMemoryIdempotencyStore();
        var serializer = new SystemTextJsonIdempotencySerializer();
        var policy = new DefaultIdempotencyPolicy(new IdempotencyOptions());
        var contextAccessor = new AsyncLocalIdempotencyContextAccessor();

        var behavior = new IdempotencyPipelineBehavior<UserScopedCommand, string>(store, serializer, policy, contextAccessor);
        var tenant = Guid.NewGuid();
        var key = new IdempotencyKey("cmd-ambient-test");
        var command = new UserScopedCommand(key, tenant, "usr-alice", "payload");

        IdempotencyContext? capturedContext = null;

        var next = new TestNext<string>(() =>
        {
            capturedContext = contextAccessor.IdempotencyContext;
            return ValueTask.FromResult("OK");
        });

        var result = await behavior.Handle(command, next, CancellationToken.None);

        result.Should().Be("OK");
        capturedContext.Should().NotBeNull("IdempotencyContext must be populated inside handler execution");
        capturedContext!.Key.Should().Be(key);
        capturedContext.TenantId.Should().Be(tenant);
        capturedContext.Scope.Should().Be(ScopeHasher.Normalize(typeof(UserScopedCommand).FullName!));
        capturedContext.IsReplay.Should().BeFalse();

        contextAccessor.IdempotencyContext.Should().BeNull("Ambient context must be cleared after pipeline execution completes");
    }

    [Fact]
    public async Task Handle_WithDifferentAuthenticatedSubjects_ProducesDifferentFingerprints_PreventingCrossUserReplay()
    {
        var recordingStore = new FingerprintRecordingStore();
        var serializer = new SystemTextJsonIdempotencySerializer();
        var policy = new DefaultIdempotencyPolicy(new IdempotencyOptions());

        var behavior = new IdempotencyPipelineBehavior<UserScopedCommand, string>(recordingStore, serializer, policy);
        var tenant = Guid.NewGuid();
        var key = new IdempotencyKey("cmd-crossuser-test");

        var cmdAlice = new UserScopedCommand(key, tenant, "alice", "same-payload");
        var cmdBob = new UserScopedCommand(key, tenant, "bob", "same-payload");

        var next = new TestNext<string>(() => ValueTask.FromResult("Done"));

        await behavior.Handle(cmdAlice, next, CancellationToken.None);
        var fpAlice = recordingStore.LastFingerprint;

        await behavior.Handle(cmdBob, next, CancellationToken.None);
        var fpBob = recordingStore.LastFingerprint;

        fpAlice.Should().NotBeNull();
        fpBob.Should().NotBeNull();
        fpAlice.Should().NotBe(fpBob, "Commands from different authenticated subjects must produce different fingerprints (FINDING-SEC-002)");
    }

    [Fact]
    public async Task Handle_WhenMarkCompletedAsyncReturnsFalse_ThrowsIdempotencyLeaseExpiredException()
    {
        var stolenLeaseStore = new StolenLeaseStore();
        var serializer = new SystemTextJsonIdempotencySerializer();
        var policy = new DefaultIdempotencyPolicy(new IdempotencyOptions());

        var behavior = new IdempotencyPipelineBehavior<UserScopedCommand, string>(stolenLeaseStore, serializer, policy);
        var command = new UserScopedCommand(new IdempotencyKey("cmd-stolen"), Guid.NewGuid(), null, "payload");

        var next = new TestNext<string>(() => ValueTask.FromResult("Done"));

        var act = () => behavior.Handle(command, next, CancellationToken.None).AsTask();

        await act.Should().ThrowAsync<IdempotencyLeaseExpiredException>(
            "When MarkCompletedAsync returns false due to stolen lease, pipeline behavior must throw IdempotencyLeaseExpiredException (FINDING-CHAOS-004)");
    }

    private sealed class FingerprintRecordingStore : IIdempotencyStore
    {
        public string? LastFingerprint { get; private set; }

        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            LastFingerprint = fingerprint;
            return Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null));
        }

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class StolenLeaseStore : IIdempotencyStore
    {
        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null));

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            Task.FromResult(false); // Stolen lease!

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }
}
