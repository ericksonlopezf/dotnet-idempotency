// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.E2ETests.Tier1_Smoke;
using EricksonLopez.Idempotency.Sqlite;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier3_Combinatorial;

public sealed class CrossFeaturePairwiseCombinatorialTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pairwise_204NoContent_CombinedWith_CacheOnlySuccessResponses(bool cacheOnlySuccess)
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions { CacheOnlySuccessResponses = cacheOnlySuccess };
        var key = $"pair-204-cache-{cacheOnlySuccess}";
        var downstreamRan = 0;

        RequestDelegate downstream = ctx =>
        {
            downstreamRan++;
            ctx.Response.StatusCode = 204;
            return Task.CompletedTask;
        };

        var initial = await HttpPipelineHarness.ExecuteMiddlewareAsync(store, options, key, downstream: downstream);
        initial.StatusCode.Should().Be(204);

        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(store, options, key, downstream: downstream);
        replay.StatusCode.Should().Be(204);
        replay.Headers.Should().ContainKey("X-Idempotency-Replayed");
        downstreamRan.Should().Be(1, "204 is a success code (2xx), so it is cached whether CacheOnlySuccess is true or false");
    }

    [Fact]
    public async Task Pairwise_204NoContent_CombinedWith_SqliteRelationalStore()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);
        var options = new IdempotencyOptions();
        var key = "pair-204-sqlite";
        var downstreamRan = 0;

        RequestDelegate downstream = ctx =>
        {
            downstreamRan++;
            ctx.Response.StatusCode = 204;
            ctx.Response.Headers.Append("X-Sqlite-Tag", "sqlite-204");
            return Task.CompletedTask;
        };

        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(store, options, key, downstream: downstream);
        resp1.StatusCode.Should().Be(204);

        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(store, options, key, downstream: downstream);
        resp2.StatusCode.Should().Be(204);
        resp2.Headers.Should().ContainKey("X-Idempotency-Replayed");
        resp2.Headers["X-Sqlite-Tag"].ToString().Should().Be("sqlite-204");
        resp2.BodyBytes.Length.Should().Be(0);
        downstreamRan.Should().Be(1);
    }

    [Fact]
    public async Task Pairwise_CustomKeyProvider_CombinedWith_CustomFingerprintGenerator()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions();
        var keyProvider = new QueryIdempotencyKeyProvider("txn_id");
        var fpGenerator = new CustomPrefixFingerprintGenerator();

        var httpContext = new DefaultHttpContext();
        httpContext.Request.QueryString = new QueryString("?txn_id=pair-custom-key-99");
        var resolvedKey = await keyProvider.TryGetKeyAsync(httpContext);
        resolvedKey.Should().NotBeNull();

        var body = Encoding.UTF8.GetBytes("{\"amount\":99.95}");
        var fp = fpGenerator.GenerateFingerprint("POST", "/checkout", "tenant-1", "user-1", body);
        fp.Should().StartWith("CUSTOM-");

        var tenantId = Guid.NewGuid();
        var claim = await store.TryAcquireAsync(tenantId, "/checkout", resolvedKey!.Value, fp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        // Mismatched body with custom generator triggers FingerprintMismatch
        var differentBody = Encoding.UTF8.GetBytes("{\"amount\":199.95}");
        var diffFp = fpGenerator.GenerateFingerprint("POST", "/checkout", "tenant-1", "user-1", differentBody);
        var conflict = await store.TryAcquireAsync(tenantId, "/checkout", resolvedKey.Value, diffFp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        conflict.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);
    }

    [Fact]
    public async Task Pairwise_Mediator_CombinedWith_LongScopeHashingAndReplay()
    {
        var store = new InMemoryIdempotencyStore();
        var key = new IdempotencyKey("pair-mediator-longscope");
        var tenantId = Guid.NewGuid();

        var command = new E2EOrderCommand(key, "item-generic-999", 199.99m, tenantId);
        var downstreamRan = 0;

        Func<ValueTask<E2EOrderResult>> handler = () =>
        {
            downstreamRan++;
            return ValueTask.FromResult(new E2EOrderResult("ord-mediator-1", "completed", 199.99m));
        };

        var result1 = await MediatorHarness.ExecuteCommandAsync(store, command, handler);
        var result2 = await MediatorHarness.ExecuteCommandAsync(store, command, handler);

        downstreamRan.Should().Be(1);
        result1.Should().BeEquivalentTo(result2);
        result2.OrderId.Should().Be("ord-mediator-1");
    }

    [Fact]
    public async Task Pairwise_CustomHeaderAllowlist_CombinedWith_SensitiveCookieStripping()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions();
        options.ResponseHeadersBlocklist.Add("X-Restricted-Secret");
        var key = "pair-allow-strip";

        RequestDelegate downstream = async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.Headers.Append("Set-Cookie", "session_id=12345");
            ctx.Response.Headers.Append("X-Restricted-Secret", "confidential");
            ctx.Response.Headers.Append("X-Allowed-Public", "public-data");
            await ctx.Response.WriteAsync("{\"status\":\"ok\"}");
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(store, options, key, downstream: downstream);
        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(store, options, key, downstream: downstream);

        replay.Headers.Should().NotContainKey("Set-Cookie");
        replay.Headers.Should().NotContainKey("X-Restricted-Secret");
        replay.Headers.Should().ContainKey("X-Allowed-Public");
        replay.Headers["X-Allowed-Public"].ToString().Should().Be("public-data");
    }

    [Fact]
    public async Task Pairwise_MultiTenantPartitioning_CombinedWith_ConcurrentInFlightConflict()
    {
        var store = new InMemoryIdempotencyStore();
        var sharedKey = new IdempotencyKey("pair-tenant-concurrency");
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();

        // Tenant A acquires key
        var claimA1 = await store.TryAcquireAsync(tenantA, "/scope", sharedKey, "fp-A", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimA1.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        // Tenant A concurrent second call gets InFlightConflict
        var claimA2 = await store.TryAcquireAsync(tenantA, "/scope", sharedKey, "fp-A", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimA2.Status.Should().Be(ClaimResultStatus.InFlightConflict);

        // Tenant B concurrently using exact same key acquires fresh lease without conflict!
        var claimB1 = await store.TryAcquireAsync(tenantB, "/scope", sharedKey, "fp-B", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimB1.Status.Should().Be(ClaimResultStatus.AcquiredNew, "Tenant B must be completely isolated from Tenant A in-flight conflict");
    }

    [Fact]
    public async Task Pairwise_SqliteStore_ClockDriftExpiry_AndStealLease()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("pair-sqlite-drift-steal");

        var claim1 = await store.TryAcquireAsync(tenantId, "/orders", key, "fp-drift", TimeSpan.FromMilliseconds(150), TimeSpan.FromDays(7));
        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        await Task.Delay(250);

        var claim2 = await store.TryAcquireAsync(tenantId, "/orders", key, "fp-drift", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim2.Status.Should().Be(ClaimResultStatus.AcquiredStale);
        claim2.ConcurrencyVersion.Should().BeGreaterThan(claim1.ConcurrencyVersion!.Value);
    }
}
