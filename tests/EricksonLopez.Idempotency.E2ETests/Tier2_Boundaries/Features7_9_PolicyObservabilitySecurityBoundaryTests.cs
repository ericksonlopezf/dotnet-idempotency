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
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier2_Boundaries;

public sealed class Features7_9_PolicyObservabilitySecurityBoundaryTests
{
    private readonly InMemoryIdempotencyStore _store = new();

    #region Feature 7 Boundary: Policy CacheOnlySuccessResponses

    [Fact]
    public async Task Feature7_Boundary_StatusCode299_UpperBoundaryOf2xx_IsCached()
    {
        var options = new IdempotencyOptions { CacheOnlySuccessResponses = true };
        var key = "f7-bnd-299";

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: ctx =>
        {
            ctx.Response.StatusCode = 299;
            return Task.CompletedTask;
        });

        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key);
        replay.StatusCode.Should().Be(299);
        replay.Headers.Should().ContainKey("X-Idempotency-Replayed");
    }

    [Fact]
    public async Task Feature7_Boundary_StatusCode300_Redirect_NotCachedByDefault()
    {
        var options = new IdempotencyOptions { CacheOnlySuccessResponses = true };
        var key = "f7-bnd-300";
        var downstreamRan = 0;

        RequestDelegate downstream = ctx =>
        {
            downstreamRan++;
            ctx.Response.StatusCode = StatusCodes.Status300MultipleChoices;
            return Task.CompletedTask;
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        var second = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);

        second.StatusCode.Should().Be(300);
        second.Headers.Should().NotContainKey("X-Idempotency-Replayed");
        downstreamRan.Should().Be(2);
    }

    [Fact]
    public async Task Feature7_Boundary_StatusCode199_Informational_NotCachedByDefault()
    {
        var options = new IdempotencyOptions { CacheOnlySuccessResponses = true };
        var key = "f7-bnd-199";
        var downstreamRan = 0;

        RequestDelegate downstream = ctx =>
        {
            downstreamRan++;
            ctx.Response.StatusCode = 199;
            return Task.CompletedTask;
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        var second = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);

        second.StatusCode.Should().Be(199);
        second.Headers.Should().NotContainKey("X-Idempotency-Replayed");
        downstreamRan.Should().Be(2);
    }

    [Fact]
    public async Task Feature7_Boundary_CacheOnlySuccessFalse_Caches404NotFound()
    {
        var options = new IdempotencyOptions { CacheOnlySuccessResponses = false };
        var key = "f7-bnd-404";
        var downstreamRan = 0;

        RequestDelegate downstream = async ctx =>
        {
            downstreamRan++;
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsync("{\"error\":\"not-found\"}");
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);

        replay.StatusCode.Should().Be(404);
        replay.Headers.Should().ContainKey("X-Idempotency-Replayed");
        replay.BodyString.Should().Be("{\"error\":\"not-found\"}");
        downstreamRan.Should().Be(1);
    }

    [Fact]
    public async Task Feature7_Boundary_CacheOnlySuccessFalse_Caches503ServiceUnavailable()
    {
        var options = new IdempotencyOptions { CacheOnlySuccessResponses = false };
        var key = "f7-bnd-503";

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await ctx.Response.WriteAsync("{\"error\":\"temporarily-unavailable\"}");
        });

        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key);
        replay.StatusCode.Should().Be(503);
        replay.Headers.Should().ContainKey("X-Idempotency-Replayed");
        replay.BodyString.Should().Be("{\"error\":\"temporarily-unavailable\"}");
    }

    #endregion

    #region Feature 8 Boundary: Distributed Spans & Observability

    [Fact]
    public void Feature8_Boundary_SanitizeScope_MultipleGuidsInSinglePath()
    {
        var g1 = Guid.NewGuid();
        var g2 = Guid.NewGuid();
        var rawPath = $"/tenants/{g1}/orders/{g2}/status";

        var sanitized = IdempotencyDiagnostics.SanitizeScope(rawPath);
        sanitized.Should().Be("/tenants/{id}/orders/{id}/status");
    }

    [Fact]
    public void Feature8_Boundary_SanitizeScope_MultipleNumericSegments()
    {
        var rawPath = "/api/v1/departments/42/teams/101/members/7";

        var sanitized = IdempotencyDiagnostics.SanitizeScope(rawPath);
        sanitized.Should().Be("/api/v1/departments/{id}/teams/{id}/members/{id}");
    }

    [Fact]
    public void Feature8_Boundary_SanitizeScope_MixedGuidsAndNumbers()
    {
        var guid = Guid.NewGuid();
        var rawPath = $"/items/{guid}/variants/99";

        var sanitized = IdempotencyDiagnostics.SanitizeScope(rawPath);
        sanitized.Should().Be("/items/{id}/variants/{id}");
    }

    [Fact]
    public void Feature8_Boundary_SanitizeScope_PathWithTrailingSlash()
    {
        var raw = "/orders/555/";
        var sanitized = IdempotencyDiagnostics.SanitizeScope(raw);
        sanitized.Should().Be("/orders/{id}/");
    }

    [Fact]
    public void Feature8_Boundary_SanitizeScope_StaticRoute_Unchanged()
    {
        var raw = "/api/v1/checkout/payment";
        var sanitized = IdempotencyDiagnostics.SanitizeScope(raw);
        sanitized.Should().Be("/api/v1/checkout/payment");
    }

    #endregion

    #region Feature 9 Boundary: W3C Baggage Defense & Header Allowlist

    [Fact]
    public async Task Feature9_Boundary_Http2PseudoHeaders_StrippedFromPersistence()
    {
        var options = new IdempotencyOptions();
        var key = "f9-bnd-pseudo-header";

        RequestDelegate downstream = async ctx =>
        {
            ctx.Response.StatusCode = 200;
            // Simulate HTTP/2 pseudo header starting with colon
            ctx.Response.Headers.Append(":status", "200");
            ctx.Response.Headers.Append("X-Standard", "standard-val");
            await ctx.Response.WriteAsync("{\"ok\":true}");
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);

        replay.Headers.Should().NotContainKey(":status");
        replay.Headers.Should().ContainKey("X-Standard");
    }

    [Fact]
    public async Task Feature9_Boundary_TransferEncoding_NeverReplayed()
    {
        var options = new IdempotencyOptions();
        var key = "f9-bnd-transfer-encoding";

        RequestDelegate downstream = async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.Headers.Append("Transfer-Encoding", "chunked");
            await ctx.Response.WriteAsync("{\"ok\":true}");
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);

        replay.Headers.Should().NotContainKey("Transfer-Encoding");
    }

    [Fact]
    public async Task Feature9_Boundary_MultiValuedHeader_PreservedAsArray()
    {
        var options = new IdempotencyOptions();
        var key = "f9-bnd-multi-val";

        RequestDelegate downstream = async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.Headers.Append("X-Multi", "val1");
            ctx.Response.Headers.Append("X-Multi", "val2");
            await ctx.Response.WriteAsync("{\"ok\":true}");
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);

        replay.Headers.Should().ContainKey("X-Multi");
        replay.Headers["X-Multi"].ToArray().Should().Contain("val1");
        replay.Headers["X-Multi"].ToArray().Should().Contain("val2");
    }

    [Fact]
    public async Task Feature9_Boundary_W3CTraceparent_ExcludedFromResponseHeaders()
    {
        var options = new IdempotencyOptions();
        var key = "f9-bnd-traceparent";

        RequestDelegate downstream = async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.Headers.Append("X-Correlation-Id", "corr-100");
            await ctx.Response.WriteAsync("{\"ok\":true}");
        };

        var customHeaders = new System.Collections.Generic.Dictionary<string, string>
        {
            ["traceparent"] = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
            ["baggage"] = "userId=alice,serverNode=DF28"
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, customHeaders: customHeaders, downstream: downstream);
        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, customHeaders: customHeaders, downstream: downstream);

        replay.Headers.Should().NotContainKey("traceparent");
        replay.Headers.Should().NotContainKey("baggage");
        replay.Headers.Should().ContainKey("X-Correlation-Id");
    }

    [Fact]
    public async Task Feature9_Boundary_EmptyHeaderValue_PreservedCleanly()
    {
        var options = new IdempotencyOptions();
        var key = "f9-bnd-empty-header";

        RequestDelegate downstream = async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.Headers["X-Empty-Tag"] = "";
            await ctx.Response.WriteAsync("{\"ok\":true}");
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);

        replay.Headers.Should().ContainKey("X-Empty-Tag");
    }

    #endregion
}
