// Copyright © Erickson Lopez. MIT License.
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier1_Smoke;

public sealed class CustomPrefixFingerprintGenerator : IIdempotencyFingerprintGenerator
{
    public string GenerateFingerprint(
        string operationName,
        string scope,
        string tenantId,
        string? authenticatedSubject,
        ReadOnlySpan<byte> payloadBytes)
    {
        var raw = $"{operationName}:{scope}:{tenantId}:{authenticatedSubject}:{payloadBytes.Length}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return "CUSTOM-" + Convert.ToHexString(hash);
    }
}

public sealed class QueryIdempotencyKeyProvider : IIdempotencyKeyProvider<HttpContext>
{
    private readonly string _paramName;

    public QueryIdempotencyKeyProvider(string paramName = "idempotency_key")
    {
        _paramName = paramName;
    }

    public ValueTask<IdempotencyKey?> TryGetKeyAsync(HttpContext context, CancellationToken cancellationToken = default)
    {
        if (context.Request.Query.TryGetValue(_paramName, out var values) && !string.IsNullOrWhiteSpace(values))
        {
            return ValueTask.FromResult<IdempotencyKey?>(new IdempotencyKey(values.ToString()));
        }

        return ValueTask.FromResult<IdempotencyKey?>(null);
    }
}

public sealed class Features4_6_SpiAndContextFeatureTests
{
    private readonly InMemoryIdempotencyStore _store = new();
    private readonly IdempotencyOptions _options = new();

    #region Feature 4: SPI Fingerprint Generator Integration

    [Fact]
    public void Feature4_CustomGenerator_GeneratesExpectedDeterministicPrefix()
    {
        var generator = new CustomPrefixFingerprintGenerator();
        var payload = Encoding.UTF8.GetBytes("{\"test\":123}");

        var fp1 = generator.GenerateFingerprint("POST", "/test", "tenant-1", "user-1", payload);
        var fp2 = generator.GenerateFingerprint("POST", "/test", "tenant-1", "user-1", payload);

        fp1.Should().StartWith("CUSTOM-");
        fp1.Should().Be(fp2);
    }

    [Fact]
    public void Feature4_CustomGenerator_PayloadLengthChange_AltersFingerprint()
    {
        var generator = new CustomPrefixFingerprintGenerator();
        var payload1 = Encoding.UTF8.GetBytes("{\"test\":1}");
        var payload2 = Encoding.UTF8.GetBytes("{\"test\":12345}");

        var fp1 = generator.GenerateFingerprint("POST", "/test", "tenant-1", "user-1", payload1);
        var fp2 = generator.GenerateFingerprint("POST", "/test", "tenant-1", "user-1", payload2);

        fp1.Should().NotBe(fp2);
    }

    [Fact]
    public void Feature4_DefaultHasher_ImplementsSPIContractDirectly()
    {
        IIdempotencyFingerprintGenerator defaultGenerator = new IdempotencyFingerprintHasher();
        var payload = Encoding.UTF8.GetBytes("{\"orderId\":99}");

        var fingerprint = defaultGenerator.GenerateFingerprint("POST", "/orders", "tenant-alpha", "sub-1", payload);

        fingerprint.Should().NotBeNullOrWhiteSpace();
        fingerprint.Length.Should().Be(64);
    }

    [Fact]
    public void Feature4_CustomGenerator_HandlesNullAuthenticatedSubject()
    {
        var generator = new CustomPrefixFingerprintGenerator();
        var payload = Encoding.UTF8.GetBytes("{}");

        var fp = generator.GenerateFingerprint("GET", "/query", "tenant-beta", null, payload);

        fp.Should().StartWith("CUSTOM-");
    }

    [Fact]
    public async Task Feature4_StoreAcquireWithCustomFingerprint_PersistsAndValidates()
    {
        var generator = new CustomPrefixFingerprintGenerator();
        var customFp = generator.GenerateFingerprint("POST", "/checkout", "tenant-1", "user-1", Encoding.UTF8.GetBytes("{}"));

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f4-custom-fp-key");

        var claim1 = await _store.TryAcquireAsync(tenantId, "/checkout", key, customFp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        // Conflict check with different custom fp
        var differentFp = generator.GenerateFingerprint("POST", "/checkout", "tenant-1", "user-2", Encoding.UTF8.GetBytes("{}"));
        var claim2 = await _store.TryAcquireAsync(tenantId, "/checkout", key, differentFp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim2.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);
    }

    #endregion

    #region Feature 5: SPI Key Provider Integration

    [Fact]
    public async Task Feature5_CustomKeyProvider_ResolvesKeyFromQueryString()
    {
        var provider = new QueryIdempotencyKeyProvider("key");
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?key=query-idempotency-key-1");

        var key = await provider.TryGetKeyAsync(context);

        key.Should().NotBeNull();
        key!.Value.Value.Should().Be("query-idempotency-key-1");
    }

    [Fact]
    public async Task Feature5_CustomKeyProvider_MissingParameter_ReturnsNull()
    {
        var provider = new QueryIdempotencyKeyProvider("key");
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?other=value");

        var key = await provider.TryGetKeyAsync(context);

        key.Should().BeNull();
    }

    [Fact]
    public async Task Feature5_CustomKeyProvider_EmptyParameter_ReturnsNull()
    {
        var provider = new QueryIdempotencyKeyProvider("key");
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?key=");

        var key = await provider.TryGetKeyAsync(context);

        key.Should().BeNull();
    }

    [Fact]
    public async Task Feature5_CustomKeyProvider_InjectableIntoDI()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IIdempotencyKeyProvider<HttpContext>>(new QueryIdempotencyKeyProvider("tx_key"));
        var provider = services.BuildServiceProvider().GetRequiredService<IIdempotencyKeyProvider<HttpContext>>();

        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?tx_key=di-resolved-key");

        var resolvedKey = await provider.TryGetKeyAsync(context);
        resolvedKey.Should().NotBeNull();
        resolvedKey!.Value.Value.Should().Be("di-resolved-key");
    }

    [Fact]
    public async Task Feature5_CustomKeyProvider_WithHttpPipelineExecution()
    {
        // Verify key resolved via provider coordinates cleanly with idempotency store
        var provider = new QueryIdempotencyKeyProvider("idempotency_token");
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?idempotency_token=pipeline-key-55");

        var resolvedKey = await provider.TryGetKeyAsync(context);
        resolvedKey.Should().NotBeNull();

        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, resolvedKey!.Value.Value);
        resp1.StatusCode.Should().Be(StatusCodes.Status201Created);

        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, resolvedKey!.Value.Value);
        resp2.StatusCode.Should().Be(StatusCodes.Status201Created);
        resp2.Headers.Should().ContainKey("X-Idempotency-Replayed");
    }

    #endregion

    #region Feature 6: Immutable IdempotencyContext

    [Fact]
    public void Feature6_ContextRecord_MaintainsFieldInvariants()
    {
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("context-key-1");
        var ownerToken = Guid.NewGuid();

        var context = new IdempotencyContext
        {
            TenantId = tenantId,
            Scope = "scope-context",
            Key = key,
            OwnerToken = ownerToken,
            ConcurrencyVersion = 2,
            IsReplay = false
        };

        context.TenantId.Should().Be(tenantId);
        context.Scope.Should().Be("scope-context");
        context.Key.Should().Be(key);
        context.OwnerToken.Should().Be(ownerToken);
        context.ConcurrencyVersion.Should().Be(2);
        context.IsReplay.Should().BeFalse();
    }

    [Fact]
    public void Feature6_ContextClass_MaintainsFieldInvariants()
    {
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("context-key-1");
        var ownerToken = Guid.NewGuid();

        var context1 = new IdempotencyContext
        {
            TenantId = tenantId,
            Scope = "scope-1",
            Key = key,
            OwnerToken = ownerToken,
            ConcurrencyVersion = 1,
            IsReplay = false
        };

        var context2 = new IdempotencyContext
        {
            TenantId = context1.TenantId,
            Scope = context1.Scope,
            Key = context1.Key,
            OwnerToken = context1.OwnerToken,
            ConcurrencyVersion = 5,
            IsReplay = true
        };

        context1.IsReplay.Should().BeFalse();
        context2.IsReplay.Should().BeTrue();
        context2.ConcurrencyVersion.Should().Be(5);
        context1.TenantId.Should().Be(context2.TenantId);
    }

    [Fact]
    public async Task Feature6_AmbientContext_PropagatedToDownstreamHandler()
    {
        var contextAccessor = new AsyncLocalIdempotencyContextAccessor();
        var optionsAccessor = Options.Create(_options);
        var key = "context-ambient-key";

        IdempotencyContext? capturedContext = null;

        RequestDelegate downstream = ctx =>
        {
            capturedContext = contextAccessor.IdempotencyContext;
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        };

        var middleware = new IdempotencyMiddleware(downstream);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = "/api/v1/context";
        httpContext.Request.Headers[_options.HeaderName] = key;
        httpContext.Items["TenantId"] = HttpPipelineHarness.DefaultTenantId;
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        httpContext.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(httpContext, _store, optionsAccessor, contextAccessor);

        capturedContext.Should().NotBeNull();
        capturedContext!.Key.Should().NotBeNull();
        capturedContext.Key!.Value.Value.Should().Be(key);
        capturedContext.TenantId.Should().Be(HttpPipelineHarness.DefaultTenantId);
        capturedContext.IsReplay.Should().BeFalse();
    }

    [Fact]
    public async Task Feature6_AmbientContext_ClearedAfterPipelineExecution()
    {
        var contextAccessor = new AsyncLocalIdempotencyContextAccessor();
        var optionsAccessor = Options.Create(_options);
        var key = "context-cleanup-key";

        RequestDelegate downstream = ctx =>
        {
            contextAccessor.IdempotencyContext.Should().NotBeNull();
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        };

        var middleware = new IdempotencyMiddleware(downstream);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers[_options.HeaderName] = key;
        httpContext.Items["TenantId"] = HttpPipelineHarness.DefaultTenantId;
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        httpContext.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(httpContext, _store, optionsAccessor, contextAccessor);

        contextAccessor.IdempotencyContext.Should().BeNull("Context must be cleaned up in finally block");
    }

    [Fact]
    public async Task Feature6_AmbientContext_ClearedEvenOnDownstreamException()
    {
        var contextAccessor = new AsyncLocalIdempotencyContextAccessor();
        var optionsAccessor = Options.Create(_options);
        var key = "context-exception-key";

        RequestDelegate downstream = _ => throw new InvalidOperationException("Simulated downstream error");

        var middleware = new IdempotencyMiddleware(downstream);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers[_options.HeaderName] = key;
        httpContext.Items["TenantId"] = HttpPipelineHarness.DefaultTenantId;
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        httpContext.Response.Body = new MemoryStream();

        var act = async () => await middleware.InvokeAsync(httpContext, _store, optionsAccessor, contextAccessor);
        await act.Should().ThrowAsync<InvalidOperationException>();

        contextAccessor.IdempotencyContext.Should().BeNull("Context must be cleared even after downstream failure");
    }

    #endregion
}
