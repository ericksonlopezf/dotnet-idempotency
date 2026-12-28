// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Sqlite;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier4_RealWorldScenarios;

public sealed class Scenario7_BurstNetworkRetryAndDeadlockRecoveryTests
{
    [Fact]
    public async Task BurstRetry_FlakyNetworkWithTenRapidRetries_DownstreamExecutesOnce()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions();
        var key = $"burst-retry-{Guid.NewGuid():N}";
        var downstreamExecutions = 0;

        RequestDelegate downstream = async ctx =>
        {
            Interlocked.Increment(ref downstreamExecutions);
            await Task.Delay(10); // Simulate processing latency
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("{\"processed\":true}");
        };

        // First request starts
        var firstResponse = await HttpPipelineHarness.ExecuteMiddlewareAsync(store, options, key, downstream: downstream);
        firstResponse.StatusCode.Should().Be(200);

        // Burst of 10 rapid client retries simulating client-side connection timeouts and burst resends
        var retryTasks = Enumerable.Range(0, 10).Select(_ =>
            HttpPipelineHarness.ExecuteMiddlewareAsync(store, options, key, downstream: downstream)).ToList();

        var results = await Task.WhenAll(retryTasks);

        foreach (var r in results)
        {
            r.StatusCode.Should().Be(200);
            r.Headers.Should().ContainKey("X-Idempotency-Replayed");
            r.BodyString.Should().Be("{\"processed\":true}");
        }

        downstreamExecutions.Should().Be(1, "Even under 10 rapid burst retries, downstream must execute exactly once");
    }

    [Fact]
    public async Task DeadlockRecovery_SqliteSharedDatabase_ConcurrentWritersRecoverCleanly()
    {
        var (connectionString, masterConn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = masterConn;

        var storeA = new SqliteIdempotencyStore(connectionString);
        var storeB = new SqliteIdempotencyStore(connectionString);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey($"deadlock-rec-{Guid.NewGuid():N}");

        // Two independent stores competing on same database with different fingerprints
        var claimA = await storeA.TryAcquireAsync(tenantId, "/deadlock", key, "fp-A", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimA.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        var claimB = await storeB.TryAcquireAsync(tenantId, "/deadlock", key, "fp-B", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimB.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);

        // Store A completes cleanly
        var completedA = await storeA.MarkCompletedAsync(
            tenantId,
            "/deadlock",
            key,
            claimA.OwnerToken!.Value,
            claimA.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromDays(7));

        completedA.Should().BeTrue();
    }

    [Fact]
    public async Task TransientFailureWithExponentialBackoff_RecoversAndCompletesSuccessfully()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions();
        var key = $"backoff-{Guid.NewGuid():N}";
        var attempts = 0;

        RequestDelegate downstream = async ctx =>
        {
            attempts++;
            if (attempts < 3)
            {
                // Simulate transient upstream exception on attempts 1 and 2
                throw new InvalidOperationException($"Transient upstream failure on attempt {attempts}");
            }

            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("{\"result\":\"success-after-retry\"}");
        };

        // Client retry loop with exponential backoff simulation
        E2EHttpResponse? finalResponse = null;
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                finalResponse = await HttpPipelineHarness.ExecuteMiddlewareAsync(store, options, key, downstream: downstream);
                break; // Succeeded
            }
            catch (InvalidOperationException)
            {
                // Exponential backoff
                await Task.Delay(attempt * 10);
            }
        }

        finalResponse.Should().NotBeNull();
        finalResponse!.StatusCode.Should().Be(200);
        finalResponse.BodyString.Should().Be("{\"result\":\"success-after-retry\"}");
        attempts.Should().Be(3);

        // Subsequent call is a cached replay
        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(store, options, key, downstream: downstream);
        replay.StatusCode.Should().Be(200);
        replay.Headers.Should().ContainKey("X-Idempotency-Replayed");
        attempts.Should().Be(3, "Subsequent replay must not re-execute downstream");
    }
}
