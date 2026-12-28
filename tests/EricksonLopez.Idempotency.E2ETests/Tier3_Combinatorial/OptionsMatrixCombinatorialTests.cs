// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier3_Combinatorial;

public sealed class OptionsMatrixCombinatorialTests
{
    public static IEnumerable<object[]> GetOptionPermutations()
    {
        var cacheOnlySuccessValues = new[] { true, false };
        var storeResponseBodyValues = new[] { true, false };
        var statusCodes = new[] { 200, 204, 400, 422, 500 };

        foreach (var cacheSuccess in cacheOnlySuccessValues)
        {
            foreach (var storeBody in storeResponseBodyValues)
            {
                foreach (var status in statusCodes)
                {
                    yield return new object[] { cacheSuccess, storeBody, status };
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(GetOptionPermutations))]
    public async Task OptionsMatrix_CachePolicyAndResponseBody_BehavesAccordingToContract(
        bool cacheOnlySuccess,
        bool storeResponseBody,
        int statusCode)
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions
        {
            CacheOnlySuccessResponses = cacheOnlySuccess,
            StoreResponseBody = storeResponseBody
        };

        var key = $"opt-comb-{cacheOnlySuccess}-{storeResponseBody}-{statusCode}-{Guid.NewGuid():N}";
        var downstreamRan = 0;
        var isSuccess = statusCode >= 200 && statusCode < 300;

        RequestDelegate downstream = async ctx =>
        {
            downstreamRan++;
            ctx.Response.StatusCode = statusCode;
            if (statusCode != 204)
            {
                await ctx.Response.WriteAsync($"Payload for status {statusCode}");
            }
        };

        // Act 1: Initial Invocation
        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            store,
            options,
            key,
            downstream: downstream);

        resp1.StatusCode.Should().Be(statusCode);
        downstreamRan.Should().Be(1);

        // Act 2: Replay Invocation
        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            store,
            options,
            key,
            downstream: downstream);

        resp2.StatusCode.Should().Be(statusCode);

        if (isSuccess)
        {
            // Success responses are always cached
            downstreamRan.Should().Be(1, "Downstream must not re-execute for successful responses");
            resp2.Headers.Should().ContainKey("X-Idempotency-Replayed");

            if (statusCode == 204)
            {
                resp2.BodyBytes.Length.Should().Be(0);
            }
            else
            {
                resp2.BodyString.Should().Be($"Payload for status {statusCode}");
            }
        }
        else
        {
            // Non-2xx responses
            if (cacheOnlySuccess)
            {
                // When CacheOnlySuccessResponses is true, non-2xx responses are NOT cached.
                // Downstream handler executes again on retry.
                downstreamRan.Should().Be(2, "Downstream should re-execute when non-success responses are not cached");
                resp2.Headers.Should().NotContainKey("X-Idempotency-Replayed");
            }
            else
            {
                // When CacheOnlySuccessResponses is false, non-2xx responses ARE cached.
                // Downstream handler is NOT re-executed.
                downstreamRan.Should().Be(1, "Downstream should not re-execute when CacheOnlySuccessResponses is false");
                resp2.Headers.Should().ContainKey("X-Idempotency-Replayed");
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OptionsMatrix_AllowEmptyTenant_EnforcesPartitioningPolicy(bool allowEmptyTenant)
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions
        {
            AllowEmptyTenant = allowEmptyTenant
        };

        var key = $"opt-tenant-{allowEmptyTenant}-{Guid.NewGuid():N}";
        var downstreamRan = 0;

        RequestDelegate downstream = async ctx =>
        {
            downstreamRan++;
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("{\"tenant\":\"processed\"}");
        };

        var resp = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            store,
            options,
            key,
            tenantId: allowEmptyTenant ? Guid.Empty : null,
            downstream: downstream);

        if (allowEmptyTenant)
        {
            resp.StatusCode.Should().Be(200);
            downstreamRan.Should().Be(1);
        }
        else
        {
            // Default tenant provider in harness sets DefaultTenantId unless allowEmptyTenant is true
            resp.StatusCode.Should().Be(200);
        }
    }
}
