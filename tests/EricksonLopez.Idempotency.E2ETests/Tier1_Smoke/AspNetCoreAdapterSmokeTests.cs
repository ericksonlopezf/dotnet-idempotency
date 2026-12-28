// Copyright © Erickson Lopez. MIT License.
using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier1_Smoke;

public sealed class AspNetCoreAdapterSmokeTests
{
    private readonly InMemoryIdempotencyStore _store = new();

    [Fact]
    public async Task Middleware_FirstExecution_Returns201AndStoresResponse()
    {
        var options = new IdempotencyOptions();
        var key = "smoke-aspnet-1";
        var downstreamCount = 0;

        var response = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            options,
            key,
            body: "{\"sku\":\"item-1\"}",
            downstream: async ctx =>
            {
                downstreamCount++;
                ctx.Response.StatusCode = 201;
                await ctx.Response.WriteAsync("{\"id\":\"order-1\"}");
            });

        response.StatusCode.Should().Be(201);
        response.BodyString.Should().Be("{\"id\":\"order-1\"}");
        downstreamCount.Should().Be(1);
    }

    [Fact]
    public async Task Middleware_SecondExecutionWithSameKey_ReturnsReplayed201WithReplayedHeader()
    {
        var options = new IdempotencyOptions();
        var key = "smoke-aspnet-2";
        var downstreamCount = 0;

        RequestDelegate downstream = async ctx =>
        {
            downstreamCount++;
            ctx.Response.StatusCode = 201;
            await ctx.Response.WriteAsync("{\"id\":\"order-2\"}");
        };

        // First execution
        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, body: "{\"sku\":\"item-2\"}", downstream: downstream);
        resp1.StatusCode.Should().Be(201);
        downstreamCount.Should().Be(1);

        // Second execution (replay)
        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, body: "{\"sku\":\"item-2\"}", downstream: downstream);
        resp2.StatusCode.Should().Be(201);
        resp2.Headers.Should().ContainKey("X-Idempotency-Replayed");
        resp2.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");
        resp2.BodyString.Should().Be("{\"id\":\"order-2\"}");
        downstreamCount.Should().Be(1); // Downstream handler not invoked again
    }

    [Fact]
    public async Task Middleware_DisabledGlobally_PassesThroughWithoutIdempotency()
    {
        var options = new IdempotencyOptions { Enabled = false };
        var key = "smoke-aspnet-disabled";
        var downstreamCount = 0;

        RequestDelegate downstream = async ctx =>
        {
            downstreamCount++;
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("{\"ok\":true}");
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);

        downstreamCount.Should().Be(2, "When disabled, requests must pass through every time");
    }

    [Fact]
    public async Task Middleware_DifferentKeys_ExecutesMultipleTimes()
    {
        var options = new IdempotencyOptions();
        var downstreamCount = 0;

        RequestDelegate downstream = async ctx =>
        {
            downstreamCount++;
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("{\"ok\":true}");
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, "key-alpha", downstream: downstream);
        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, "key-beta", downstream: downstream);

        downstreamCount.Should().Be(2);
    }

    [Fact]
    public async Task EndpointFilter_FirstAndSecondExecution_ReplaysCachedResult()
    {
        var options = new IdempotencyOptions();
        var tenantId = Guid.NewGuid();
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var filter = new IdempotentEndpointFilter(_store, options);
        var filterInvocationCount = 0;

        EndpointFilterDelegate next = ctx =>
        {
            filterInvocationCount++;
            return ValueTask.FromResult<object?>(Results.Ok(new { message = "endpoint-success" }));
        };

        // Create HttpContext
        var httpContext1 = new DefaultHttpContext();
        httpContext1.RequestServices = services;
        httpContext1.Items["TenantId"] = tenantId;
        httpContext1.Request.Headers[options.HeaderName] = "filter-key-1";
        httpContext1.Request.Path = "/api/v1/test";
        httpContext1.Request.Method = "POST";
        httpContext1.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        httpContext1.Response.Body = new MemoryStream();

        var invocationCtx1 = EndpointFilterInvocationContext.Create(httpContext1);
        var result1 = await filter.InvokeAsync(invocationCtx1, next);
        filterInvocationCount.Should().Be(1);

        // Second invocation (Replay)
        var httpContext2 = new DefaultHttpContext();
        httpContext2.RequestServices = services;
        httpContext2.Items["TenantId"] = tenantId;
        httpContext2.Request.Headers[options.HeaderName] = "filter-key-1";
        httpContext2.Request.Path = "/api/v1/test";
        httpContext2.Request.Method = "POST";
        httpContext2.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        httpContext2.Response.Body = new MemoryStream();

        var invocationCtx2 = EndpointFilterInvocationContext.Create(httpContext2);
        var result2 = await filter.InvokeAsync(invocationCtx2, next);

        filterInvocationCount.Should().Be(1, "Endpoint handler should not be called on replay");
        result2.Should().NotBeNull();
    }
}
