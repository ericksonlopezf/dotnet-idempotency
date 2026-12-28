// Copyright © Erickson Lopez. MIT License.
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier1_Smoke;

public sealed class Features7_9_PolicyObservabilitySecurityFeatureTests
{
    private readonly InMemoryIdempotencyStore _store = new();

    #region Feature 7: Policy CacheOnlySuccessResponses

    [Fact]
    public async Task Feature7_DefaultPolicy_Caches200OK()
    {
        var options = new IdempotencyOptions { CacheOnlySuccessResponses = true };
        var key = "f7-cache-200";

        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("{\"status\":\"ok\"}");
        });
        resp1.StatusCode.Should().Be(200);

        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key);
        resp2.StatusCode.Should().Be(200);
        resp2.Headers.Should().ContainKey("X-Idempotency-Replayed");
        resp2.BodyString.Should().Be("{\"status\":\"ok\"}");
    }

    [Fact]
    public async Task Feature7_DefaultPolicy_Caches201Created()
    {
        var options = new IdempotencyOptions { CacheOnlySuccessResponses = true };
        var key = "f7-cache-201";

        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status201Created;
            await ctx.Response.WriteAsync("{\"id\":\"order-201\"}");
        });
        resp1.StatusCode.Should().Be(201);

        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key);
        resp2.StatusCode.Should().Be(201);
        resp2.Headers.Should().ContainKey("X-Idempotency-Replayed");
    }

    [Fact]
    public async Task Feature7_DefaultPolicy_DoesNotCache400BadRequest()
    {
        var options = new IdempotencyOptions { CacheOnlySuccessResponses = true };
        var key = "f7-skip-400";
        var downstreamRan = 0;

        RequestDelegate downstream = async ctx =>
        {
            downstreamRan++;
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsync("{\"error\":\"invalid-field\"}");
        };

        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        resp1.StatusCode.Should().Be(400);

        // When 400 is not cached, second call should execute downstream again
        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        resp2.StatusCode.Should().Be(400);
        resp2.Headers.Should().NotContainKey("X-Idempotency-Replayed");
        downstreamRan.Should().Be(2, "Non-2xx response must not be cached when CacheOnlySuccessResponses = true");
    }

    [Fact]
    public async Task Feature7_DefaultPolicy_DoesNotCache500InternalServerError()
    {
        var options = new IdempotencyOptions { CacheOnlySuccessResponses = true };
        var key = "f7-skip-500";
        var downstreamRan = 0;

        RequestDelegate downstream = async ctx =>
        {
            downstreamRan++;
            ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await ctx.Response.WriteAsync("{\"error\":\"server-error\"}");
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);

        resp2.StatusCode.Should().Be(500);
        resp2.Headers.Should().NotContainKey("X-Idempotency-Replayed");
        downstreamRan.Should().Be(2);
    }

    [Fact]
    public async Task Feature7_CacheOnlySuccessFalse_Caches422UnprocessableEntity()
    {
        var options = new IdempotencyOptions { CacheOnlySuccessResponses = false };
        var key = "f7-cache-422";
        var downstreamRan = 0;

        RequestDelegate downstream = async ctx =>
        {
            downstreamRan++;
            ctx.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
            await ctx.Response.WriteAsync("{\"validation\":\"business-rule-rejected\"}");
        };

        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        resp1.StatusCode.Should().Be(422);

        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        resp2.StatusCode.Should().Be(422);
        resp2.Headers.Should().ContainKey("X-Idempotency-Replayed");
        resp2.BodyString.Should().Be("{\"validation\":\"business-rule-rejected\"}");
        downstreamRan.Should().Be(1, "When CacheOnlySuccessResponses = false, 422 must be cached and replayed");
    }

    #endregion

    #region Feature 8: Distributed Spans & Observability

    [Fact]
    public void Feature8_ActivitySource_HasStandardServiceNameAndVersion()
    {
        IdempotencyDiagnostics.ActivitySource.Name.Should().Be("EricksonLopez.Idempotency");
        IdempotencyDiagnostics.ActivitySource.Version.Should().Be("3.0.0");
    }

    [Fact]
    public void Feature8_DiagnosticCounters_RecordWithoutThrowing()
    {
        var scope = "/orders/f8";

        var act = () =>
        {
            IdempotencyDiagnostics.RecordRequest(scope);
            IdempotencyDiagnostics.RecordExecution(scope);
            IdempotencyDiagnostics.RecordCompleted(scope);
            IdempotencyDiagnostics.RecordDuplicate(scope);
            IdempotencyDiagnostics.RecordReplayed(scope);
            IdempotencyDiagnostics.RecordConflict(scope);
            IdempotencyDiagnostics.RecordFailed(scope);
            IdempotencyDiagnostics.RecordFingerprintMismatch(scope);
            IdempotencyDiagnostics.RecordDuration(45.2, scope);
            IdempotencyDiagnostics.RecordStorageLatency(2.1, "acquire");
        };

        act.Should().NotThrow();
    }

    [Fact]
    public void Feature8_ScopeSanitizer_ReplacesGuidWithPlaceholder()
    {
        var guid = Guid.NewGuid().ToString();
        var rawScope = $"/api/v1/orders/{guid}/items";

        var sanitized = IdempotencyDiagnostics.SanitizeScope(rawScope);

        sanitized.Should().Be("/api/v1/orders/{id}/items");
        sanitized.Should().NotContain(guid);
    }

    [Fact]
    public void Feature8_ScopeSanitizer_ReplacesNumericIdsWithPlaceholder()
    {
        var rawScope = "/users/12345/invoices/999";

        var sanitized = IdempotencyDiagnostics.SanitizeScope(rawScope);

        sanitized.Should().Be("/users/{id}/invoices/{id}");
    }

    [Fact]
    public void Feature8_ScopeSanitizer_NullOrWhitespace_ReturnsRoot()
    {
        IdempotencyDiagnostics.SanitizeScope(null).Should().Be("/");
        IdempotencyDiagnostics.SanitizeScope("").Should().Be("/");
        IdempotencyDiagnostics.SanitizeScope("   ").Should().Be("/");
    }

    #endregion

    #region Feature 9: W3C Baggage Defense & Header Allowlist

    [Fact]
    public async Task Feature9_Blocklist_StripsSetCookieHeader()
    {
        var options = new IdempotencyOptions();
        var key = "f9-strip-cookie";

        RequestDelegate downstream = async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.Headers.Append("Set-Cookie", "auth-session=abcde12345");
            await ctx.Response.WriteAsync("{\"ok\":true}");
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);

        replay.StatusCode.Should().Be(200);
        replay.Headers.Should().NotContainKey("Set-Cookie");
    }

    [Fact]
    public async Task Feature9_Blocklist_StripsAuthorizationHeader()
    {
        var options = new IdempotencyOptions();
        var key = "f9-strip-auth";

        RequestDelegate downstream = async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.Headers.Append("Authorization", "Bearer secret-token");
            await ctx.Response.WriteAsync("{\"ok\":true}");
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);

        replay.StatusCode.Should().Be(200);
        replay.Headers.Should().NotContainKey("Authorization");
    }

    [Fact]
    public async Task Feature9_Blocklist_AllowsAddingCustomSensitiveHeader()
    {
        var options = new IdempotencyOptions();
        options.ResponseHeadersBlocklist.Add("X-Internal-Secret");
        var key = "f9-strip-custom";

        RequestDelegate downstream = async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.Headers.Append("X-Internal-Secret", "secret-payload-data");
            ctx.Response.Headers.Append("X-Public-Tag", "public-data");
            await ctx.Response.WriteAsync("{\"ok\":true}");
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);

        replay.Headers.Should().NotContainKey("X-Internal-Secret");
        replay.Headers.Should().ContainKey("X-Public-Tag");
        replay.Headers["X-Public-Tag"].ToString().Should().Be("public-data");
    }

    [Fact]
    public async Task Feature9_Blocklist_PreservesStandardContentHeaders()
    {
        var options = new IdempotencyOptions();
        var key = "f9-preserve-content";

        RequestDelegate downstream = async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            await ctx.Response.WriteAsync("{\"msg\":\"content-header-test\"}");
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);

        replay.Headers.Should().ContainKey("Content-Type");
        replay.Headers["Content-Type"].ToString().Should().Contain("application/json");
    }

    [Fact]
    public async Task Feature9_Blocklist_CaseInsensitiveMatching()
    {
        var options = new IdempotencyOptions();
        var key = "f9-case-insensitive";

        RequestDelegate downstream = async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.Headers.Append("set-cookie", "cookie1=val");
            ctx.Response.Headers.Append("WWW-AUTHENTICATE", "Basic");
            await ctx.Response.WriteAsync("{\"ok\":true}");
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);

        replay.Headers.Should().NotContainKey("set-cookie");
        replay.Headers.Should().NotContainKey("Set-Cookie");
        replay.Headers.Should().NotContainKey("WWW-AUTHENTICATE");
        replay.Headers.Should().NotContainKey("Www-Authenticate");
    }

    #endregion
}
