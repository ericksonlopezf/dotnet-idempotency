// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;

namespace EricksonLopez.Idempotency.IntegrationTests;

internal static class ContainerStoreContractVerifier
{
    private static readonly IReadOnlyDictionary<string, string[]> DefaultHeaders =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Type"] = ["application/json"],
            ["X-Idempotency-Trace"] = ["container-verified"]
        };

    public static async Task VerifyCoreAndConcurrencyContractAsync(
        IIdempotencyStore store,
        bool supportsServerSideExpiredCleanup = true,
        bool expectsStaleReacquireIncrementedVersion = true)
    {
        var tenantId = Guid.NewGuid();
        const string scope = "container-orders";
        var key = new IdempotencyKey($"ord-{Guid.NewGuid():N}");
        const string fp = "fp-sha256-payload-v1";
        const string otherFp = "fp-sha256-payload-v2";

        // 1. Initial claim -> AcquiredNew
        var claim1 = await store.TryAcquireAsync(
            tenantId,
            scope,
            key,
            fp,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(10));

        claim1.IsAcquired.Should().BeTrue();
        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        claim1.OwnerToken.Should().NotBeNull();
        claim1.ConcurrencyVersion.Should().Be(1);

        // 2. Concurrent in-flight duplicate & fingerprint mismatch
        var inflight = await store.TryAcquireAsync(
            tenantId,
            scope,
            key,
            fp,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(10));
        inflight.Status.Should().Be(ClaimResultStatus.InFlightConflict);

        var mismatch = await store.TryAcquireAsync(
            tenantId,
            scope,
            key,
            otherFp,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(10));
        mismatch.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);

        // 3. Stale owner / version rejection on MarkCompletedAsync
        var wrongOwnerCompleted = await store.MarkCompletedAsync(
            tenantId,
            scope,
            key,
            Guid.NewGuid(),
            claim1.ConcurrencyVersion!.Value,
            200,
            DefaultHeaders,
            Encoding.UTF8.GetBytes("{\"bad\":true}"),
            TimeSpan.FromMinutes(10));
        wrongOwnerCompleted.Should().BeFalse();

        var wrongVersionCompleted = await store.MarkCompletedAsync(
            tenantId,
            scope,
            key,
            claim1.OwnerToken!.Value,
            claim1.ConcurrencyVersion.Value + 99,
            200,
            DefaultHeaders,
            Encoding.UTF8.GetBytes("{\"bad\":true}"),
            TimeSpan.FromMinutes(10));
        wrongVersionCompleted.Should().BeFalse();

        // 4. Valid MarkCompletedAsync + Replay
        var expectedBody = Encoding.UTF8.GetBytes("{\"orderId\":\"ord-123\",\"total\":49.95}");
        var completed = await store.MarkCompletedAsync(
            tenantId,
            scope,
            key,
            claim1.OwnerToken.Value,
            claim1.ConcurrencyVersion.Value,
            201,
            DefaultHeaders,
            expectedBody,
            TimeSpan.FromMinutes(10));
        completed.Should().BeTrue();

        var replay = await store.TryAcquireAsync(
            tenantId,
            scope,
            key,
            fp,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(10));
        replay.IsReplay.Should().BeTrue();
        replay.Status.Should().Be(ClaimResultStatus.CompletedReplay);
        replay.CachedResponse.Should().NotBeNull();
        replay.CachedResponse!.StatusCode.Should().Be(201);
        replay.CachedResponse.Body.ToArray().Should().Equal(expectedBody);
        replay.CachedResponse.Headers.Should().ContainKey("Content-Type");

        // 5. BC-006: Completed state is immutable — MarkFailedAsync must return false and preserve replay
        var demoteCompleted = await store.MarkFailedAsync(
            tenantId,
            scope,
            key,
            claim1.OwnerToken.Value,
            claim1.ConcurrencyVersion.Value);
        demoteCompleted.Should().BeFalse();

        var replayAfterFailedAttempt = await store.TryAcquireAsync(
            tenantId,
            scope,
            key,
            fp,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(10));
        replayAfterFailedAttempt.Status.Should().Be(ClaimResultStatus.CompletedReplay);
        replayAfterFailedAttempt.CachedResponse!.Body.ToArray().Should().Equal(expectedBody);

        // 6. High concurrency barrier race (12 concurrent workers -> strictly 1 winner)
        var raceKey = new IdempotencyKey($"race-{Guid.NewGuid():N}");
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = new Task<IdempotencyClaimResult>[12];
        for (var i = 0; i < tasks.Length; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                await startGate.Task;
                return await store.TryAcquireAsync(
                    tenantId,
                    scope,
                    raceKey,
                    fp,
                    TimeSpan.FromSeconds(30),
                    TimeSpan.FromMinutes(10));
            });
        }

        startGate.SetResult();
        var raceResults = await Task.WhenAll(tasks);
        raceResults.Should().ContainSingle(r => r.Status == ClaimResultStatus.AcquiredNew);
        raceResults.Should().HaveCount(12);
        foreach (var result in raceResults)
        {
            result.Status.Should().BeOneOf(ClaimResultStatus.AcquiredNew, ClaimResultStatus.InFlightConflict);
        }

        // 7. MarkFailedAsync allows immediate retry on new key (and bumps concurrency version)
        var failKey = new IdempotencyKey($"fail-{Guid.NewGuid():N}");
        var failClaim1 = await store.TryAcquireAsync(
            tenantId,
            scope,
            failKey,
            fp,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(10));
        failClaim1.IsAcquired.Should().BeTrue();

        var failed = await store.MarkFailedAsync(
            tenantId,
            scope,
            failKey,
            failClaim1.OwnerToken!.Value,
            failClaim1.ConcurrencyVersion!.Value);
        failed.Should().BeTrue();

        var retryClaim = await store.TryAcquireAsync(
            tenantId,
            scope,
            failKey,
            fp,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(10));
        retryClaim.IsAcquired.Should().BeTrue();
        retryClaim.OwnerToken.Should().NotBeNull();
        retryClaim.OwnerToken!.Value.Should().NotBe(failClaim1.OwnerToken.Value);
        retryClaim.ConcurrencyVersion.Should().BeGreaterThan(failClaim1.ConcurrencyVersion.Value);

        // 8. Zombie lease steal & stale completion rejection
        var zombieKey = new IdempotencyKey($"zombie-{Guid.NewGuid():N}");
        var zombieClaim = await store.TryAcquireAsync(
            tenantId,
            scope,
            zombieKey,
            fp,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromMinutes(10));
        zombieClaim.IsAcquired.Should().BeTrue();

        await Task.Delay(1400);

        var stealerClaim = await store.TryAcquireAsync(
            tenantId,
            scope,
            zombieKey,
            fp,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(10));
        stealerClaim.IsAcquired.Should().BeTrue();
        stealerClaim.OwnerToken.Should().NotBeNull();
        stealerClaim.OwnerToken!.Value.Should().NotBe(zombieClaim.OwnerToken!.Value);
        if (expectsStaleReacquireIncrementedVersion)
        {
            stealerClaim.Status.Should().Be(ClaimResultStatus.AcquiredStale);
            stealerClaim.ConcurrencyVersion.Should().BeGreaterThan(zombieClaim.ConcurrencyVersion!.Value);
        }

        // Original zombie attempts to complete -> must fail closed!
        var zombieCompleted = await store.MarkCompletedAsync(
            tenantId,
            scope,
            zombieKey,
            zombieClaim.OwnerToken!.Value,
            zombieClaim.ConcurrencyVersion!.Value,
            200,
            DefaultHeaders,
            Encoding.UTF8.GetBytes("{\"zombie\":true}"),
            TimeSpan.FromMinutes(10));
        zombieCompleted.Should().BeFalse();

        // Stealer completes -> succeeds
        var stealerCompleted = await store.MarkCompletedAsync(
            tenantId,
            scope,
            zombieKey,
            stealerClaim.OwnerToken!.Value,
            stealerClaim.ConcurrencyVersion!.Value,
            200,
            DefaultHeaders,
            Encoding.UTF8.GetBytes("{\"stealer\":true}"),
            TimeSpan.FromMinutes(10));
        stealerCompleted.Should().BeTrue();

        if (supportsServerSideExpiredCleanup)
        {
            // 9. Cleanup preserves active in-flight lease while purging expired completed record
            var activeKey = new IdempotencyKey($"active-{Guid.NewGuid():N}");
            var activeClaim = await store.TryAcquireAsync(
                tenantId,
                scope,
                activeKey,
                fp,
                TimeSpan.FromMinutes(5),
                TimeSpan.FromMinutes(5));
            activeClaim.IsAcquired.Should().BeTrue();

            var expiredKey = new IdempotencyKey($"exp-{Guid.NewGuid():N}");
            var expClaim = await store.TryAcquireAsync(
                tenantId,
                scope,
                expiredKey,
                fp,
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(1));
            expClaim.IsAcquired.Should().BeTrue();

            var expCompleted = await store.MarkCompletedAsync(
                tenantId,
                scope,
                expiredKey,
                expClaim.OwnerToken!.Value,
                expClaim.ConcurrencyVersion!.Value,
                200,
                DefaultHeaders,
                Encoding.UTF8.GetBytes("{}"),
                TimeSpan.FromSeconds(1));
            expCompleted.Should().BeTrue();

            await Task.Delay(1400);

            var purged = await store.CleanupExpiredRecordsAsync(DateTimeOffset.UtcNow.AddSeconds(1), 100);
            purged.Should().BeGreaterThanOrEqualTo(1);

            // Active key is still in-flight (not deleted by cleanup)
            var activeCheck = await store.TryAcquireAsync(
                tenantId,
                scope,
                activeKey,
                fp,
                TimeSpan.FromMinutes(5),
                TimeSpan.FromMinutes(5));
            activeCheck.Status.Should().Be(ClaimResultStatus.InFlightConflict);

            // Expired key was purged and can be freshly re-acquired
            var reacquired = await store.TryAcquireAsync(
                tenantId,
                scope,
                expiredKey,
                fp,
                TimeSpan.FromSeconds(30),
                TimeSpan.FromMinutes(5));
            reacquired.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        }
    }

    public static async Task VerifyTransactionalOutboxContractAsync(
        ITransactionalIdempotencyStore store,
        Func<CancellationToken, Task<DbConnection>> openConnectionAsync)
    {
        var tenantId = Guid.NewGuid();
        const string scope = "container-tx";
        var key = new IdempotencyKey($"tx-{Guid.NewGuid():N}");
        const string fp = "fp-tx-v1";

        var claim = await store.TryAcquireAsync(
            tenantId,
            scope,
            key,
            fp,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(10));
        claim.IsAcquired.Should().BeTrue();

        // 1. Rollback leaves record InFlight (not Completed)
        await using (var conn1 = await openConnectionAsync(CancellationToken.None))
        await using (var tx1 = await conn1.BeginTransactionAsync())
        {
            var marked = await store.MarkCompletedAsync(
                tenantId,
                scope,
                key,
                claim.OwnerToken!.Value,
                claim.ConcurrencyVersion!.Value,
                200,
                DefaultHeaders,
                Encoding.UTF8.GetBytes("{\"tx\":\"rolled-back\"}"),
                TimeSpan.FromMinutes(10),
                conn1,
                tx1);
            marked.Should().BeTrue();
            await tx1.RollbackAsync();
        }

        var checkAfterRollback = await store.TryAcquireAsync(
            tenantId,
            scope,
            key,
            fp,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(10));
        checkAfterRollback.Status.Should().Be(ClaimResultStatus.InFlightConflict);

        // 2. Commit atomically transitions to CompletedReplay
        var committedBytes = Encoding.UTF8.GetBytes("{\"tx\":\"committed\"}");
        await using (var conn2 = await openConnectionAsync(CancellationToken.None))
        await using (var tx2 = await conn2.BeginTransactionAsync())
        {
            var marked = await store.MarkCompletedAsync(
                tenantId,
                scope,
                key,
                claim.OwnerToken!.Value,
                claim.ConcurrencyVersion!.Value,
                202,
                DefaultHeaders,
                committedBytes,
                TimeSpan.FromMinutes(10),
                conn2,
                tx2);
            marked.Should().BeTrue();
            await tx2.CommitAsync();
        }

        var replay = await store.TryAcquireAsync(
            tenantId,
            scope,
            key,
            fp,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(10));
        replay.Status.Should().Be(ClaimResultStatus.CompletedReplay);
        replay.CachedResponse!.StatusCode.Should().Be(202);
        replay.CachedResponse.Body.ToArray().Should().Equal(committedBytes);
    }
}
