// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace EricksonLopez.Idempotency.AspNetCore.Tests;

/// <summary>
/// Empirical challenge tests verifying IdempotencyMiddleware two-phase fallback resilience during store outages.
/// </summary>
public sealed class FallbackMiddlewareEmpiricalChallengeTests
{
    private static readonly JsonSerializerOptions s_jsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed class DeterministicFingerprintGenerator : IIdempotencyFingerprintGenerator
    {
        private readonly string _fingerprint;
        public DeterministicFingerprintGenerator(string fingerprint) => _fingerprint = fingerprint;

        public string GenerateFingerprint(string httpMethod, string scope, string? tenantId, string? subject, ReadOnlySpan<byte> body) => _fingerprint;
    }

    [Fact]
    public async Task Challenge3_Middleware_StoreOutage_WithWarmFallbackCache_ReplaysCachedResponseWithReplayedHeader()
    {
        var store = new FailingStore();
        var options = Options.Create(new IdempotencyOptions
        {
            AllowEmptyTenant = true,
            StoreResilience =
            {
                Mode = StoreFailureMode.FallbackCache,
                EnableFallbackCache = true,
                StoreUnavailableRetryAfterSeconds = 10
            }
        });

        var fallbackCache = new MemoryFallbackCache();
        var downstreamExecuted = false;
        var middleware = new IdempotencyMiddleware(ctx =>
        {
            downstreamExecuted = true;
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        });

        const string expectedFingerprint = "fp-match-123";
        var fingerprintGen = new DeterministicFingerprintGenerator(expectedFingerprint);

        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/payments";
        context.Request.Headers["Idempotency-Key"] = "pay-key-100";
        var bodyBytes = Encoding.UTF8.GetBytes("{\"amount\": 999.00}");
        context.Request.Body = new MemoryStream(bodyBytes);
        context.Request.ContentLength = bodyBytes.Length;

        // Seed fallback cache: key format is "{tenantId:D}:{scope}:{key.Value}"
        var normalizedScope = IdempotencyMiddleware.NormalizeScope("/api/v1/payments");
        var cacheKey = $"{Guid.Empty:D}:{normalizedScope}:pay-key-100";
        var cachedPayload = Encoding.UTF8.GetBytes("{\"status\":\"Approved\",\"txId\":\"TX-100\"}");
        var cachedHeaders = new Dictionary<string, string[]>
        {
            ["X-Payment-Provider"] = ["Stripe"],
            ["Content-Type"] = ["application/json"]
        };

        var entry = new FallbackCacheEntry(
            expectedFingerprint,
            200,
            cachedHeaders,
            cachedPayload,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddHours(24));

        fallbackCache.Set(cacheKey, entry, TimeSpan.FromHours(24));

        using var responseStream = new MemoryStream();
        context.Response.Body = responseStream;

        await middleware.InvokeAsync(
            context,
            store,
            options,
            fingerprintGenerator: fingerprintGen,
            fallbackCache: fallbackCache);

        // Assertions
        downstreamExecuted.Should().BeFalse("Downstream handler must NOT be executed when replaying from fallback cache");
        context.Response.StatusCode.Should().Be(200);
        context.Response.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");
        context.Response.Headers["X-Payment-Provider"].ToString().Should().Be("Stripe");

        responseStream.Seek(0, SeekOrigin.Begin);
        var responseBody = Encoding.UTF8.GetString(responseStream.ToArray());
        responseBody.Should().Be("{\"status\":\"Approved\",\"txId\":\"TX-100\"}");
    }

    [Fact]
    public async Task Challenge3_Middleware_StoreOutage_WithFingerprintMismatch_Returns409Conflict()
    {
        var store = new FailingStore();
        var options = Options.Create(new IdempotencyOptions
        {
            AllowEmptyTenant = true,
            StoreResilience =
            {
                Mode = StoreFailureMode.FallbackCache,
                EnableFallbackCache = true
            }
        });

        var fallbackCache = new MemoryFallbackCache();
        var downstreamExecuted = false;
        var middleware = new IdempotencyMiddleware(ctx =>
        {
            downstreamExecuted = true;
            return Task.CompletedTask;
        });

        var fingerprintGen = new DeterministicFingerprintGenerator("fp-current-request");

        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/payments";
        context.Request.Headers["Idempotency-Key"] = "pay-key-tampered";
        var bodyBytes = Encoding.UTF8.GetBytes("{\"amount\": 50.00}");
        context.Request.Body = new MemoryStream(bodyBytes);
        context.Request.ContentLength = bodyBytes.Length;

        // Seed fallback cache with a DIFFERENT fingerprint
        var normalizedScope = IdempotencyMiddleware.NormalizeScope("/api/v1/payments");
        var cacheKey = $"{Guid.Empty:D}:{normalizedScope}:pay-key-tampered";
        var entry = new FallbackCacheEntry(
            "fp-prior-different-request",
            200,
            new Dictionary<string, string[]>(),
            ReadOnlyMemory<byte>.Empty,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddHours(24));

        fallbackCache.Set(cacheKey, entry, TimeSpan.FromHours(24));

        using var responseStream = new MemoryStream();
        context.Response.Body = responseStream;

        await middleware.InvokeAsync(
            context,
            store,
            options,
            fingerprintGenerator: fingerprintGen,
            fallbackCache: fallbackCache);

        // Assertions
        downstreamExecuted.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        context.Response.ContentType.Should().Contain("problem+json");

        responseStream.Seek(0, SeekOrigin.Begin);
        var problem = await JsonSerializer.DeserializeAsync<IdempotencyProblemDetails>(
            responseStream,
            s_jsonOptions);

        problem.Should().NotBeNull();
        problem!.Status.Should().Be(StatusCodes.Status409Conflict);
        problem.Title.Should().Be("Idempotency Key Conflict");
    }

    [Fact]
    public async Task Challenge3_Middleware_StoreOutage_WithCacheMiss_Returns503WithRetryAfter()
    {
        var store = new FailingStore();
        var options = Options.Create(new IdempotencyOptions
        {
            AllowEmptyTenant = true,
            StoreResilience =
            {
                Mode = StoreFailureMode.FallbackCache,
                EnableFallbackCache = true,
                StoreUnavailableRetryAfterSeconds = 15
            }
        });

        var emptyFallbackCache = new MemoryFallbackCache();
        var downstreamExecuted = false;
        var middleware = new IdempotencyMiddleware(ctx =>
        {
            downstreamExecuted = true;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/transfers";
        context.Request.Headers["Idempotency-Key"] = "transfer-cold-key";
        var bodyBytes = Encoding.UTF8.GetBytes("{\"to\":\"acc-456\"}");
        context.Request.Body = new MemoryStream(bodyBytes);
        context.Request.ContentLength = bodyBytes.Length;

        using var responseStream = new MemoryStream();
        context.Response.Body = responseStream;

        await middleware.InvokeAsync(
            context,
            store,
            options,
            fallbackCache: emptyFallbackCache);

        // Assertions
        downstreamExecuted.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers.RetryAfter.ToString().Should().NotBeNullOrWhiteSpace();

        var retryAfter = int.Parse(context.Response.Headers.RetryAfter.ToString()!);
        retryAfter.Should().BeInRange(15, 18);

        responseStream.Seek(0, SeekOrigin.Begin);
        var problem = await JsonSerializer.DeserializeAsync<IdempotencyProblemDetails>(
            responseStream,
            s_jsonOptions);

        problem.Should().NotBeNull();
        problem!.Status.Should().Be(StatusCodes.Status503ServiceUnavailable);
        problem.Title.Should().Be("Idempotency Store Unavailable");
    }

    private sealed class FailingStore : IIdempotencyStore
    {
        public Task<IdempotencyClaimResult> TryAcquireAsync(
            Guid tenantId,
            string scope,
            IdempotencyKey key,
            string fingerprint,
            TimeSpan leaseDuration,
            TimeSpan retentionDuration,
            CancellationToken cancellationToken = default)
        {
            throw new IdempotencyTransientException("Simulated persistent storage cluster partition");
        }

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
