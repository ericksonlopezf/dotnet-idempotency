// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Sqlite;
using EricksonLopez.Idempotency.Testing;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier2_Boundaries;

public sealed class IdempotencyLifecycleBoundaryTests
{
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
    public async Task StaleLease_CanBeStolen_BySecondAcquisition(string storeName, Func<Task<(IIdempotencyStore Store, IDisposable? Cleanup)>> storeFactory)
    {
        storeName.Should().BeOneOf("InMemory", "Sqlite");
        var (store, cleanup) = await storeFactory();
        using var _ = cleanup;

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("lifecycle-stale-1");
        var fingerprint = "fp-stale";

        // Acquire with short lease (200 milliseconds)
        var claim1 = await store.TryAcquireAsync(tenantId, "scope-lifecycle", key, fingerprint, TimeSpan.FromMilliseconds(200), TimeSpan.FromDays(7));
        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        claim1.ConcurrencyVersion.Should().Be(1);

        // Sleep to let lease expire
        await Task.Delay(300);

        // Second acquisition steals stale lease
        var claim2 = await store.TryAcquireAsync(tenantId, "scope-lifecycle", key, fingerprint, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim2.Status.Should().Be(ClaimResultStatus.AcquiredStale, $"Store {storeName} should allow stealing expired lease");
        claim2.ConcurrencyVersion.Should().BeGreaterThan(claim1.ConcurrencyVersion!.Value);
        claim2.OwnerToken!.Value.Should().NotBe(claim1.OwnerToken!.Value);
    }

    [Theory]
    [MemberData(nameof(GetStores))]
    public async Task StaleOwnerToken_CannotComplete_AfterLeaseStolen(string storeName, Func<Task<(IIdempotencyStore Store, IDisposable? Cleanup)>> storeFactory)
    {
        storeName.Should().BeOneOf("InMemory", "Sqlite");
        var (store, cleanup) = await storeFactory();
        using var _ = cleanup;

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("lifecycle-stale-2");
        var fingerprint = "fp-stale-2";

        var claim1 = await store.TryAcquireAsync(tenantId, "scope-lifecycle", key, fingerprint, TimeSpan.FromMilliseconds(200), TimeSpan.FromDays(7));
        await Task.Delay(300);

        var claim2 = await store.TryAcquireAsync(tenantId, "scope-lifecycle", key, fingerprint, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim2.Status.Should().Be(ClaimResultStatus.AcquiredStale);

        // Original owner attempts to complete using stale token and old version
        var originalComplete = await store.MarkCompletedAsync(
            tenantId,
            "scope-lifecycle",
            key,
            claim1.OwnerToken!.Value,
            claim1.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromDays(7));

        originalComplete.Should().BeFalse($"Original owner must be rejected after lease is stolen in store {storeName}");

        // Stolen lease owner can complete successfully
        var stolenComplete = await store.MarkCompletedAsync(
            tenantId,
            "scope-lifecycle",
            key,
            claim2.OwnerToken!.Value,
            claim2.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromDays(7));

        stolenComplete.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(GetStores))]
    public async Task MarkCompletedAsync_WhenKeyNeverAcquired_ReturnsFalse(string storeName, Func<Task<(IIdempotencyStore Store, IDisposable? Cleanup)>> storeFactory)
    {
        storeName.Should().BeOneOf("InMemory", "Sqlite");
        var (store, cleanup) = await storeFactory();
        using var _ = cleanup;

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("lifecycle-never-acquired");

        var completed = await store.MarkCompletedAsync(
            tenantId,
            "scope-lifecycle",
            key,
            Guid.NewGuid(),
            1,
            200,
            new Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromDays(7));

        completed.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(GetStores))]
    public async Task MarkFailedAsync_WithWrongOwnerToken_ReturnsFalse(string storeName, Func<Task<(IIdempotencyStore Store, IDisposable? Cleanup)>> storeFactory)
    {
        storeName.Should().BeOneOf("InMemory", "Sqlite");
        var (store, cleanup) = await storeFactory();
        using var _ = cleanup;

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("lifecycle-wrong-owner");
        var claim = await store.TryAcquireAsync(tenantId, "scope-lifecycle", key, "fp", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));

        var failed = await store.MarkFailedAsync(
            tenantId,
            "scope-lifecycle",
            key,
            Guid.NewGuid(), // Invalid owner token
            claim.ConcurrencyVersion!.Value);

        failed.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(GetStores))]
    public async Task MarkCompletedAsync_WithWrongConcurrencyVersion_ReturnsFalse(string storeName, Func<Task<(IIdempotencyStore Store, IDisposable? Cleanup)>> storeFactory)
    {
        storeName.Should().BeOneOf("InMemory", "Sqlite");
        var (store, cleanup) = await storeFactory();
        using var _ = cleanup;

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("lifecycle-wrong-version");
        var claim = await store.TryAcquireAsync(tenantId, "scope-lifecycle", key, "fp", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));

        var completed = await store.MarkCompletedAsync(
            tenantId,
            "scope-lifecycle",
            key,
            claim.OwnerToken!.Value,
            999, // Mismatched concurrency version
            200,
            new Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromDays(7));

        completed.Should().BeFalse("Completion with mismatched concurrency version must fail");
    }
}
