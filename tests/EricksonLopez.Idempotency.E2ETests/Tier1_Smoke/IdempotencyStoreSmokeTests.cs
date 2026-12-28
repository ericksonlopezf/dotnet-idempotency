// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Sqlite;
using EricksonLopez.Idempotency.Testing;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier1_Smoke;

public sealed class IdempotencyStoreSmokeTests
{
    private static readonly string[] SampleReceiptHeader = ["receipt-100"];

    public static IEnumerable<object[]> GetStores()
    {
        yield return new object[] { "InMemory", new Func<Task<(IIdempotencyStore Store, IDisposable? Cleanup)>>(() => Task.FromResult<(IIdempotencyStore, IDisposable?)>((new InMemoryIdempotencyStore(), null))) };
        yield return new object[] { "Sqlite", new Func<Task<(IIdempotencyStore Store, IDisposable? Cleanup)>>(async () =>
        {
            var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
            return (new SqliteIdempotencyStore(cs), conn);
        }) };
    }

    [Theory]
    [MemberData(nameof(GetStores))]
    public async Task TryAcquireAsync_NewKey_ReturnsAcquiredNew(string storeName, Func<Task<(IIdempotencyStore Store, IDisposable? Cleanup)>> storeFactory)
    {
        storeName.Should().BeOneOf("InMemory", "Sqlite");
        var (store, cleanup) = await storeFactory();
        using var _ = cleanup;

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("smoke-key-new");
        var claim = await store.TryAcquireAsync(tenantId, "smoke-scope", key, "fp-1", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));

        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew, $"Store {storeName} should return AcquiredNew for a fresh key");
        claim.IsAcquired.Should().BeTrue();
        claim.OwnerToken.Should().NotBeNull();
        claim.ConcurrencyVersion.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(GetStores))]
    public async Task MarkCompletedAsync_ThenTryAcquireAsync_ReturnsCompletedReplay(string storeName, Func<Task<(IIdempotencyStore Store, IDisposable? Cleanup)>> storeFactory)
    {
        storeName.Should().BeOneOf("InMemory", "Sqlite");
        var (store, cleanup) = await storeFactory();
        using var _ = cleanup;

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("smoke-key-complete");
        var claim = await store.TryAcquireAsync(tenantId, "smoke-scope", key, "fp-2", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));

        var headers = new Dictionary<string, string[]> { ["X-Receipt"] = SampleReceiptHeader };
        var body = Encoding.UTF8.GetBytes("{\"result\":\"ok\"}");

        var completed = await store.MarkCompletedAsync(
            tenantId,
            "smoke-scope",
            key,
            claim.OwnerToken!.Value,
            claim.ConcurrencyVersion!.Value,
            200,
            headers,
            body,
            TimeSpan.FromDays(7));

        completed.Should().BeTrue();

        var replayClaim = await store.TryAcquireAsync(tenantId, "smoke-scope", key, "fp-2", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        replayClaim.Status.Should().Be(ClaimResultStatus.CompletedReplay);
        replayClaim.CachedResponse.Should().NotBeNull();
        replayClaim.CachedResponse!.StatusCode.Should().Be(200);
        replayClaim.CachedResponse.Headers.Should().ContainKey("X-Receipt");
        Encoding.UTF8.GetString(replayClaim.CachedResponse.Body.Span).Should().Be("{\"result\":\"ok\"}");
    }

    [Theory]
    [MemberData(nameof(GetStores))]
    public async Task InFlightConflict_WhenAlreadyAcquiredAndUncompleted(string storeName, Func<Task<(IIdempotencyStore Store, IDisposable? Cleanup)>> storeFactory)
    {
        storeName.Should().BeOneOf("InMemory", "Sqlite");
        var (store, cleanup) = await storeFactory();
        using var _ = cleanup;

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("smoke-key-inflight");
        var claim1 = await store.TryAcquireAsync(tenantId, "smoke-scope", key, "fp-3", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        var claim2 = await store.TryAcquireAsync(tenantId, "smoke-scope", key, "fp-3", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim2.Status.Should().Be(ClaimResultStatus.InFlightConflict);
    }

    [Theory]
    [MemberData(nameof(GetStores))]
    public async Task MarkFailedAsync_AllowsSubsequentAcquire(string storeName, Func<Task<(IIdempotencyStore Store, IDisposable? Cleanup)>> storeFactory)
    {
        storeName.Should().BeOneOf("InMemory", "Sqlite");
        var (store, cleanup) = await storeFactory();
        using var _ = cleanup;

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("smoke-key-failed");
        var claim1 = await store.TryAcquireAsync(tenantId, "smoke-scope", key, "fp-4", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));

        var markedFailed = await store.MarkFailedAsync(tenantId, "smoke-scope", key, claim1.OwnerToken!.Value, claim1.ConcurrencyVersion!.Value);
        markedFailed.Should().BeTrue();

        var claim2 = await store.TryAcquireAsync(tenantId, "smoke-scope", key, "fp-4", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        // After failure, key can be reacquired
        claim2.IsAcquired.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(GetStores))]
    public async Task CleanupExpiredRecordsAsync_PurgesExpiredRetentionRecords(string storeName, Func<Task<(IIdempotencyStore Store, IDisposable? Cleanup)>> storeFactory)
    {
        storeName.Should().BeOneOf("InMemory", "Sqlite");
        var (store, cleanup) = await storeFactory();
        using var _ = cleanup;

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("smoke-key-cleanup");
        var claim = await store.TryAcquireAsync(tenantId, "smoke-scope", key, "fp-5", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        await store.MarkCompletedAsync(
            tenantId,
            "smoke-scope",
            key,
            claim.OwnerToken!.Value,
            claim.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromSeconds(1));

        // Wait or cleanup with future timestamp
        var deletedCount = await store.CleanupExpiredRecordsAsync(DateTimeOffset.UtcNow.AddMinutes(5), 100);
        deletedCount.Should().BeGreaterThanOrEqualTo(1);
    }
}
