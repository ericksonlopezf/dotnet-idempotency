// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.Sqlite;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace EricksonLopez.Idempotency.Auditing.Reproductions.Security;

/// <summary>
/// Adversarial security red-team harness exercising multi-tenant isolation, delimiter collision prevention,
/// forbidden sensitive header stripping, request body caps, and key-squatting recovery across engines.
/// </summary>
public static class SecurityRedTeamReproductionHarness
{
    public static async Task RunAllAsync()
    {
        await VerifyMultiTenantIsolationAsync().ConfigureAwait(false);
        await VerifyCompositeKeyDelimiterIsolationAsync().ConfigureAwait(false);
        await VerifyForbiddenHeaderStrippingAndRequestCapAsync().ConfigureAwait(false);
        await VerifyKeySquattingRecoveryOnSqliteAsync().ConfigureAwait(false);
    }

    private static async Task VerifyMultiTenantIsolationAsync()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var key = new IdempotencyKey("shared-tenant-key-001");

        var claimA = await store.TryAcquireAsync(tenantA, "payments", key, "fp-A", TimeSpan.FromMinutes(5), TimeSpan.FromDays(1)).ConfigureAwait(false);
        claimA.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        await store.MarkCompletedAsync(
            tenantA,
            "payments",
            key,
            claimA.OwnerToken!.Value,
            claimA.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            Encoding.UTF8.GetBytes("{\"secret\":\"TENANT_A\"}"),
            TimeSpan.FromDays(1)).ConfigureAwait(false);

        // Tenant B with identical key and scope must acquire its own isolated slot, never seeing Tenant A's payload
        var claimB = await store.TryAcquireAsync(tenantB, "payments", key, "fp-B", TimeSpan.FromMinutes(5), TimeSpan.FromDays(1)).ConfigureAwait(false);
        claimB.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        claimB.CachedResponse.Should().BeNull();
    }

    private static async Task VerifyCompositeKeyDelimiterIsolationAsync()
    {
        var store = new InMemoryIdempotencyStore();
        var tenant = Guid.NewGuid();

        var claim1 = await store.TryAcquireAsync(tenant, "billing:v1", new IdempotencyKey("tx100"), "fp-1", TimeSpan.FromMinutes(5), TimeSpan.FromDays(1)).ConfigureAwait(false);
        var claim2 = await store.TryAcquireAsync(tenant, "billing", new IdempotencyKey("v1:tx100"), "fp-2", TimeSpan.FromMinutes(5), TimeSpan.FromDays(1)).ConfigureAwait(false);

        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        claim2.Status.Should().Be(ClaimResultStatus.AcquiredNew, "Composite keys with embedded ':' delimiters must never collide across distinct (Scope, Key) pairs");
    }

    private static async Task VerifyForbiddenHeaderStrippingAndRequestCapAsync()
    {
        var store = new InMemoryIdempotencyStore();
        var options = Options.Create(new IdempotencyOptions
        {
            AllowEmptyTenant = true,
            MaxRequestBodySizeBytes = 128
        });

        var middleware = new IdempotencyMiddleware(async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.Headers["Set-Cookie"] = "sid=secret";
            ctx.Response.Headers["Authorization"] = "Bearer secret";
            ctx.Response.Headers["X-Safe-Header"] = "allowed";
            await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("{\"ok\":true}")).ConfigureAwait(false);
        });

        // 1. Oversized chunked payload without Content-Length must be rejected with 413
        var oversizedCtx = new DefaultHttpContext();
        oversizedCtx.Request.Method = "POST";
        oversizedCtx.Request.Path = "/api/pay";
        oversizedCtx.Request.Headers["Idempotency-Key"] = "k-oversized";
        oversizedCtx.Request.Body = new MemoryStream(new byte[256]);
        oversizedCtx.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(oversizedCtx, store, options).ConfigureAwait(false);
        oversizedCtx.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);

        // 2. Forbidden headers must never replay
        var ctx1 = new DefaultHttpContext();
        ctx1.Request.Method = "POST";
        ctx1.Request.Path = "/api/pay";
        ctx1.Request.Headers["Idempotency-Key"] = "k-headers";
        ctx1.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        ctx1.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(ctx1, store, options).ConfigureAwait(false);

        var ctx2 = new DefaultHttpContext();
        ctx2.Request.Method = "POST";
        ctx2.Request.Path = "/api/pay";
        ctx2.Request.Headers["Idempotency-Key"] = "k-headers";
        ctx2.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        ctx2.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(ctx2, store, options).ConfigureAwait(false);

        ctx2.Response.Headers.ContainsKey("Set-Cookie").Should().BeFalse();
        ctx2.Response.Headers.ContainsKey("Authorization").Should().BeFalse();
        ctx2.Response.Headers["X-Safe-Header"].ToString().Should().Be("allowed");
    }

    private static async Task VerifyKeySquattingRecoveryOnSqliteAsync()
    {
        var cs = $"Data Source=file:sec_harness_{Guid.NewGuid():N}?mode=memory&cache=shared";
        await using var master = new SqliteConnection(cs);
        await master.OpenAsync().ConfigureAwait(false);
        await using (var cmd = master.CreateCommand())
        {
            cmd.CommandText = SqliteScripts.CreateTableScript;
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        var store = new SqliteIdempotencyStore(cs);
        var tenant = Guid.NewGuid();
        var key = new IdempotencyKey("k-squat-sqlite");

        var squat = await store.TryAcquireAsync(tenant, "orders", key, "fp-attacker", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1)).ConfigureAwait(false);
        await store.MarkFailedAsync(tenant, "orders", key, squat.OwnerToken!.Value, squat.ConcurrencyVersion!.Value).ConfigureAwait(false);

        var legit = await store.TryAcquireAsync(tenant, "orders", key, "fp-legitimate", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1)).ConfigureAwait(false);
        legit.Status.Should().Be(ClaimResultStatus.AcquiredStale);
        legit.ConcurrencyVersion.Should().Be(2);
    }
}
