// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Sqlite;
using EricksonLopez.Idempotency.Testing;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier2_Boundaries;

public sealed class StoreBoundaryStressTests
{
    [Theory]
    [InlineData("InMemory")]
    [InlineData("Sqlite")]
    public async Task StoreBoundary_LeaseExpiration_AllowsNewWorkerToSteal(string storeType)
    {
        IIdempotencyStore store;
        IDisposable? cleanup = null;

        if (storeType == "InMemory")
        {
            store = new InMemoryIdempotencyStore();
        }
        else
        {
            var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
            store = new SqliteIdempotencyStore(cs);
            cleanup = conn;
        }

        using var _ = cleanup;

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey($"bnd-lease-{storeType}-{Guid.NewGuid():N}");
        var scope = "/bnd/lease";
        var fp = "fp-lease-test";

        // Claim 1 with very short lease
        var claim1 = await store.TryAcquireAsync(
            tenantId,
            scope,
            key,
            fp,
            TimeSpan.FromMilliseconds(50),
            TimeSpan.FromDays(7));

        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        // Wait for lease to expire
        await Task.Delay(150);

        // Claim 2 by another worker steals the lease
        var claim2 = await store.TryAcquireAsync(
            tenantId,
            scope,
            key,
            fp,
            TimeSpan.FromMinutes(2),
            TimeSpan.FromDays(7));

        claim2.Status.Should().Be(ClaimResultStatus.AcquiredStale);
        claim1.OwnerToken.Should().NotBeNull();
        claim2.OwnerToken!.Value.Should().NotBe(claim1.OwnerToken!.Value);
        claim2.ConcurrencyVersion.Should().BeGreaterThan(claim1.ConcurrencyVersion!.Value);

        // Stale owner 1 cannot mark completed
        var staleCompleted = await store.MarkCompletedAsync(
            tenantId,
            scope,
            key,
            claim1.OwnerToken!.Value,
            claim1.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromDays(7));

        staleCompleted.Should().BeFalse("Stale owner must not be allowed to mark record completed");

        // Stale owner 1 cannot mark failed
        var staleFailed = await store.MarkFailedAsync(
            tenantId,
            scope,
            key,
            claim1.OwnerToken!.Value,
            claim1.ConcurrencyVersion!.Value);

        staleFailed.Should().BeFalse("Stale owner must not be allowed to mark record failed");

        // New owner 2 CAN mark completed
        var validCompleted = await store.MarkCompletedAsync(
            tenantId,
            scope,
            key,
            claim2.OwnerToken!.Value,
            claim2.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromDays(7));

        validCompleted.Should().BeTrue();
    }

    [Theory]
    [InlineData("InMemory")]
    [InlineData("Sqlite")]
    public async Task StoreBoundary_CleanupBatchSize_PurgesOnlyExpiredRecords(string storeType)
    {
        IIdempotencyStore store;
        IDisposable? cleanup = null;

        if (storeType == "InMemory")
        {
            store = new InMemoryIdempotencyStore();
        }
        else
        {
            var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
            store = new SqliteIdempotencyStore(cs);
            cleanup = conn;
        }

        using var _ = cleanup;

        var tenantId = Guid.NewGuid();
        var scope = "/bnd/cleanup";

        // Insert 3 records with expired retention
        for (int i = 0; i < 3; i++)
        {
            var key = new IdempotencyKey($"expired-key-{i}-{Guid.NewGuid():N}");
            var claim = await store.TryAcquireAsync(
                tenantId,
                scope,
                key,
                "fp-clean",
                TimeSpan.FromMinutes(1),
                TimeSpan.FromMilliseconds(1)); // Extremely short retention

            await Task.Delay(20);

            await store.MarkCompletedAsync(
                tenantId,
                scope,
                key,
                claim.OwnerToken!.Value,
                claim.ConcurrencyVersion!.Value,
                200,
                new Dictionary<string, string[]>(),
                Array.Empty<byte>(),
                TimeSpan.FromMilliseconds(1));
        }

        // Insert 1 record with long retention (not expired)
        var validKey = new IdempotencyKey($"valid-key-{Guid.NewGuid():N}");
        var validClaim = await store.TryAcquireAsync(
            tenantId,
            scope,
            validKey,
            "fp-clean",
            TimeSpan.FromMinutes(1),
            TimeSpan.FromDays(30));

        await store.MarkCompletedAsync(
            tenantId,
            scope,
            validKey,
            validClaim.OwnerToken!.Value,
            validClaim.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromDays(30));

        await Task.Delay(50);

        // Run cleanup with batch size 10
        var purged = await store.CleanupExpiredRecordsAsync(DateTimeOffset.UtcNow, 10);
        purged.Should().BeGreaterThanOrEqualTo(3);

        // Valid record must still exist and be replayable
        var replay = await store.TryAcquireAsync(
            tenantId,
            scope,
            validKey,
            "fp-clean",
            TimeSpan.FromMinutes(1),
            TimeSpan.FromDays(30));

        replay.Status.Should().Be(ClaimResultStatus.CompletedReplay);
    }

    [Theory]
    [InlineData(1024)]       // 1 KB
    [InlineData(65536)]      // 64 KB
    [InlineData(262144)]     // 256 KB
    public async Task StoreBoundary_LargeResponseBody_PersistedAndRetrievedIntact(int payloadSize)
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey($"large-body-{payloadSize}");
        var scope = "/bnd/payload";
        var fp = "fp-large";

        var largeBytes = new byte[payloadSize];
        RandomNumberGenerator.Fill(largeBytes);

        var claim = await store.TryAcquireAsync(
            tenantId,
            scope,
            key,
            fp,
            TimeSpan.FromMinutes(2),
            TimeSpan.FromDays(7));

        var headers = new Dictionary<string, string[]>
        {
            ["Content-Type"] = new[] { "application/octet-stream" },
            ["X-Payload-Size"] = new[] { payloadSize.ToString() }
        };

        var completed = await store.MarkCompletedAsync(
            tenantId,
            scope,
            key,
            claim.OwnerToken!.Value,
            claim.ConcurrencyVersion!.Value,
            200,
            headers,
            largeBytes,
            TimeSpan.FromDays(7));

        completed.Should().BeTrue();

        var replay = await store.TryAcquireAsync(
            tenantId,
            scope,
            key,
            fp,
            TimeSpan.FromMinutes(2),
            TimeSpan.FromDays(7));

        replay.Status.Should().Be(ClaimResultStatus.CompletedReplay);
        replay.CachedResponse.Should().NotBeNull();
        replay.CachedResponse!.Body.Length.Should().Be(payloadSize);
        replay.CachedResponse.Body.ToArray().Should().BeEquivalentTo(largeBytes);
    }

    [Fact]
    public async Task StoreBoundary_TenTenants_SharingSameKey_RemainCompletelyPartitioned()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);

        var sharedKey = new IdempotencyKey("multi-tenant-boundary-key");
        var scope = "/bnd/tenants";

        var tenantIds = new List<Guid>();
        for (int i = 0; i < 10; i++)
        {
            tenantIds.Add(Guid.NewGuid());
        }

        // Each tenant acquires independently
        for (int i = 0; i < tenantIds.Count; i++)
        {
            var tenantId = tenantIds[i];
            var fp = $"fp-tenant-{i}";

            var claim = await store.TryAcquireAsync(
                tenantId,
                scope,
                sharedKey,
                fp,
                TimeSpan.FromMinutes(2),
                TimeSpan.FromDays(7));

            claim.Status.Should().Be(ClaimResultStatus.AcquiredNew, $"Tenant {i} must acquire new even though key is shared");

            var body = Encoding.UTF8.GetBytes($"Payload-Tenant-{i}");
            var ok = await store.MarkCompletedAsync(
                tenantId,
                scope,
                sharedKey,
                claim.OwnerToken!.Value,
                claim.ConcurrencyVersion!.Value,
                200,
                new Dictionary<string, string[]>(),
                body,
                TimeSpan.FromDays(7));

            ok.Should().BeTrue();
        }

        // Verify each tenant receives ONLY its own response
        for (int i = 0; i < tenantIds.Count; i++)
        {
            var tenantId = tenantIds[i];
            var fp = $"fp-tenant-{i}";

            var replay = await store.TryAcquireAsync(
                tenantId,
                scope,
                sharedKey,
                fp,
                TimeSpan.FromMinutes(2),
                TimeSpan.FromDays(7));

            replay.Status.Should().Be(ClaimResultStatus.CompletedReplay);
            var bodyString = Encoding.UTF8.GetString(replay.CachedResponse!.Body.Span);
            bodyString.Should().Be($"Payload-Tenant-{i}");
        }
    }
}
