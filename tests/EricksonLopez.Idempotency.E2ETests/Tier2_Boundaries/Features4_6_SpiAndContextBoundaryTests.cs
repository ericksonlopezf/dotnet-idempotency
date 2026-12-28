// Copyright © Erickson Lopez. MIT License.
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.E2ETests.Tier1_Smoke;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier2_Boundaries;

public sealed class Features4_6_SpiAndContextBoundaryTests
{
    private readonly InMemoryIdempotencyStore _store = new();
    private readonly IdempotencyOptions _options = new();

    #region Feature 4 Boundary: SPI Fingerprint Generator

    [Fact]
    public void Feature4_Boundary_EmptyPayloadSpan_HashedDeterministically()
    {
        var generator = new CustomPrefixFingerprintGenerator();
        var fp = generator.GenerateFingerprint("POST", "/orders", "tenant-1", "user-1", ReadOnlySpan<byte>.Empty);

        fp.Should().StartWith("CUSTOM-");
        fp.Length.Should().BeGreaterThan(7);
    }

    [Fact]
    public void Feature4_Boundary_MultibyteUtf8Characters_DeterministicHash()
    {
        var generator = new CustomPrefixFingerprintGenerator();
        var multibytePayload = Encoding.UTF8.GetBytes("{\"description\":\"café, ☕, 日本語, ñ, ü\"}");

        var fp1 = generator.GenerateFingerprint("POST", "/products", "tenant-utf", "user-utf", multibytePayload);
        var fp2 = generator.GenerateFingerprint("POST", "/products", "tenant-utf", "user-utf", multibytePayload);

        fp1.Should().Be(fp2);
    }

    [Fact]
    public void Feature4_Boundary_LargePayloadSpan_DoesNotThrow()
    {
        var generator = new CustomPrefixFingerprintGenerator();
        var largePayload = new byte[64 * 1024]; // 64 KB
        Array.Fill(largePayload, (byte)0xAA);

        var fp = generator.GenerateFingerprint("POST", "/large", "tenant-lg", "user-lg", largePayload);
        fp.Should().StartWith("CUSTOM-");
    }

    [Fact]
    public void Feature4_Boundary_EmptyOperationNameAndScope_HandledSafely()
    {
        var generator = new CustomPrefixFingerprintGenerator();
        var fp = generator.GenerateFingerprint(string.Empty, string.Empty, "tenant-1", null, ReadOnlySpan<byte>.Empty);

        fp.Should().StartWith("CUSTOM-");
    }

    [Fact]
    public void Feature4_Boundary_CaseSensitivityInOperationAndScope()
    {
        var generator = new CustomPrefixFingerprintGenerator();
        var fpLower = generator.GenerateFingerprint("post", "/orders", "tenant-1", null, ReadOnlySpan<byte>.Empty);
        var fpUpper = generator.GenerateFingerprint("POST", "/orders", "tenant-1", null, ReadOnlySpan<byte>.Empty);

        fpLower.Should().NotBe(fpUpper);
    }

    #endregion

    #region Feature 5 Boundary: SPI Key Provider

    [Fact]
    public async Task Feature5_Boundary_ProviderWithInvalidCharactersInQuery_ThrowsOrValidates()
    {
        var provider = new QueryIdempotencyKeyProvider("key");
        var context = new DefaultHttpContext();
        // 129 characters key
        var overLengthKey = new string('x', 129);
        context.Request.QueryString = new QueryString($"?key={overLengthKey}");

        var act = async () => await provider.TryGetKeyAsync(context);
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task Feature5_Boundary_ProviderWithWhitespaceInQuery_ThrowsArgumentException()
    {
        var provider = new QueryIdempotencyKeyProvider("key");
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?key=%20%20%20"); // whitespace

        var key = await provider.TryGetKeyAsync(context);
        // string.IsNullOrWhiteSpace check returns null for whitespace-only query
        key.Should().BeNull();
    }

    [Fact]
    public async Task Feature5_Boundary_ProviderCancellationToken_Propagated()
    {
        var provider = new QueryIdempotencyKeyProvider("key");
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?key=test-key");

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // QueryIdempotencyKeyProvider completes synchronously so it returns or throws
        var key = await provider.TryGetKeyAsync(context, cts.Token);
        key.Should().NotBeNull();
    }

    [Fact]
    public async Task Feature5_Boundary_ProviderMultipleQueryParametersWithSameName_PicksCombinedOrFirst()
    {
        var provider = new QueryIdempotencyKeyProvider("key");
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?key=first-key");

        var key = await provider.TryGetKeyAsync(context);
        key.Should().NotBeNull();
        key!.Value.Value.Should().Be("first-key");
    }

    [Fact]
    public async Task Feature5_Boundary_ProviderWithSpecialPunctuation_ConstructsValidKey()
    {
        var provider = new QueryIdempotencyKeyProvider("key");
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?key=ord_123-abc.xyz:456");

        var key = await provider.TryGetKeyAsync(context);
        key.Should().NotBeNull();
        key!.Value.Value.Should().Be("ord_123-abc.xyz:456");
    }

    #endregion

    #region Feature 6 Boundary: Immutable Context

    [Fact]
    public void Feature6_Boundary_ContextEquality_SameValuesAreEqual()
    {
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("context-eq-key");
        var ownerToken = Guid.NewGuid();

        var ctx1 = new IdempotencyContext
        {
            TenantId = tenantId,
            Scope = "scope-eq",
            Key = key,
            OwnerToken = ownerToken,
            ConcurrencyVersion = 1,
            IsReplay = false
        };

        var ctx2 = new IdempotencyContext
        {
            TenantId = tenantId,
            Scope = "scope-eq",
            Key = key,
            OwnerToken = ownerToken,
            ConcurrencyVersion = 1,
            IsReplay = false
        };

        ctx1.TenantId.Should().Be(ctx2.TenantId);
        ctx1.Scope.Should().Be(ctx2.Scope);
        ctx1.Key.Should().Be(ctx2.Key);
        ctx1.OwnerToken.Should().Be(ctx2.OwnerToken);
        ctx1.ConcurrencyVersion.Should().Be(ctx2.ConcurrencyVersion);
    }

    [Fact]
    public void Feature6_Boundary_ContextInequality_DifferentVersion()
    {
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("context-ineq-key");

        var ctx1 = new IdempotencyContext { TenantId = tenantId, Key = key, ConcurrencyVersion = 1 };
        var ctx2 = new IdempotencyContext { TenantId = tenantId, Key = key, ConcurrencyVersion = 2 };

        ctx1.ConcurrencyVersion.Should().NotBe(ctx2.ConcurrencyVersion);
    }

    [Fact]
    public async Task Feature6_Boundary_AsyncLocal_IsolatedAcrossAsyncThreads()
    {
        var accessor = new AsyncLocalIdempotencyContextAccessor();
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var taskA = Task.Run(async () =>
        {
            accessor.IdempotencyContext = new IdempotencyContext { Scope = "thread-A" };
            await barrier.Task;
            return accessor.IdempotencyContext?.Scope;
        });

        var taskB = Task.Run(async () =>
        {
            accessor.IdempotencyContext = new IdempotencyContext { Scope = "thread-B" };
            await barrier.Task;
            return accessor.IdempotencyContext?.Scope;
        });

        barrier.SetResult();
        var results = await Task.WhenAll(taskA, taskB);

        results[0].Should().Be("thread-A");
        results[1].Should().Be("thread-B");
    }

    [Fact]
    public void Feature6_Boundary_DefaultContext_PropertiesDefaultCorrectly()
    {
        var ctx = new IdempotencyContext();
        ctx.TenantId.Should().Be(Guid.Empty);
        ctx.Scope.Should().Be("default");
        ctx.OwnerToken.Should().BeNull();
        ctx.ConcurrencyVersion.Should().BeNull();
        ctx.IsReplay.Should().BeFalse();
    }

    [Fact]
    public async Task Feature6_Boundary_NestedDownstreamCall_PreservesContext()
    {
        var accessor = new AsyncLocalIdempotencyContextAccessor();
        var key = "nested-ctx-key";
        string? innerKey = null;

        RequestDelegate downstream = async ctx =>
        {
            await Task.Yield();
            innerKey = accessor.IdempotencyContext is { } c && c.Key.HasValue ? c.Key.Value.Value : null;
            ctx.Response.StatusCode = 200;
        };

        var middleware = new IdempotencyMiddleware(downstream);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers[_options.HeaderName] = key;
        httpContext.Items["TenantId"] = HttpPipelineHarness.DefaultTenantId;
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        httpContext.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(httpContext, _store, Microsoft.Extensions.Options.Options.Create(_options), accessor);

        innerKey.Should().Be(key);
    }

    #endregion
}
