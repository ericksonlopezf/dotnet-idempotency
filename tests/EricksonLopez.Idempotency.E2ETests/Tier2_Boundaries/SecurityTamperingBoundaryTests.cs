// Copyright © Erickson Lopez. MIT License.
using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier2_Boundaries;

public sealed class SecurityTamperingBoundaryTests
{
    private readonly InMemoryIdempotencyStore _store = new();

    [Fact]
    public async Task Middleware_TamperedPayload_Returns409FingerprintMismatch()
    {
        var options = new IdempotencyOptions();
        var key = "sec-tamper-payload";

        // First request with amount = 10
        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            options,
            key,
            body: "{\"amount\": 10}");

        resp1.StatusCode.Should().Be(StatusCodes.Status201Created);

        // Second request with altered payload amount = 10000
        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            options,
            key,
            body: "{\"amount\": 10000}");

        resp2.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        resp2.Headers["Content-Type"].ToString().Should().Contain("application/problem+json");
        resp2.BodyString.Should().Contain("Idempotency Key Conflict");
    }

    [Fact]
    public async Task Middleware_SensitiveResponseHeaders_AreStrippedFromReplay()
    {
        var options = new IdempotencyOptions();
        var key = "sec-headers-strip";

        RequestDelegate downstream = async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.Headers.Append("Set-Cookie", "session=super-secret-cookie-1234");
            ctx.Response.Headers.Append("Authorization", "Bearer sensitive-jwt-token");
            ctx.Response.Headers.Append("X-Safe-Header", "safe-value-public");
            await ctx.Response.WriteAsync("{\"ok\":true}");
        };

        // First execution
        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        resp1.StatusCode.Should().Be(200);

        // Replay execution
        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        resp2.StatusCode.Should().Be(200);
        resp2.Headers.Should().ContainKey("X-Idempotency-Replayed");

        // Assert sensitive headers are completely blocked and never present in replayed response
        resp2.Headers.Should().NotContainKey("Set-Cookie");
        resp2.Headers.Should().NotContainKey("Authorization");

        // Safe header must be preserved
        resp2.Headers.Should().ContainKey("X-Safe-Header");
        resp2.Headers["X-Safe-Header"].ToString().Should().Be("safe-value-public");
    }

    [Fact]
    public async Task CrossTenant_KeyCollision_IsCompletelyIsolated()
    {
        var options = new IdempotencyOptions();
        var sharedKey = "cross-tenant-shared-key";

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();

        var executionCountA = 0;
        var executionCountB = 0;

        // Tenant A request
        var respA = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            options,
            sharedKey,
            tenantId: tenantA,
            body: "{\"tenant\":\"A\"}",
            downstream: async ctx =>
            {
                executionCountA++;
                ctx.Response.StatusCode = 201;
                await ctx.Response.WriteAsync("{\"tenant\":\"A\"}");
            });

        // Tenant B request with same key
        var respB = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            options,
            sharedKey,
            tenantId: tenantB,
            body: "{\"tenant\":\"B\"}",
            downstream: async ctx =>
            {
                executionCountB++;
                ctx.Response.StatusCode = 201;
                await ctx.Response.WriteAsync("{\"tenant\":\"B\"}");
            });

        respA.StatusCode.Should().Be(201);
        respB.StatusCode.Should().Be(201);
        respA.BodyString.Should().Be("{\"tenant\":\"A\"}");
        respB.BodyString.Should().Be("{\"tenant\":\"B\"}");

        executionCountA.Should().Be(1);
        executionCountB.Should().Be(1);
    }

    [Fact]
    public async Task CrossScope_KeyCollision_IsCompletelyIsolated()
    {
        var options = new IdempotencyOptions();
        var sharedKey = "cross-scope-key";
        var tenant = Guid.NewGuid();

        var ordersExec = 0;
        var refundsExec = 0;

        // Request 1: /orders
        var respOrders = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            options,
            sharedKey,
            path: "/orders",
            tenantId: tenant,
            downstream: async ctx =>
            {
                ordersExec++;
                ctx.Response.StatusCode = 201;
                await ctx.Response.WriteAsync("{\"type\":\"order\"}");
            });

        // Request 2: /refunds with same key
        var respRefunds = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            options,
            sharedKey,
            path: "/refunds",
            tenantId: tenant,
            downstream: async ctx =>
            {
                refundsExec++;
                ctx.Response.StatusCode = 201;
                await ctx.Response.WriteAsync("{\"type\":\"refund\"}");
            });

        respOrders.StatusCode.Should().Be(201);
        respRefunds.StatusCode.Should().Be(201);
        ordersExec.Should().Be(1);
        refundsExec.Should().Be(1);
    }

    [Fact]
    public async Task Fingerprint_DifferentHttpMethod_TriggersConflict()
    {
        var options = new IdempotencyOptions();
        var key = "sec-method-tamper";

        var respPost = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            options,
            key,
            method: "POST",
            body: "{\"data\":1}");
        respPost.StatusCode.Should().Be(StatusCodes.Status201Created);

        var respPut = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            options,
            key,
            method: "PUT",
            body: "{\"data\":1}");
        respPut.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }
}
