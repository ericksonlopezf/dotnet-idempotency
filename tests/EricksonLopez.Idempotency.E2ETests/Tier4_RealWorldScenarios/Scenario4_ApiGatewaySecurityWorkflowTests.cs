// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier4_RealWorldScenarios;

public sealed class Scenario4_ApiGatewaySecurityWorkflowTests
{
    private readonly InMemoryIdempotencyStore _store = new();
    private readonly IdempotencyOptions _options = new();

    [Fact]
    public async Task ApiGateway_PayloadTamperingAttack_RejectedWith409ProblemDetails()
    {
        var idempotencyKey = $"gateway-tamper-{Guid.NewGuid():N}";

        // Step 1: Legitimate client request for $50 purchase
        var legitimateBody = JsonSerializer.Serialize(new { action = "purchase", amount = 50.00, item = "keyboard" });
        var response1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            _options,
            idempotencyKey,
            path: "/gateway/orders",
            body: legitimateBody);

        response1.StatusCode.Should().Be(StatusCodes.Status201Created);

        // Step 2: Adversary intercepts the idempotency key and tries to replay it with altered body for $5000
        var tamperedBody = JsonSerializer.Serialize(new { action = "purchase", amount = 5000.00, item = "server-rack" });
        var response2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            _options,
            idempotencyKey,
            path: "/gateway/orders",
            body: tamperedBody);

        response2.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        response2.Headers["Content-Type"].ToString().Should().Contain("application/problem+json");
        response2.BodyString.Should().Contain("Idempotency Key Conflict");
        response2.BodyString.Should().Contain("different payload parameters");
    }

    [Fact]
    public async Task ApiGateway_CrossTenantReplayAttack_IsolatedStrictlyPerTenant()
    {
        var tenantVictim = Guid.NewGuid();
        var tenantAttacker = Guid.NewGuid();
        var sharedKey = $"cross-tenant-{Guid.NewGuid():N}";

        var victimBody = JsonSerializer.Serialize(new { tenant = "victim", secretData = "victim-confidential-receipt" });
        var attackerBody = JsonSerializer.Serialize(new { tenant = "attacker", request = "probe" });

        // Step 1: Victim tenant executes operation
        var victimResponse = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            _options,
            sharedKey,
            tenantId: tenantVictim,
            path: "/gateway/tenant-data",
            body: victimBody,
            downstream: async ctx =>
            {
                ctx.Response.StatusCode = 200;
                await ctx.Response.WriteAsync("{\"receipt\":\"victim-confidential-receipt\"}");
            });

        victimResponse.StatusCode.Should().Be(200);
        victimResponse.BodyString.Should().Contain("victim-confidential-receipt");

        // Step 2: Attacker tenant sends request with victim's exact idempotency key
        var attackerResponse = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            _options,
            sharedKey,
            tenantId: tenantAttacker,
            path: "/gateway/tenant-data",
            body: attackerBody,
            downstream: async ctx =>
            {
                ctx.Response.StatusCode = 200;
                await ctx.Response.WriteAsync("{\"receipt\":\"attacker-isolated-receipt\"}");
            });

        attackerResponse.StatusCode.Should().Be(200);
        // CRITICAL INVARIANT: Attacker NEVER receives victim's response or gets conflict on victim's key
        attackerResponse.BodyString.Should().NotContain("victim-confidential-receipt");
        attackerResponse.BodyString.Should().Contain("attacker-isolated-receipt");
    }

    [Fact]
    public async Task ApiGateway_SanitizesSensitiveHeaders_CookiesAndTokensNeverReplayed()
    {
        var idempotencyKey = $"gateway-sanitize-{Guid.NewGuid():N}";

        RequestDelegate sensitiveGatewayHandler = async ctx =>
        {
            ctx.Response.StatusCode = 200;
            // Downstream handler sets session cookie and auth token
            ctx.Response.Headers.Append("Set-Cookie", "session_token=secret_cookie_value; Secure; HttpOnly");
            ctx.Response.Headers.Append("Authorization", "Bearer sensitive_auth_bearer");
            ctx.Response.Headers.Append("WWW-Authenticate", "Basic realm=\"api\"");
            ctx.Response.Headers.Append("X-Public-Correlation-Id", "corr-98765");
            await ctx.Response.WriteAsync("{\"status\":\"ok\"}");
        };

        // First execution
        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            _options,
            idempotencyKey,
            downstream: sensitiveGatewayHandler);

        resp1.StatusCode.Should().Be(200);

        // Replay execution
        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            _options,
            idempotencyKey,
            downstream: sensitiveGatewayHandler);

        resp2.StatusCode.Should().Be(200);
        resp2.Headers.Should().ContainKey("X-Idempotency-Replayed");
        resp2.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");

        // Verify sensitive headers are stripped
        resp2.Headers.Should().NotContainKey("Set-Cookie");
        resp2.Headers.Should().NotContainKey("Authorization");
        resp2.Headers.Should().NotContainKey("WWW-Authenticate");

        // Verify non-sensitive headers are preserved
        resp2.Headers.Should().ContainKey("X-Public-Correlation-Id");
        resp2.Headers["X-Public-Correlation-Id"].ToString().Should().Be("corr-98765");
    }
}
