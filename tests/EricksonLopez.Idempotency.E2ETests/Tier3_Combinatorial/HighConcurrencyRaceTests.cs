// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Sqlite;
using EricksonLopez.Idempotency.Testing;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier3_Combinatorial;

public sealed class HighConcurrencyRaceTests
{
    private static readonly string[] SampleHeaderValues = ["value"];
    private static readonly byte[] SampleBodyBytes = [1, 2, 3];

    [Fact]
    public async Task ConcurrencyStress_10ParallelRequests_ExactlyOneAcquiresNew()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("race-key-10");
        var fingerprint = "fp-race-10";

        var claims = new ConcurrentBag<IdempotencyClaimResult>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 10).Select(async _ =>
        {
            await ready.Task;
            var claim = await store.TryAcquireAsync(tenantId, "scope-race", key, fingerprint, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
            claims.Add(claim);
        }).ToList();

        await Task.Yield();
        ready.SetResult();
        await Task.WhenAll(tasks);

        var acquiredCount = claims.Count(c => c.Status == ClaimResultStatus.AcquiredNew);
        var conflictCount = claims.Count(c => c.Status == ClaimResultStatus.InFlightConflict);

        acquiredCount.Should().Be(1, "Exactly one thread must acquire the new lease");
        conflictCount.Should().Be(9, "All 9 competing threads must receive InFlightConflict");
    }

    [Fact]
    public async Task ConcurrencyStress_100ParallelRequests_InMemory_ExactlyOneAcquiresNew()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("race-key-100");
        var fingerprint = "fp-race-100";

        var claims = new ConcurrentBag<IdempotencyClaimResult>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 100).Select(async _ =>
        {
            await ready.Task;
            var claim = await store.TryAcquireAsync(tenantId, "scope-race", key, fingerprint, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
            claims.Add(claim);
        }).ToList();

        await Task.Yield();
        ready.SetResult();
        await Task.WhenAll(tasks);

        var acquiredCount = claims.Count(c => c.Status == ClaimResultStatus.AcquiredNew);
        var conflictCount = claims.Count(c => c.Status == ClaimResultStatus.InFlightConflict);

        acquiredCount.Should().Be(1, "Exactly one thread out of 100 must acquire the lease");
        conflictCount.Should().Be(99, "Remaining 99 threads must receive InFlightConflict");
    }

    [Fact]
    public async Task ConcurrencyStress_100ParallelRequests_Sqlite_ExactlyOneAcquiresNew()
    {
        var (connectionString, masterConn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = masterConn;
        var store = new SqliteIdempotencyStore(connectionString);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("race-key-sqlite-100");
        var fingerprint = "fp-race-sqlite-100";

        var claims = new ConcurrentBag<IdempotencyClaimResult>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 100).Select(async _ =>
        {
            await ready.Task;
            var claim = await store.TryAcquireAsync(tenantId, "scope-race", key, fingerprint, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
            claims.Add(claim);
        }).ToList();

        await Task.Yield();
        ready.SetResult();
        await Task.WhenAll(tasks);

        var acquiredCount = claims.Count(c => c.Status == ClaimResultStatus.AcquiredNew);
        var conflictCount = claims.Count(c => c.Status == ClaimResultStatus.InFlightConflict);

        acquiredCount.Should().Be(1, "Exactly one thread out of 100 must win SQLite acquire race");
        conflictCount.Should().Be(99, "Remaining 99 threads must receive InFlightConflict");
    }

    [Fact]
    public async Task ConcurrencyStress_1000ParallelRequests_InMemory_ExactlyOneAcquiresNew()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("race-key-1000");
        var fingerprint = "fp-race-1000";

        var claims = new ConcurrentBag<IdempotencyClaimResult>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 1000).Select(async _ =>
        {
            await ready.Task;
            var claim = await store.TryAcquireAsync(tenantId, "scope-race", key, fingerprint, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
            claims.Add(claim);
        }).ToList();

        await Task.Yield();
        ready.SetResult();
        await Task.WhenAll(tasks);

        var acquiredCount = claims.Count(c => c.Status == ClaimResultStatus.AcquiredNew);
        var conflictCount = claims.Count(c => c.Status == ClaimResultStatus.InFlightConflict);

        acquiredCount.Should().Be(1, "Exactly one request out of 1,000 concurrent requests must acquire the key");
        conflictCount.Should().Be(999, "All other 999 requests must receive InFlightConflict");
    }

    [Fact]
    public async Task ConcurrencyReplay_100ParallelRequests_AllReceiveCompletedReplay()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("replay-race-key");
        var fingerprint = "fp-replay";

        // Setup: mark key completed
        var initial = await store.TryAcquireAsync(tenantId, "scope-race", key, fingerprint, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        await store.MarkCompletedAsync(
            tenantId,
            "scope-race",
            key,
            initial.OwnerToken!.Value,
            initial.ConcurrencyVersion!.Value,
            201,
            new Dictionary<string, string[]> { ["X-Header"] = SampleHeaderValues },
            SampleBodyBytes,
            TimeSpan.FromDays(7));

        var claims = new ConcurrentBag<IdempotencyClaimResult>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 100).Select(async _ =>
        {
            await ready.Task;
            var claim = await store.TryAcquireAsync(tenantId, "scope-race", key, fingerprint, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
            claims.Add(claim);
        }).ToList();

        await Task.Yield();
        ready.SetResult();
        await Task.WhenAll(tasks);

        claims.Count.Should().Be(100);
        claims.All(c => c.Status == ClaimResultStatus.CompletedReplay).Should().BeTrue();
        claims.All(c => c.CachedResponse?.StatusCode == 201).Should().BeTrue();
    }

    [Fact]
    public async Task ConcurrencyMultiTenant_10TenantsSimultaneously_AllAcquireIndependently()
    {
        var store = new InMemoryIdempotencyStore();
        var key = new IdempotencyKey("multitenant-race-key");
        var fingerprint = "fp-multitenant";

        var claims = new ConcurrentBag<(Guid TenantId, IdempotencyClaimResult Claim)>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tenants = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToList();

        var tasks = tenants.Select(async tenantId =>
        {
            await ready.Task;
            var claim = await store.TryAcquireAsync(tenantId, "scope-multitenant", key, fingerprint, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
            claims.Add((tenantId, claim));
        }).ToList();

        await Task.Yield();
        ready.SetResult();
        await Task.WhenAll(tasks);

        claims.Count.Should().Be(10);
        claims.All(item => item.Claim.Status == ClaimResultStatus.AcquiredNew).Should().BeTrue(
            "Every distinct tenant using the same key concurrently must acquire its own independent lease");
    }
}
