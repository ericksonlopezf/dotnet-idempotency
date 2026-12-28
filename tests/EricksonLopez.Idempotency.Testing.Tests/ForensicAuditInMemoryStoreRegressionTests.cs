// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Idempotency.Testing.Tests;

public sealed class ForensicAuditInMemoryStoreRegressionTests
{
    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    [Fact]
    public async Task TryAcquireAsync_WithColonDelimiterInScopeAndKey_DoesNotCollide()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();

        var claim1 = await store.TryAcquireAsync(
            tenantId,
            scope: "a:b",
            key: new IdempotencyKey("c"),
            fingerprint: "fp-1",
            leaseDuration: TimeSpan.FromMinutes(5),
            retentionDuration: TimeSpan.FromHours(1));

        var claim2 = await store.TryAcquireAsync(
            tenantId,
            scope: "a",
            key: new IdempotencyKey("b:c"),
            fingerprint: "fp-2",
            leaseDuration: TimeSpan.FromMinutes(5),
            retentionDuration: TimeSpan.FromHours(1));

        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        claim2.Status.Should().Be(ClaimResultStatus.AcquiredNew, "Composite tuples ('a:b','c') and ('a','b:c') must never collide");
    }

    [Fact]
    public async Task TryAcquireAsync_WhenRecordFailedOrLeaseExpiredWithinRetention_RejectsPayloadHijacking_AndAllowsSameFingerprintRecovery()
    {
        var fakeTime = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-01T00:00:00Z"));
        var store = new InMemoryIdempotencyStore(fakeTime);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-failed-anti-hijack");

        var claim1 = await store.TryAcquireAsync(tenantId, "payments", key, "fp-legit-payload", TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));
        await store.MarkFailedAsync(tenantId, "payments", key, claim1.OwnerToken!.Value, claim1.ConcurrencyVersion!.Value);

        var hijackAttempt = await store.TryAcquireAsync(tenantId, "payments", key, "fp-attacker-payload", TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));
        hijackAttempt.Status.Should().Be(ClaimResultStatus.FingerprintMismatch, "INV-04 / TR-10: Failed records within retention must reject payload substitution");

        var legitRetry = await store.TryAcquireAsync(tenantId, "payments", key, "fp-legit-payload", TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));
        legitRetry.Status.Should().Be(ClaimResultStatus.AcquiredStale);
        legitRetry.ConcurrencyVersion.Should().Be(2);

        // Also verify expired Processing lease within retention rejects tampered fingerprint (TR-05 / Feature 16)
        var crashedKey = new IdempotencyKey("k-crashed-anti-hijack");
        await store.TryAcquireAsync(tenantId, "payments", crashedKey, "fp-legitimate", TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));
        fakeTime.Advance(TimeSpan.FromSeconds(31));

        var tamperOnExpiredLease = await store.TryAcquireAsync(tenantId, "payments", crashedKey, "fp-attacker", TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));
        tamperOnExpiredLease.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);

        var legitSteal = await store.TryAcquireAsync(tenantId, "payments", crashedKey, "fp-legitimate", TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));
        legitSteal.Status.Should().Be(ClaimResultStatus.AcquiredStale);
        legitSteal.ConcurrencyVersion.Should().Be(2);
    }

    [Fact]
    public async Task TryAcquireAsync_ExactRetentionBoundary_EnforcesInclusiveReplayAndMismatchBeforeExpiringOneTickLater()
    {
        var fakeTime = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-01T00:00:00Z"));
        var store = new InMemoryIdempotencyStore(fakeTime);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-retention-exact-boundary");
        var retention = TimeSpan.FromMinutes(5);

        var claim1 = await store.TryAcquireAsync(tenantId, "orders", key, "fp-1", TimeSpan.FromSeconds(10), retention);
        await store.MarkCompletedAsync(
            tenantId,
            "orders",
            key,
            claim1.OwnerToken!.Value,
            claim1.ConcurrencyVersion!.Value,
            201,
            new Dictionary<string, string[]>(),
            new byte[] { 1, 2, 3 },
            retention);

        // Advance to exact retention expiration instant (now == RetentionExpiresAtUtc)
        fakeTime.Advance(retention);

        var mismatchAtExactBoundary = await store.TryAcquireAsync(tenantId, "orders", key, "fp-tampered", TimeSpan.FromSeconds(10), retention);
        mismatchAtExactBoundary.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);

        var replayAtExactBoundary = await store.TryAcquireAsync(tenantId, "orders", key, "fp-1", TimeSpan.FromSeconds(10), retention);
        replayAtExactBoundary.Status.Should().Be(ClaimResultStatus.CompletedReplay);

        // Advance 1 tick past retention expiration (now > RetentionExpiresAtUtc)
        fakeTime.Advance(TimeSpan.FromTicks(1));

        var claimAfterRetention = await store.TryAcquireAsync(tenantId, "orders", key, "fp-2", TimeSpan.FromSeconds(10), retention);
        claimAfterRetention.Status.Should().Be(ClaimResultStatus.AcquiredStale, "Expired Completed record must not replay stale payload after RetentionDuration");
        claimAfterRetention.ConcurrencyVersion.Should().Be(2);
    }

    [Fact]
    public async Task MarkCompletedAsync_CallerMutation_DefensivelyClonesHeadersAndReplayBodies()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-immutable-completed");

        var claim = await store.TryAcquireAsync(tenantId, "orders", key, "fp-imm", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        var headerArray = new[] { "original-val" };
        var mutableHeaders = new Dictionary<string, string[]>
        {
            ["X-Custom"] = headerArray,
            ["X-Null"] = null!,
            ["X-Empty"] = []
        };
        var mutableBody = new byte[] { 0x10, 0x20, 0x30 };

        await store.MarkCompletedAsync(
            tenantId,
            "orders",
            key,
            claim.OwnerToken!.Value,
            claim.ConcurrencyVersion!.Value,
            200,
            mutableHeaders,
            mutableBody,
            TimeSpan.FromHours(1));

        // Mutate caller buffers after completion
        headerArray[0] = "corrupted-val";
        mutableHeaders["X-Injected"] = ["evil"];
        mutableBody[0] = 0xFF;

        var replay1 = await store.TryAcquireAsync(tenantId, "orders", key, "fp-imm", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        replay1.Status.Should().Be(ClaimResultStatus.CompletedReplay);
        replay1.CachedResponse!.Headers.Should().NotContainKey("X-Injected");
        replay1.CachedResponse.Headers["X-Custom"][0].Should().Be("original-val");
        replay1.CachedResponse.Headers["X-Null"].Should().BeEmpty();
        replay1.CachedResponse.Headers["X-Empty"].Should().BeEmpty();
        replay1.CachedResponse.Body.ToArray()[0].Should().Be(0x10);

        // Mutate underlying array of replay1's ReadOnlyMemory<byte> and verify replay2 remains uncorrupted
        if (MemoryMarshal.TryGetArray(replay1.CachedResponse.Body, out var segment) && segment.Array is not null)
        {
            segment.Array[segment.Offset] = 0xEE;
        }

        var replay2 = await store.TryAcquireAsync(tenantId, "orders", key, "fp-imm", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        replay2.CachedResponse!.Body.ToArray()[0].Should().Be(0x10);
    }

    [Fact]
    public async Task CleanupExpiredRecordsAsync_MixedLifecycles_HandlesBoundariesAndProtectsActiveLeases()
    {
        var start = DateTimeOffset.Parse("2026-06-01T00:00:00Z");
        var fakeTime = new ManualTimeProvider(start);
        var store = new InMemoryIdempotencyStore(fakeTime);
        var tenantId = Guid.NewGuid();

        // 1. Active Processing record: Lease = 10 min, Retention = 1 min
        var activeKey = new IdempotencyKey("k-active-inflight");
        await store.TryAcquireAsync(tenantId, "orders", activeKey, "fp-active", TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(1));

        // 2. Completed record whose initial Lease (2 hours) is STILL in the future when its short Retention (1 min) expires
        var completedLongLeaseKey = new IdempotencyKey("k-completed-long-lease");
        var cClaim = await store.TryAcquireAsync(tenantId, "orders", completedLongLeaseKey, "fp-comp", TimeSpan.FromHours(2), TimeSpan.FromMinutes(1));
        await store.MarkCompletedAsync(
            tenantId,
            "orders",
            completedLongLeaseKey,
            cClaim.OwnerToken!.Value,
            cClaim.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            ReadOnlyMemory<byte>.Empty,
            TimeSpan.FromMinutes(1));

        fakeTime.Advance(TimeSpan.FromMinutes(2));

        // Non-positive batch sizes must purge 0 records
        (await store.CleanupExpiredRecordsAsync(fakeTime.GetUtcNow(), 0)).Should().Be(0);
        (await store.CleanupExpiredRecordsAsync(fakeTime.GetUtcNow(), -5)).Should().Be(0);

        // At t = +2 min: Completed record must be purged even though its initial 2h lease timestamp > utcNow,
        // while active Processing record (lease = +10 min) must NOT be purged!
        var deletedAt2Min = await store.CleanupExpiredRecordsAsync(fakeTime.GetUtcNow(), 100);
        deletedAt2Min.Should().Be(1);

        // At exact lease boundary t = +10 min (LeaseExpiresAtUtc == utcNow): active Processing record is still protected (>=)
        var exactLeaseExpiry = start.AddMinutes(10);
        (await store.CleanupExpiredRecordsAsync(exactLeaseExpiry, 100)).Should().Be(0);

        // At 1 tick past lease expiry (LeaseExpiresAtUtc < utcNow): abandoned Processing record with expired retention is purged
        (await store.CleanupExpiredRecordsAsync(exactLeaseExpiry.AddTicks(1), 100)).Should().Be(1);
    }
}
