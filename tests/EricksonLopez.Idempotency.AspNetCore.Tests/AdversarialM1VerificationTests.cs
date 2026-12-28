// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Xunit;

namespace EricksonLopez.Idempotency.AspNetCore.Tests;

public sealed class AdversarialM1VerificationTests
{
    [Fact]
    public void API_001_Scope_Equality_Vs_Ordering_Contract_Violation()
    {
        // Challenge API-001 (remediated):
        // Value equality (==, Equals) uses ordinal comparison.
        // Ordering (CompareTo) now consistently uses ordinal comparison.
        var scopeUpper = new IdempotencyScope("CHECKOUT");
        var scopeLower = new IdempotencyScope("checkout");

        int comparison = scopeUpper.CompareTo(scopeLower);
        bool equalsMethod = scopeUpper.Equals(scopeLower);
        bool equalsOperator = scopeUpper == scopeLower;
        int hashUpper = scopeUpper.GetHashCode();
        int hashLower = scopeLower.GetHashCode();

        comparison.Should().NotBe(0, "CompareTo is now case-sensitive Ordinal matching Equals");
        equalsMethod.Should().BeFalse("record struct auto-generated Equals is case-sensitive");
        equalsOperator.Should().BeFalse("record struct auto-generated == is case-sensitive");
        (hashUpper == hashLower).Should().BeFalse("Hash codes differ because of case-sensitivity");

        var hashSet = new HashSet<IdempotencyScope> { scopeUpper, scopeLower };
        var sortedSet = new SortedSet<IdempotencyScope> { scopeUpper, scopeLower };

        hashSet.Count.Should().Be(2, "HashSet sees them as distinct elements");
        sortedSet.Count.Should().Be(2, "SortedSet sees them as distinct elements consistent with CompareTo");
    }

    [Fact]
    public void API_005_Delimiter_Injection_In_IdempotencyFingerprintHasher()
    {
        // Challenge API-005 (remediated):
        // Length-prefixed encoding eliminates delimiter collisions
        string hash1 = IdempotencyFingerprintHasher.Compute("v1:checkout", "orders", "tenant-1", null, []);
        string hash2 = IdempotencyFingerprintHasher.Compute("v1", "checkout:orders", "tenant-1", null, []);

        hash1.Should().NotBe(hash2, "Length-prefixed tokens prevent delimiter collision between operation and scope");

        string hash3 = IdempotencyFingerprintHasher.Compute("orders", "v1:process", "tenant-1", null, []);
        string hash4 = IdempotencyFingerprintHasher.Compute("orders:v1", "process", "tenant-1", null, []);
        hash3.Should().NotBe(hash4, "Length-prefixed tokens prevent delimiter collision between orders and process");
    }

    [Fact]
    public async Task API_002_MinimalApi_IResult_Response_Buffering_Wiping_Bug()
    {
        // Challenge API-002 (remediated):
        // When endpoint returns IResult, filter executes IResult.ExecuteAsync into capturedStream before reading body
        var testTenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions { StoreResponseBody = true };
        var filter = new IdempotentEndpointFilter(store, options);

        var httpContext = new DefaultHttpContext();
        httpContext.Items["TenantId"] = testTenant;
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/api/orders";
        httpContext.Request.Headers["Idempotency-Key"] = "KEY-MINIMAL-API-TEST-1";
        httpContext.Response.Body = new MemoryStream();
        var endpointContext = new DefaultEndpointFilterInvocationContext(httpContext);

        var result = await filter.InvokeAsync(endpointContext, ctx =>
        {
            ctx.HttpContext.Response.StatusCode = 200;
            return ValueTask.FromResult<object?>(new TestJsonResult());
        });

        if (result is IResult httpResult)
        {
            await httpResult.ExecuteAsync(httpContext);
        }

        httpContext.Response.Body.Position = 0;
        using var reader = new StreamReader(httpContext.Response.Body);
        var initialResponseBody = await reader.ReadToEndAsync();
        initialResponseBody.Should().Contain("12345", "Original request did receive the rendered JSON");

        // Verify stored response in idempotency store
        var replayClaim = await store.TryAcquireAsync(
            testTenant,
            "/api/orders",
            new IdempotencyKey("KEY-MINIMAL-API-TEST-1"),
            IdempotencyFingerprintHasher.Compute("POST", "/api/orders", testTenant.ToString(), null, []),
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7));

        replayClaim.Status.Should().Be(ClaimResultStatus.CompletedReplay);
        replayClaim.CachedResponse.Should().NotBeNull();
        replayClaim.CachedResponse!.Body.Length.Should().BeGreaterThan(0, "IdempotentEndpointFilter persisted the rendered JSON body");

        // Simulate a replay request through the filter
        var replayHttpContext = new DefaultHttpContext();
        replayHttpContext.Items["TenantId"] = testTenant;
        replayHttpContext.Request.Method = "POST";
        replayHttpContext.Request.Path = "/api/orders";
        replayHttpContext.Request.Headers["Idempotency-Key"] = "KEY-MINIMAL-API-TEST-1";
        replayHttpContext.Response.Body = new MemoryStream();
        var replayEndpointContext = new DefaultEndpointFilterInvocationContext(replayHttpContext);

        var replayResult = await filter.InvokeAsync(replayEndpointContext, ctx =>
        {
            throw new InvalidOperationException("Endpoint delegate must NOT be called on replay!");
        });

        replayResult.Should().BeOfType<EmptyHttpResult>();
        replayHttpContext.Response.Body.Length.Should().BeGreaterThan(0, "Replay client received cached response");
    }

    private sealed class TestJsonResult : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) =>
            httpContext.Response.WriteAsync("{\"orderId\":12345,\"status\":\"Confirmed\"}");
    }
}
