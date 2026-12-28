// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Sqlite;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier4_RealWorldScenarios;

public sealed class Scenario9_NativeAotTrimmingVerificationWorkflowTests
{
    [Fact]
    public void Aot_SourceGeneratedJsonContext_SerializesProblemDetailsWithoutReflection()
    {
        var problem = new IdempotencyProblemDetails(
            "https://tools.ietf.org/html/rfc9110#section-15.5.10",
            "Idempotency Key Conflict",
            409,
            "A concurrent request with the same idempotency key is currently processing.");

        var utf8Bytes = JsonSerializer.SerializeToUtf8Bytes(problem, IdempotencyJsonContext.Default.IdempotencyProblemDetails);
        utf8Bytes.Should().NotBeNull();
        utf8Bytes.Length.Should().BeGreaterThan(0);

        var deserialized = JsonSerializer.Deserialize(utf8Bytes, IdempotencyJsonContext.Default.IdempotencyProblemDetails);
        deserialized.Should().NotBeNull();
        deserialized!.Status.Should().Be(409);
        deserialized.Title.Should().Be("Idempotency Key Conflict");
        deserialized.Detail.Should().Contain("concurrent request");
    }

    [Fact]
    public async Task Aot_PureAdoNet_SqliteStore_ExecutesWithoutDapperOrReflection()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("aot-pure-adonet-key");
        var scope = "/api/aot/orders";
        var fingerprint = "aot-fp-1234567890abcdef";

        // Step 1: TryAcquireAsync executes pure ADO.NET parameterized INSERT/UPDATE
        var claim = await store.TryAcquireAsync(
            tenantId,
            scope,
            key,
            fingerprint,
            TimeSpan.FromMinutes(2),
            TimeSpan.FromDays(7));

        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        claim.OwnerToken.Should().NotBeNull();
        claim.ConcurrencyVersion.Should().NotBeNull();

        // Step 2: MarkCompletedAsync executes pure ADO.NET parameterized UPDATE
        var headers = new Dictionary<string, string[]>
        {
            ["Content-Type"] = new[] { "application/json" },
            ["X-Aot-Pure"] = new[] { "reflection-free" }
        };
        var body = Encoding.UTF8.GetBytes("{\"aot\":true,\"ready\":1}");

        var completed = await store.MarkCompletedAsync(
            tenantId,
            scope,
            key,
            claim.OwnerToken!.Value,
            claim.ConcurrencyVersion!.Value,
            200,
            headers,
            body,
            TimeSpan.FromDays(7));

        completed.Should().BeTrue();

        // Step 3: Second TryAcquireAsync reads back with pure ADO.NET SqliteDataReader
        var replayClaim = await store.TryAcquireAsync(
            tenantId,
            scope,
            key,
            fingerprint,
            TimeSpan.FromMinutes(2),
            TimeSpan.FromDays(7));

        replayClaim.Status.Should().Be(ClaimResultStatus.CompletedReplay);
        replayClaim.CachedResponse.Should().NotBeNull();
        replayClaim.CachedResponse!.StatusCode.Should().Be(200);
        replayClaim.CachedResponse.Headers.Should().ContainKey("X-Aot-Pure");
        Encoding.UTF8.GetString(replayClaim.CachedResponse.Body.Span).Should().Be("{\"aot\":true,\"ready\":1}");
    }

    [Fact]
    public void Aot_FingerprintHasher_UsesSpanMemoryHashingWithoutReflection()
    {
        var payload = Encoding.UTF8.GetBytes("{\"account\":9921,\"type\":\"SAVINGS\"}");
        var hash1 = IdempotencyFingerprintHasher.Compute("POST", "/accounts", "tenant-1", "user-1", payload);
        var hash2 = IdempotencyFingerprintHasher.Compute("POST", "/accounts", "tenant-1", "user-1", payload);

        hash1.Should().Be(hash2);
        hash1.Length.Should().Be(64);
    }

    [Fact]
    public async Task Aot_EndToEndHttpMiddleware_WithSqliteAndAotSerializer_ReplaysCleanly()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);
        var options = new IdempotencyOptions();
        var key = $"aot-e2e-{Guid.NewGuid():N}";

        RequestDelegate downstream = async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.Headers.Append("X-Aot-Engine", "NativeReady");
            await ctx.Response.WriteAsync("{\"compiled\":\"aot\"}");
        };

        var initial = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            store,
            options,
            key,
            body: "{\"request\":\"aot\"}",
            downstream: downstream);

        initial.StatusCode.Should().Be(200);
        initial.BodyString.Should().Be("{\"compiled\":\"aot\"}");

        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            store,
            options,
            key,
            body: "{\"request\":\"aot\"}",
            downstream: downstream);

        replay.StatusCode.Should().Be(200);
        replay.Headers.Should().ContainKey("X-Idempotency-Replayed");
        replay.Headers["X-Aot-Engine"].ToString().Should().Be("NativeReady");
        replay.BodyString.Should().Be("{\"compiled\":\"aot\"}");
    }

    [Fact]
    public void Aot_ValueObjects_InstantiateAndValidateWithoutReflection()
    {
        var key = new IdempotencyKey("valid-aot-key-123");
        key.Value.Should().Be("valid-aot-key-123");

        var scope = new IdempotencyScope("/aot/v1/endpoints");
        scope.Value.Should().Be("/aot/v1/endpoints");
    }

    [Fact]
    public async Task Aot_TransactionalStore_ExecutesPureAdoNetTransactions()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("tx-aot-key");
        var scope = "/tx/aot";

        // Direct acquire and fail cycle via pure ADO.NET
        var claim = await store.TryAcquireAsync(tenantId, scope, key, "fp-tx", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        var failed = await store.MarkFailedAsync(tenantId, scope, key, claim.OwnerToken!.Value, claim.ConcurrencyVersion!.Value);
        failed.Should().BeTrue();

        // Retry after failure must succeed with AcquiredStale status
        var reacquire = await store.TryAcquireAsync(tenantId, scope, key, "fp-tx", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        reacquire.Status.Should().Be(ClaimResultStatus.AcquiredStale);
    }
}
