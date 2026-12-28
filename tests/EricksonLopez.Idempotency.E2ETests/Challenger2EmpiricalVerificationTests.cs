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
using EricksonLopez.Idempotency.Mediator;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests;

public sealed class ChallengerCustomFingerprintGenerator : IIdempotencyFingerprintGenerator
{
    public int InvocationCount { get; private set; }
    public string? LastOperationName { get; private set; }
    public string? LastScope { get; private set; }

    public string GenerateFingerprint(
        string operationName,
        string scope,
        string tenantId,
        string? authenticatedSubject,
        ReadOnlySpan<byte> payloadBytes)
    {
        InvocationCount++;
        LastOperationName = operationName;
        LastScope = scope;

        var raw = $"{operationName}|{scope}|{tenantId}|{authenticatedSubject}|{payloadBytes.Length}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
        return "SPI-CUSTOM-FP:" + hash;
    }
}

public sealed class ChallengerPrecedenceKeyProvider : IIdempotencyKeyProvider<HttpContext>
{
    private readonly IdempotencyKey? _keyToReturn;
    public int InvocationCount { get; private set; }

    public ChallengerPrecedenceKeyProvider(IdempotencyKey? keyToReturn)
    {
        _keyToReturn = keyToReturn;
    }

    public ValueTask<IdempotencyKey?> TryGetKeyAsync(HttpContext context, CancellationToken cancellationToken = default)
    {
        InvocationCount++;
        return ValueTask.FromResult(_keyToReturn);
    }
}

public sealed class Challenger2EmpiricalVerificationTests
{
    private readonly InMemoryIdempotencyStore _store = new();
    private readonly Guid _tenantId = Guid.Parse("99999999-9999-9999-9999-999999999999");

    #region Challenge 1: IIdempotencyFingerprintGenerator SPI

    [Fact]
    public async Task Challenge1_FingerprintGenerator_Middleware_UsesCustomGenerator()
    {
        var customGenerator = new ChallengerCustomFingerprintGenerator();
        var options = new IdempotencyOptions();
        var optionsAccessor = Options.Create(options);
        var key = new IdempotencyKey("KEY-MW-CUSTOM-FP");

        var context = new DefaultHttpContext();
        context.Request.Path = "/api/v1/custom-fp";
        context.Request.Method = "POST";
        context.Request.Headers[options.HeaderName] = key.Value;
        context.Items["TenantId"] = _tenantId;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"test\":\"data\"}"));
        context.Response.Body = new MemoryStream();

        var middleware = new IdempotencyMiddleware(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("{\"result\":\"ok\"}");
        });

        await middleware.InvokeAsync(
            context,
            _store,
            optionsAccessor,
            contextAccessor: null,
            fingerprintGenerator: customGenerator);

        // 1. Verify custom generator was invoked
        customGenerator.InvocationCount.Should().Be(1);

        // 2. Verify stored claim uses the custom fingerprint
        var defaultHasher = new IdempotencyFingerprintHasher();
        var defaultFp = defaultHasher.GenerateFingerprint("POST", "/api/v1/custom-fp", _tenantId.ToString(), null, Encoding.UTF8.GetBytes("{\"test\":\"data\"}"));

        // Attempting acquire with default fingerprint must report FingerprintMismatch
        var claimDefault = await _store.TryAcquireAsync(_tenantId, "/api/v1/custom-fp", key, defaultFp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimDefault.Status.Should().Be(ClaimResultStatus.FingerprintMismatch, "Store was populated with custom fingerprint, so default hasher fingerprint must conflict");

        // Attempting acquire with custom fingerprint must successfully replay
        var expectedCustomFp = customGenerator.GenerateFingerprint("POST", "/api/v1/custom-fp", _tenantId.ToString(), null, Encoding.UTF8.GetBytes("{\"test\":\"data\"}"));
        var claimCustom = await _store.TryAcquireAsync(_tenantId, "/api/v1/custom-fp", key, expectedCustomFp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimCustom.Status.Should().Be(ClaimResultStatus.CompletedReplay, "Store must match the custom generator's fingerprint");
    }

    [Fact]
    public async Task Challenge1_FingerprintGenerator_EndpointFilter_UsesCustomGenerator()
    {
        var customGenerator = new ChallengerCustomFingerprintGenerator();
        var options = new IdempotencyOptions { StoreResponseBody = true };
        var key = new IdempotencyKey("KEY-EF-CUSTOM-FP");

        var filter = new IdempotentEndpointFilter(
            _store,
            options,
            contextAccessor: null,
            fingerprintGenerator: customGenerator);

        var httpContext = new DefaultHttpContext();
        httpContext.Items["TenantId"] = _tenantId;
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/minimal/fp";
        httpContext.Request.Headers[options.HeaderName] = key.Value;
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"action\":\"filter\"}"));
        httpContext.Response.Body = new MemoryStream();

        var endpointContext = new DefaultEndpointFilterInvocationContext(httpContext);

        var result = await filter.InvokeAsync(endpointContext, async ctx =>
        {
            ctx.HttpContext.Response.StatusCode = 200;
            await ctx.HttpContext.Response.WriteAsync("{\"filtered\":\"yes\"}");
            return Results.Empty;
        });

        // 1. Verify custom generator was called
        customGenerator.InvocationCount.Should().Be(1);

        // 2. Verify store fingerprint
        var defaultHasher = new IdempotencyFingerprintHasher();
        var defaultFp = defaultHasher.GenerateFingerprint("POST", "/minimal/fp", _tenantId.ToString(), null, Encoding.UTF8.GetBytes("{\"action\":\"filter\"}"));

        var claimDefault = await _store.TryAcquireAsync(_tenantId, "/minimal/fp", key, defaultFp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimDefault.Status.Should().Be(ClaimResultStatus.FingerprintMismatch, "Endpoint filter must have saved custom generator's fingerprint");

        var expectedCustomFp = customGenerator.GenerateFingerprint("POST", "/minimal/fp", _tenantId.ToString(), null, Encoding.UTF8.GetBytes("{\"action\":\"filter\"}"));
        var claimCustom = await _store.TryAcquireAsync(_tenantId, "/minimal/fp", key, expectedCustomFp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimCustom.Status.Should().Be(ClaimResultStatus.CompletedReplay);
    }

    [Fact]
    public async Task Challenge1_FingerprintGenerator_Mediator_UsesCustomGenerator()
    {
        var customGenerator = new ChallengerCustomFingerprintGenerator();
        var options = new IdempotencyOptions
        {
            DefaultLeaseDuration = TimeSpan.FromMinutes(2),
            DefaultRetentionDuration = TimeSpan.FromDays(7)
        };
        var policy = new DefaultIdempotencyPolicy(options);
        var serializer = new SystemTextJsonIdempotencySerializer();
        var contextAccessor = new AsyncLocalIdempotencyContextAccessor();
        var engine = new IdempotencyEngine(
            _store,
            policy,
            serializer,
            contextAccessor,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IdempotencyEngine>.Instance);

        var behavior = new IdempotencyPipelineBehavior<E2EOrderCommand, E2EOrderResult>(
            engine,
            serializer,
            customGenerator);

        var key = new IdempotencyKey("KEY-MED-CUSTOM-FP");
        var command = new E2EOrderCommand(key, "item-999", 49.99m, _tenantId);
        var next = new E2ENext<E2EOrderResult>(() => ValueTask.FromResult(new E2EOrderResult("ord-999", "Done", 49.99m)));

        var result = await behavior.Handle(command, next, CancellationToken.None);
        result.OrderId.Should().Be("ord-999");

        // 1. Verify custom generator was invoked
        customGenerator.InvocationCount.Should().Be(1);

        // 2. Verify store has custom fingerprint
        var scope = typeof(E2EOrderCommand).FullName!;
        var payloadBytes = serializer.Serialize(command);
        var defaultHasher = new IdempotencyFingerprintHasher();
        var defaultFp = defaultHasher.GenerateFingerprint(typeof(E2EOrderCommand).Name, scope, _tenantId.ToString(), null, payloadBytes);

        var claimDefault = await _store.TryAcquireAsync(_tenantId, scope, key, defaultFp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimDefault.Status.Should().Be(ClaimResultStatus.FingerprintMismatch, "Mediator behavior must record custom fingerprint in store");

        var expectedCustomFp = customGenerator.GenerateFingerprint(typeof(E2EOrderCommand).Name, scope, _tenantId.ToString(), null, payloadBytes);
        var claimCustom = await _store.TryAcquireAsync(_tenantId, scope, key, expectedCustomFp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimCustom.Status.Should().Be(ClaimResultStatus.CompletedReplay);
    }

    #endregion

    #region Challenge 2: IIdempotencyKeyProvider<HttpContext> SPI Precedence

    [Fact]
    public async Task Challenge2_KeyProvider_TakesPrecedence_Over_HttpHeader_Middleware()
    {
        var headerKey = new IdempotencyKey("KEY-FROM-HEADER-MW");
        var providerKey = new IdempotencyKey("KEY-FROM-PROVIDER-MW");

        var keyProvider = new ChallengerPrecedenceKeyProvider(providerKey);
        var options = new IdempotencyOptions();
        var optionsAccessor = Options.Create(options);

        var context = new DefaultHttpContext();
        context.Request.Path = "/api/v1/precedence-mw";
        context.Request.Method = "POST";
        context.Request.Headers[options.HeaderName] = headerKey.Value;
        context.Items["TenantId"] = _tenantId;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        context.Response.Body = new MemoryStream();

        var middleware = new IdempotencyMiddleware(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("{\"status\":\"ok\"}");
        });

        await middleware.InvokeAsync(
            context,
            _store,
            optionsAccessor,
            contextAccessor: null,
            fingerprintGenerator: null,
            keyProvider: keyProvider);

        // 1. Verify provider was queried
        keyProvider.InvocationCount.Should().Be(1);

        // 2. Verify store recorded the PROVIDER key, NOT the HEADER key
        var defaultHasher = new IdempotencyFingerprintHasher();
        var fp = defaultHasher.GenerateFingerprint("POST", "/api/v1/precedence-mw", _tenantId.ToString(), null, Encoding.UTF8.GetBytes("{}"));

        // Checking headerKey in store -> should NOT be found (AcquiredNew because never touched)
        var claimHeader = await _store.TryAcquireAsync(_tenantId, "/api/v1/precedence-mw", headerKey, fp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimHeader.Status.Should().Be(ClaimResultStatus.AcquiredNew, "The header key should NEVER have been acquired in store");

        // Checking providerKey in store -> should be CompletedReplay!
        var claimProvider = await _store.TryAcquireAsync(_tenantId, "/api/v1/precedence-mw", providerKey, fp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimProvider.Status.Should().Be(ClaimResultStatus.CompletedReplay, "The provider key MUST have been acquired and completed in store");
    }

    [Fact]
    public async Task Challenge2_KeyProvider_TakesPrecedence_Over_HttpHeader_EndpointFilter()
    {
        var headerKey = new IdempotencyKey("KEY-FROM-HEADER-EF");
        var providerKey = new IdempotencyKey("KEY-FROM-PROVIDER-EF");

        var keyProvider = new ChallengerPrecedenceKeyProvider(providerKey);
        var options = new IdempotencyOptions { StoreResponseBody = true };

        var filter = new IdempotentEndpointFilter(
            _store,
            options,
            contextAccessor: null,
            fingerprintGenerator: null,
            keyProvider: keyProvider);

        var httpContext = new DefaultHttpContext();
        httpContext.Items["TenantId"] = _tenantId;
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/minimal/precedence";
        httpContext.Request.Headers[options.HeaderName] = headerKey.Value;
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        httpContext.Response.Body = new MemoryStream();

        var endpointContext = new DefaultEndpointFilterInvocationContext(httpContext);

        await filter.InvokeAsync(endpointContext, async ctx =>
        {
            ctx.HttpContext.Response.StatusCode = 200;
            await ctx.HttpContext.Response.WriteAsync("{\"status\":\"filtered\"}");
            return Results.Empty;
        });

        // 1. Verify provider was queried
        keyProvider.InvocationCount.Should().Be(1);

        // 2. Verify store recorded the PROVIDER key, NOT the HEADER key
        var defaultHasher = new IdempotencyFingerprintHasher();
        var fp = defaultHasher.GenerateFingerprint("POST", "/minimal/precedence", _tenantId.ToString(), null, Encoding.UTF8.GetBytes("{}"));

        var claimHeader = await _store.TryAcquireAsync(_tenantId, "/minimal/precedence", headerKey, fp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimHeader.Status.Should().Be(ClaimResultStatus.AcquiredNew, "Header key was not used");

        var claimProvider = await _store.TryAcquireAsync(_tenantId, "/minimal/precedence", providerKey, fp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimProvider.Status.Should().Be(ClaimResultStatus.CompletedReplay, "Provider key took precedence over header");
    }

    [Fact]
    public async Task Challenge2_KeyProvider_ReturnsNull_FallsBackTo_HttpHeader()
    {
        var headerKey = new IdempotencyKey("KEY-FALLBACK-HEADER");
        var nullKeyProvider = new ChallengerPrecedenceKeyProvider(null);
        var options = new IdempotencyOptions();
        var optionsAccessor = Options.Create(options);

        var context = new DefaultHttpContext();
        context.Request.Path = "/api/v1/fallback";
        context.Request.Method = "POST";
        context.Request.Headers[options.HeaderName] = headerKey.Value;
        context.Items["TenantId"] = _tenantId;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        context.Response.Body = new MemoryStream();

        var middleware = new IdempotencyMiddleware(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("{\"fallback\":\"ok\"}");
        });

        await middleware.InvokeAsync(
            context,
            _store,
            optionsAccessor,
            contextAccessor: null,
            fingerprintGenerator: null,
            keyProvider: nullKeyProvider);

        nullKeyProvider.InvocationCount.Should().Be(1);

        var defaultHasher = new IdempotencyFingerprintHasher();
        var fp = defaultHasher.GenerateFingerprint("POST", "/api/v1/fallback", _tenantId.ToString(), null, Encoding.UTF8.GetBytes("{}"));

        var claim = await _store.TryAcquireAsync(_tenantId, "/api/v1/fallback", headerKey, fp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim.Status.Should().Be(ClaimResultStatus.CompletedReplay, "When key provider returns null, pipeline falls back to header key");
    }

    #endregion

    #region Challenge 3: DefaultIdempotencyPolicy.IsCacheableStatusCode (HTTP 400)

    [Theory]
    [InlineData(400, false, true)]   // When CacheOnlySuccessResponses = false, 400 IS cacheable
    [InlineData(400, true, false)]   // When CacheOnlySuccessResponses = true, 400 is NOT cacheable
    [InlineData(200, true, true)]    // 200 is always cacheable
    [InlineData(200, false, true)]
    [InlineData(422, false, true)]   // When CacheOnlySuccessResponses = false, 422 IS cacheable
    [InlineData(422, true, false)]   // When CacheOnlySuccessResponses = true, 422 is NOT cacheable
    [InlineData(500, false, true)]   // When CacheOnlySuccessResponses = false, 500 IS cacheable
    [InlineData(500, true, false)]   // When CacheOnlySuccessResponses = true, 500 is NOT cacheable
    public void Challenge3_Policy_IsCacheableStatusCode_EvaluatesExpectedly(
        int statusCode,
        bool cacheOnlySuccess,
        bool expectedCacheable)
    {
        var options = new IdempotencyOptions { CacheOnlySuccessResponses = cacheOnlySuccess };
        var policy = new DefaultIdempotencyPolicy(options);

        policy.IsCacheableStatusCode(statusCode).Should().Be(expectedCacheable);
    }

    [Fact]
    public async Task Challenge3_Pipeline_WhenCacheOnlySuccessResponsesFalse_Caches400BadRequest()
    {
        var options = new IdempotencyOptions { CacheOnlySuccessResponses = false };
        var key = "KEY-400-CACHED-EMPIRICAL";
        int downstreamExecutions = 0;

        RequestDelegate downstream = async ctx =>
        {
            downstreamExecutions++;
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("{\"error\":\"bad_request_payload\"}");
        };

        // 1. Initial request -> execution
        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        resp1.StatusCode.Should().Be(400);
        resp1.BodyString.Should().Be("{\"error\":\"bad_request_payload\"}");
        downstreamExecutions.Should().Be(1);

        // 2. Second request -> replay
        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        resp2.StatusCode.Should().Be(400);
        resp2.Headers.Should().ContainKey("X-Idempotency-Replayed");
        resp2.BodyString.Should().Be("{\"error\":\"bad_request_payload\"}");
        downstreamExecutions.Should().Be(1, "Downstream must NOT execute on replay when CacheOnlySuccessResponses is false");
    }

    [Fact]
    public async Task Challenge3_Pipeline_WhenCacheOnlySuccessResponsesTrue_DoesNotCache400BadRequest()
    {
        var options = new IdempotencyOptions { CacheOnlySuccessResponses = true };
        var key = "KEY-400-NOT-CACHED-EMPIRICAL";
        int downstreamExecutions = 0;

        RequestDelegate downstream = async ctx =>
        {
            downstreamExecutions++;
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("{\"error\":\"bad_request_payload\"}");
        };

        // 1. Initial request -> execution
        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        resp1.StatusCode.Should().Be(400);
        downstreamExecutions.Should().Be(1);

        // 2. Second request -> should execute again because 400 is uncached failure
        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, downstream: downstream);
        resp2.StatusCode.Should().Be(400);
        resp2.Headers.Should().NotContainKey("X-Idempotency-Replayed");
        downstreamExecutions.Should().Be(2, "Downstream MUST execute again when 400 was not cached due to CacheOnlySuccessResponses = true");
    }

    #endregion
}
