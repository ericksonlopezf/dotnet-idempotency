// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Sqlite;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier3_Combinatorial;

public sealed class AdapterStatusAndPayloadCombinatorialTests
{
    public static IEnumerable<object[]> GetCombinatorialTestData()
    {
        var stores = new[] { "InMemory", "Sqlite" };
        var statusCodes = new[] { 200, 201, 202, 204, 206 };
        var payloads = new[]
        {
            "{\"orderId\":\"ord-101\",\"amount\":49.99}",
            "order-confirmation-text-stream",
            "",
            "{\"currency\":\"€\",\"locale\":\"ja_JP\",\"note\":\"こんにちは\"}"
        };

        foreach (var store in stores)
        {
            foreach (var status in statusCodes)
            {
                foreach (var payload in payloads)
                {
                    yield return new object[] { store, status, payload };
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(GetCombinatorialTestData))]
    public async Task MiddlewareCombinatorial_StoreStatusPayload_ExecutesAndReplaysCleanly(
        string storeType,
        int expectedStatusCode,
        string requestPayload)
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
        var key = $"comb-mid-{storeType}-{expectedStatusCode}-{Guid.NewGuid():N}";
        var downstreamExecutions = 0;

        var expectedResponseBody = expectedStatusCode == 204
            ? string.Empty
            : $"Response for: {requestPayload}";

        RequestDelegate downstream = async ctx =>
        {
            downstreamExecutions++;
            ctx.Response.StatusCode = expectedStatusCode;
            ctx.Response.Headers.Append("X-Server-Node", "node-comb-01");
            if (expectedStatusCode != 204)
            {
                ctx.Response.ContentType = requestPayload.StartsWith('{') ? "application/json" : "text/plain";
                await ctx.Response.WriteAsync(expectedResponseBody);
            }
        };

        // Act 1: Initial invocation
        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            store,
            options,
            key,
            body: requestPayload,
            downstream: downstream);

        resp1.StatusCode.Should().Be(expectedStatusCode);
        resp1.BodyString.Should().Be(expectedResponseBody);
        resp1.Headers.Should().NotContainKey("X-Idempotency-Replayed");
        downstreamExecutions.Should().Be(1);

        // Act 2: Replay invocation
        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            store,
            options,
            key,
            body: requestPayload,
            downstream: downstream);

        resp2.StatusCode.Should().Be(expectedStatusCode);
        resp2.BodyString.Should().Be(expectedResponseBody);
        resp2.Headers.Should().ContainKey("X-Idempotency-Replayed");
        resp2.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");
        resp2.Headers.Should().ContainKey("X-Server-Node");
        downstreamExecutions.Should().Be(1, "Downstream must never be executed on idempotent replay");
    }

    public static IEnumerable<object[]> GetEndpointFilterTestData()
    {
        var stores = new[] { "InMemory", "Sqlite" };
        var statusCodes = new[] { 200, 201, 204 };
        var payloads = new[]
        {
            "{\"filterKey\":\"filter-data-val\"}",
            "filter-plain-string"
        };

        foreach (var store in stores)
        {
            foreach (var status in statusCodes)
            {
                foreach (var payload in payloads)
                {
                    yield return new object[] { store, status, payload };
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(GetEndpointFilterTestData))]
    public async Task EndpointFilterCombinatorial_StoreStatusPayload_ExecutesAndReplaysCleanly(
        string storeType,
        int expectedStatusCode,
        string requestPayload)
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
        var key = $"comb-flt-{storeType}-{expectedStatusCode}-{Guid.NewGuid():N}";
        var tenantId = Guid.NewGuid();
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var filter = new IdempotentEndpointFilter(store, options);
        var downstreamRan = 0;

        EndpointFilterDelegate next = _ =>
        {
            downstreamRan++;
            if (expectedStatusCode == 204)
            {
                return ValueTask.FromResult<object?>(Results.NoContent());
            }
            if (expectedStatusCode == 201)
            {
                return ValueTask.FromResult<object?>(Results.Created("/orders/1", new { Status = "Created", Body = requestPayload }));
            }
            return ValueTask.FromResult<object?>(Results.Ok(new { Status = "OK", Body = requestPayload }));
        };

        // Execution 1
        var httpContext1 = new DefaultHttpContext { RequestServices = services };
        httpContext1.Items["TenantId"] = tenantId;
        httpContext1.Request.Headers[options.HeaderName] = key;
        httpContext1.Request.Path = "/filter/orders";
        httpContext1.Request.Method = "POST";
        httpContext1.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(requestPayload));
        httpContext1.Response.Body = new MemoryStream();

        var ctx1 = EndpointFilterInvocationContext.Create(httpContext1);
        var result1 = await filter.InvokeAsync(ctx1, next);
        downstreamRan.Should().Be(1);
        result1.Should().NotBeNull();

        // Execution 2 (Replay)
        var httpContext2 = new DefaultHttpContext { RequestServices = services };
        httpContext2.Items["TenantId"] = tenantId;
        httpContext2.Request.Headers[options.HeaderName] = key;
        httpContext2.Request.Path = "/filter/orders";
        httpContext2.Request.Method = "POST";
        httpContext2.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(requestPayload));
        httpContext2.Response.Body = new MemoryStream();

        var ctx2 = EndpointFilterInvocationContext.Create(httpContext2);
        var result2 = await filter.InvokeAsync(ctx2, next);
        downstreamRan.Should().Be(1, "Endpoint filter must return cached result on replay without re-invoking downstream");
        result2.Should().NotBeNull();
    }
}
