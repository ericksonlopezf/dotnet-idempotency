// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Sqlite;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier3_Combinatorial;

public sealed class HttpMethodAndStoreCombinatorialTests
{
    public static IEnumerable<object[]> GetHttpMethodCombinations()
    {
        var stores = new[] { "InMemory", "Sqlite" };
        var methods = new[] { "POST", "PUT", "PATCH", "DELETE" };
        var statuses = new[] { 200, 201, 202, 204 };

        foreach (var store in stores)
        {
            foreach (var method in methods)
            {
                foreach (var status in statuses)
                {
                    yield return new object[] { store, method, status };
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(GetHttpMethodCombinations))]
    public async Task HttpMethodMatrix_StoreMethodAndStatus_ExecutesAndReplaysConsistently(
        string storeType,
        string httpMethod,
        int expectedStatusCode)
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
        var key = $"http-{storeType}-{httpMethod}-{expectedStatusCode}-{Guid.NewGuid():N}";
        var downstreamRan = 0;
        var expectedBody = expectedStatusCode == 204 ? string.Empty : $"{{\"method\":\"{httpMethod}\",\"status\":{expectedStatusCode}}}";

        RequestDelegate downstream = async ctx =>
        {
            downstreamRan++;
            ctx.Response.StatusCode = expectedStatusCode;
            ctx.Response.Headers.Append("X-Executed-Method", httpMethod);
            if (expectedStatusCode != 204)
            {
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(expectedBody);
            }
        };

        // Act 1: Initial invocation
        var initial = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            store,
            options,
            key,
            method: httpMethod,
            body: $"{{\"op\":\"{httpMethod}\"}}",
            downstream: downstream);

        initial.StatusCode.Should().Be(expectedStatusCode);
        initial.BodyString.Should().Be(expectedBody);
        initial.Headers.Should().NotContainKey("X-Idempotency-Replayed");
        downstreamRan.Should().Be(1);

        // Act 2: Replay invocation
        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            store,
            options,
            key,
            method: httpMethod,
            body: $"{{\"op\":\"{httpMethod}\"}}",
            downstream: downstream);

        replay.StatusCode.Should().Be(expectedStatusCode);
        replay.BodyString.Should().Be(expectedBody);
        replay.Headers.Should().ContainKey("X-Idempotency-Replayed");
        replay.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");
        replay.Headers["X-Executed-Method"].ToString().Should().Be(httpMethod);
        downstreamRan.Should().Be(1, $"Downstream must not re-execute on replay for method: {httpMethod}");
    }

    public static IEnumerable<object[]> GetAllowEmptyTenantCombinations()
    {
        var stores = new[] { "InMemory", "Sqlite" };
        var methods = new[] { "POST", "PUT" };
        var allowEmptyValues = new[] { true, false };
        var statuses = new[] { 200, 204 };

        foreach (var store in stores)
        {
            foreach (var method in methods)
            {
                foreach (var allowEmpty in allowEmptyValues)
                {
                    foreach (var status in statuses)
                    {
                        yield return new object[] { store, method, allowEmpty, status };
                    }
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(GetAllowEmptyTenantCombinations))]
    public async Task AllowEmptyTenantMatrix_WithStoreAndMethod_BehavesAccordingToPolicy(
        string storeType,
        string httpMethod,
        bool allowEmptyTenant,
        int expectedStatusCode)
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

        var options = new IdempotencyOptions { AllowEmptyTenant = allowEmptyTenant };
        var key = $"tenant-matrix-{storeType}-{httpMethod}-{allowEmptyTenant}-{expectedStatusCode}-{Guid.NewGuid():N}";
        var downstreamRan = 0;

        RequestDelegate downstream = async ctx =>
        {
            downstreamRan++;
            ctx.Response.StatusCode = expectedStatusCode;
            if (expectedStatusCode != 204)
            {
                await ctx.Response.WriteAsync("{\"processed\":true}");
            }
        };

        var initial = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            store,
            options,
            key,
            method: httpMethod,
            tenantId: allowEmptyTenant ? Guid.Empty : null,
            downstream: downstream);

        initial.StatusCode.Should().Be(expectedStatusCode);
        downstreamRan.Should().Be(1);

        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            store,
            options,
            key,
            method: httpMethod,
            tenantId: allowEmptyTenant ? Guid.Empty : null,
            downstream: downstream);

        replay.StatusCode.Should().Be(expectedStatusCode);
        replay.Headers.Should().ContainKey("X-Idempotency-Replayed");
        downstreamRan.Should().Be(1);
    }
}
