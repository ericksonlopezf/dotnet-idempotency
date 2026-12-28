// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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

public sealed record BillingCycleInvoiceRequest(
    string BillingCycle,
    string PlanTier,
    decimal UsageUnits,
    decimal UnitPrice);

public sealed record BillingCycleInvoiceResponse(
    string InvoiceId,
    Guid TenantId,
    string BillingCycle,
    decimal Subtotal,
    decimal Tax,
    decimal TotalAmount,
    DateTimeOffset GeneratedAtUtc);

public sealed class BillingFingerprintGenerator : IIdempotencyFingerprintGenerator
{
    public string GenerateFingerprint(
        string operationName,
        string scope,
        string tenantId,
        string? authenticatedSubject,
        ReadOnlySpan<byte> payloadBytes)
    {
        // Custom billing fingerprint combining tenant, scope, and payload SHA-256
        var hash = SHA256.HashData(payloadBytes);
        var hexHash = Convert.ToHexString(hash);
        return $"BILLING-v1:{tenantId}:{scope}:{hexHash}";
    }
}

public sealed class Scenario8_MultiTenantBillingPipelineWorkflowTests
{
    private readonly InMemoryIdempotencyStore _inMemoryStore = new();

    [Fact]
    public async Task MultiTenantBilling_IdenticalKeyAcrossTenants_MaintainsStrictIsolation()
    {
        // Scenario: Two tenants run monthly billing with identical idempotency key "cycle-2026-11"
        var tenantAlpha = Guid.NewGuid();
        var tenantBeta = Guid.NewGuid();
        var billingKey = "cycle-2026-11";

        var alphaCalculations = 0;
        var betaCalculations = 0;

        RequestDelegate alphaBillingHandler = async ctx =>
        {
            Interlocked.Increment(ref alphaCalculations);
            ctx.Response.StatusCode = StatusCodes.Status201Created;
            ctx.Response.ContentType = "application/json";

            var response = new BillingCycleInvoiceResponse(
                "INV-ALPHA-101",
                tenantAlpha,
                "2026-11",
                1000m,
                200m,
                1200m,
                DateTimeOffset.UtcNow);

            await ctx.Response.WriteAsync(JsonSerializer.Serialize(response));
        };

        RequestDelegate betaBillingHandler = async ctx =>
        {
            Interlocked.Increment(ref betaCalculations);
            ctx.Response.StatusCode = StatusCodes.Status201Created;
            ctx.Response.ContentType = "application/json";

            var response = new BillingCycleInvoiceResponse(
                "INV-BETA-202",
                tenantBeta,
                "2026-11",
                5000m,
                1000m,
                6000m,
                DateTimeOffset.UtcNow);

            await ctx.Response.WriteAsync(JsonSerializer.Serialize(response));
        };

        var options = new IdempotencyOptions();

        // Step 1: Execute Tenant Alpha billing
        var payloadAlpha = JsonSerializer.Serialize(new BillingCycleInvoiceRequest("2026-11", "Enterprise", 100, 10m));
        var respAlpha = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _inMemoryStore,
            options,
            billingKey,
            path: "/billing/generate-invoice",
            body: payloadAlpha,
            tenantId: tenantAlpha,
            downstream: alphaBillingHandler);

        respAlpha.StatusCode.Should().Be(StatusCodes.Status201Created);
        respAlpha.BodyString.Should().Contain("INV-ALPHA-101");
        alphaCalculations.Should().Be(1);

        // Step 2: Execute Tenant Beta billing with the EXACT same idempotency key
        var payloadBeta = JsonSerializer.Serialize(new BillingCycleInvoiceRequest("2026-11", "Standard", 500, 10m));
        var respBeta = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _inMemoryStore,
            options,
            billingKey,
            path: "/billing/generate-invoice",
            body: payloadBeta,
            tenantId: tenantBeta,
            downstream: betaBillingHandler);

        respBeta.StatusCode.Should().Be(StatusCodes.Status201Created);
        respBeta.BodyString.Should().Contain("INV-BETA-202");
        betaCalculations.Should().Be(1);

        // Step 3: Replay Tenant Alpha billing
        var replayAlpha = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _inMemoryStore,
            options,
            billingKey,
            path: "/billing/generate-invoice",
            body: payloadAlpha,
            tenantId: tenantAlpha,
            downstream: alphaBillingHandler);

        replayAlpha.StatusCode.Should().Be(StatusCodes.Status201Created);
        replayAlpha.Headers.Should().ContainKey("X-Idempotency-Replayed");
        replayAlpha.BodyString.Should().Contain("INV-ALPHA-101");
        alphaCalculations.Should().Be(1, "Alpha downstream must not be re-executed on replay");

        // Step 4: Replay Tenant Beta billing
        var replayBeta = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _inMemoryStore,
            options,
            billingKey,
            path: "/billing/generate-invoice",
            body: payloadBeta,
            tenantId: tenantBeta,
            downstream: betaBillingHandler);

        replayBeta.StatusCode.Should().Be(StatusCodes.Status201Created);
        replayBeta.Headers.Should().ContainKey("X-Idempotency-Replayed");
        replayBeta.BodyString.Should().Contain("INV-BETA-202");
        betaCalculations.Should().Be(1, "Beta downstream must not be re-executed on replay");
    }

    [Fact]
    public async Task MultiTenantBilling_SqliteStore_PersistsTenantPartitioningReliably()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var sqliteStore = new SqliteIdempotencyStore(cs);
        var options = new IdempotencyOptions();

        var tenantId1 = Guid.NewGuid();
        var tenantId2 = Guid.NewGuid();
        var cycleKey = "shared-billing-key-sql";

        var payload1 = "{\"cycle\":\"Q4\",\"total\":9900}";
        var payload2 = "{\"cycle\":\"Q4\",\"total\":1500}";

        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            sqliteStore,
            options,
            cycleKey,
            tenantId: tenantId1,
            body: payload1);

        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            sqliteStore,
            options,
            cycleKey,
            tenantId: tenantId2,
            body: payload2);

        resp1.StatusCode.Should().Be(StatusCodes.Status201Created);
        resp2.StatusCode.Should().Be(StatusCodes.Status201Created);

        var replay1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            sqliteStore,
            options,
            cycleKey,
            tenantId: tenantId1,
            body: payload1);

        replay1.Headers.Should().ContainKey("X-Idempotency-Replayed");
    }

    [Fact]
    public async Task MultiTenantBilling_CustomFingerprintGenerator_EnforcesTamperProofingPerTenant()
    {
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("invoice-tamper-guard");
        var scope = "/billing/invoices";
        var fpGenerator = new BillingFingerprintGenerator();

        var payloadBytes1 = Encoding.UTF8.GetBytes("{\"units\":100,\"rate\":15}");
        var fp1 = fpGenerator.GenerateFingerprint("POST", scope, tenantId.ToString(), "billing-svc", payloadBytes1);
        fp1.Should().StartWith("BILLING-v1:");

        var claim1 = await _inMemoryStore.TryAcquireAsync(
            tenantId,
            scope,
            key,
            fp1,
            TimeSpan.FromMinutes(2),
            TimeSpan.FromDays(30));

        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        // Altered payload for the same tenant triggers FingerprintMismatch
        var payloadBytes2 = Encoding.UTF8.GetBytes("{\"units\":500,\"rate\":15}");
        var fp2 = fpGenerator.GenerateFingerprint("POST", scope, tenantId.ToString(), "billing-svc", payloadBytes2);

        var claim2 = await _inMemoryStore.TryAcquireAsync(
            tenantId,
            scope,
            key,
            fp2,
            TimeSpan.FromMinutes(2),
            TimeSpan.FromDays(30));

        claim2.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);
    }

    [Fact]
    public async Task MultiTenantBilling_ConcurrentRunsWithinSameTenant_ReturnsConflictForSecondWorker()
    {
        var tenantId = Guid.NewGuid();
        var key = "concurrent-billing-run";
        var options = new IdempotencyOptions();

        var inFlightTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        RequestDelegate longBillingHandler = async ctx =>
        {
            inFlightTcs.TrySetResult();
            await releaseTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("{\"billing\":\"done\"}");
        };

        var task1 = Task.Run(() => HttpPipelineHarness.ExecuteMiddlewareAsync(
            _inMemoryStore,
            options,
            key,
            tenantId: tenantId,
            downstream: longBillingHandler));

        await inFlightTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var task2 = Task.Run(async () =>
        {
            try
            {
                return await HttpPipelineHarness.ExecuteMiddlewareAsync(
                    _inMemoryStore,
                    options,
                    key,
                    tenantId: tenantId,
                    downstream: longBillingHandler);
            }
            finally
            {
                releaseTcs.TrySetResult();
            }
        });

        var results = await Task.WhenAll(task1, task2);
        results.Should().Contain(r => r.StatusCode == StatusCodes.Status409Conflict);
        results.Should().Contain(r => r.StatusCode == StatusCodes.Status200OK);
    }

    [Fact]
    public async Task MultiTenantBilling_ZeroCrossTenantLeakageUnderBurstLoad()
    {
        var tenants = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var sharedKey = "burst-billing-cycle";
        var options = new IdempotencyOptions();

        var executionCounts = new int[3];

        var tasks = new List<Task<E2EHttpResponse>>();
        for (int i = 0; i < tenants.Length; i++)
        {
            var tenantIndex = i;
            var tenantId = tenants[i];

            RequestDelegate handler = async ctx =>
            {
                Interlocked.Increment(ref executionCounts[tenantIndex]);
                ctx.Response.StatusCode = 200;
                await ctx.Response.WriteAsync($"{{\"tenantIndex\":{tenantIndex}}}");
            };

            tasks.Add(HttpPipelineHarness.ExecuteMiddlewareAsync(
                _inMemoryStore,
                options,
                sharedKey,
                tenantId: tenantId,
                downstream: handler));
        }

        var responses = await Task.WhenAll(tasks);

        for (int i = 0; i < responses.Length; i++)
        {
            responses[i].StatusCode.Should().Be(200);
            responses[i].BodyString.Should().Contain($"\"tenantIndex\":{i}");
            executionCounts[i].Should().Be(1);
        }
    }
}
