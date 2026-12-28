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

namespace EricksonLopez.Idempotency.E2ETests.Tier1_Smoke;

public sealed class AdoNetRelationalContractTests
{
    private static async Task<(IIdempotencyStore Store, IDisposable? Cleanup)> CreateStoreAsync(string storeType)
    {
        if (storeType == "InMemory")
        {
            return (new InMemoryIdempotencyStore(), null);
        }

        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        return (new SqliteIdempotencyStore(cs), conn);
    }

    [Theory]
    [InlineData("InMemory")]
    [InlineData("Sqlite")]
    public async Task StoreContract_TryAcquireNew_ReturnsAcquiredNewWithValidTokens(string storeType)
    {
        var (store, cleanup) = await CreateStoreAsync(storeType);
        using var _ = cleanup;

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey($"contract-new-{storeType}-{Guid.NewGuid():N}");
        var scope = "/contract/new";
        var fp = "fp-contract-1";

        var claim = await store.TryAcquireAsync(tenantId, scope, key, fp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));

        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        claim.OwnerToken.Should().NotBeNull();
        claim.ConcurrencyVersion.Should().Be(1);
        claim.CachedResponse.Should().BeNull();
    }

    [Theory]
    [InlineData("InMemory")]
    [InlineData("Sqlite")]
    public async Task StoreContract_MarkCompletedThenReacquire_ReturnsCompletedReplayWithData(string storeType)
    {
        var (store, cleanup) = await CreateStoreAsync(storeType);
        using var _ = cleanup;

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey($"contract-replay-{storeType}-{Guid.NewGuid():N}");
        var scope = "/contract/replay";
        var fp = "fp-contract-replay";

        var claim = await store.TryAcquireAsync(tenantId, scope, key, fp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        var headers = new Dictionary<string, string[]>
        {
            ["Content-Type"] = new[] { "application/json" },
            ["X-Custom-Contract"] = new[] { "contract-verified" }
        };
        var body = Encoding.UTF8.GetBytes("{\"contract\":\"verified\"}");

        var completed = await store.MarkCompletedAsync(
            tenantId,
            scope,
            key,
            claim.OwnerToken!.Value,
            claim.ConcurrencyVersion!.Value,
            201,
            headers,
            body,
            TimeSpan.FromDays(7));

        completed.Should().BeTrue();

        var replay = await store.TryAcquireAsync(tenantId, scope, key, fp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        replay.Status.Should().Be(ClaimResultStatus.CompletedReplay);
        replay.CachedResponse.Should().NotBeNull();
        replay.CachedResponse!.StatusCode.Should().Be(201);
        replay.CachedResponse.Headers.Should().ContainKey("X-Custom-Contract");
        Encoding.UTF8.GetString(replay.CachedResponse.Body.Span).Should().Be("{\"contract\":\"verified\"}");
    }

    [Theory]
    [InlineData("InMemory")]
    [InlineData("Sqlite")]
    public async Task StoreContract_InFlightSecondAcquire_ReturnsInFlightConflict(string storeType)
    {
        var (store, cleanup) = await CreateStoreAsync(storeType);
        using var _ = cleanup;

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey($"contract-flight-{storeType}-{Guid.NewGuid():N}");
        var scope = "/contract/flight";
        var fp = "fp-flight";

        var claim1 = await store.TryAcquireAsync(tenantId, scope, key, fp, TimeSpan.FromMinutes(5), TimeSpan.FromDays(7));
        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        var claim2 = await store.TryAcquireAsync(tenantId, scope, key, fp, TimeSpan.FromMinutes(5), TimeSpan.FromDays(7));
        claim2.Status.Should().Be(ClaimResultStatus.InFlightConflict);
    }

    [Theory]
    [InlineData("InMemory")]
    [InlineData("Sqlite")]
    public async Task StoreContract_AlteredFingerprint_ReturnsFingerprintMismatch(string storeType)
    {
        var (store, cleanup) = await CreateStoreAsync(storeType);
        using var _ = cleanup;

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey($"contract-fp-{storeType}-{Guid.NewGuid():N}");
        var scope = "/contract/fp";

        var claim1 = await store.TryAcquireAsync(tenantId, scope, key, "fp-original", TimeSpan.FromMinutes(5), TimeSpan.FromDays(7));
        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        var claim2 = await store.TryAcquireAsync(tenantId, scope, key, "fp-tampered", TimeSpan.FromMinutes(5), TimeSpan.FromDays(7));
        claim2.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);
    }

    [Theory]
    [InlineData("InMemory")]
    [InlineData("Sqlite")]
    public async Task StoreContract_MarkFailed_AllowsImmediateReacquire(string storeType)
    {
        var (store, cleanup) = await CreateStoreAsync(storeType);
        using var _ = cleanup;

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey($"contract-fail-{storeType}-{Guid.NewGuid():N}");
        var scope = "/contract/fail";
        var fp = "fp-retry";

        var claim1 = await store.TryAcquireAsync(tenantId, scope, key, fp, TimeSpan.FromMinutes(5), TimeSpan.FromDays(7));
        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        var failed = await store.MarkFailedAsync(tenantId, scope, key, claim1.OwnerToken!.Value, claim1.ConcurrencyVersion!.Value);
        failed.Should().BeTrue();

        var reacquire = await store.TryAcquireAsync(tenantId, scope, key, fp, TimeSpan.FromMinutes(5), TimeSpan.FromDays(7));
        reacquire.Status.Should().BeOneOf(ClaimResultStatus.AcquiredNew, ClaimResultStatus.AcquiredStale);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(25)]
    [InlineData(50)]
    public async Task StoreContract_CleanupBatchSizes_ExecutesCleanly(int batchSize)
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);

        var count = await store.CleanupExpiredRecordsAsync(DateTimeOffset.UtcNow, batchSize);
        count.Should().BeGreaterThanOrEqualTo(0);
    }
}
