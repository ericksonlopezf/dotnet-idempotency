// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Sqlite;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier3_Combinatorial;

public sealed class StoreAndAdapterCombinatorialTests
{
    public static IEnumerable<object[]> GetCombinations()
    {
        // Store × Adapter × Status × Payload
        var stores = new[] { "InMemory", "Sqlite" };
        var statuses = new[] { 200, 201 };
        var payloads = new[]
        {
            "{\"item\":\"laptop\",\"price\":1200}",
            "plain-text-payload-content",
            "<xml><order id=\"123\"/></xml>"
        };

        foreach (var store in stores)
        {
            foreach (var status in statuses)
            {
                foreach (var payload in payloads)
                {
                    yield return new object[] { store, status, payload };
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(GetCombinations))]
    public async Task CombinatorialMatrix_StoreAndPayload_ExecutesAndReplaysConsistently(string storeType, int expectedStatus, string requestBody)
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

        var options = new IdempotencyOptions();
        var key = $"comb-{storeType}-{expectedStatus}-{Guid.NewGuid():N}";
        var executionCount = 0;

        RequestDelegate downstream = async ctx =>
        {
            executionCount++;
            ctx.Response.StatusCode = expectedStatus;
            ctx.Response.Headers.Append("X-Executed-By", "DownstreamHandler");
            await ctx.Response.WriteAsync($"Response for: {requestBody}");
        };

        // Act 1: Initial Execution
        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            store,
            options,
            key,
            body: requestBody,
            downstream: downstream);

        resp1.StatusCode.Should().Be(expectedStatus);
        resp1.BodyString.Should().Be($"Response for: {requestBody}");
        executionCount.Should().Be(1);

        // Act 2: Replay Execution
        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            store,
            options,
            key,
            body: requestBody,
            downstream: downstream);

        resp2.StatusCode.Should().Be(expectedStatus);
        resp2.BodyString.Should().Be($"Response for: {requestBody}");
        resp2.Headers.Should().ContainKey("X-Idempotency-Replayed");
        resp2.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");
        resp2.Headers.Should().ContainKey("X-Executed-By");
        executionCount.Should().Be(1, "Downstream must never be executed on replay");
    }
}
