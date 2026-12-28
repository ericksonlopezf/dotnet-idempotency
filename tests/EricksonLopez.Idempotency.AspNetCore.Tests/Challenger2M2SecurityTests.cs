// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace EricksonLopez.Idempotency.AspNetCore.Tests;

/// <summary>
/// Empirical Challenger 2 Verification Suite for Milestone 2:
/// - Mission Item 1: Payload Limits (assert that requests exceeding MaxRequestBodySizeBytes receive HTTP 413 ProblemDetails and do NOT acquire a store lease)
/// - Mission Item 2: Response Buffer Protection (assert that large responses exceeding MaxResponseBodySizeBytes stream to client without throwing OOM and bypass caching via FromUncached)
/// - Mission Item 3: Header Allowlist & Baggage Defense (assert that Set-Cookie, Authorization, baggage, and traceparent are NEVER cached or replayed)
/// </summary>
public sealed class Challenger2M2SecurityTests
{
    private sealed class SpyStore : IIdempotencyStore
    {
        private readonly InMemoryIdempotencyStore _inner = new();

        public int TryAcquireCount { get; private set; }
        public int MarkCompletedCount { get; private set; }
        public int MarkFailedCount { get; private set; }
        public IReadOnlyDictionary<string, string[]>? LastCompletedHeaders { get; private set; }
        public byte[]? LastCompletedBody { get; private set; }

        public async Task<IdempotencyClaimResult> TryAcquireAsync(
            Guid tenantId,
            string scope,
            IdempotencyKey key,
            string fingerprint,
            TimeSpan leaseDuration,
            TimeSpan retentionDuration,
            CancellationToken cancellationToken = default)
        {
            TryAcquireCount++;
            return await _inner.TryAcquireAsync(tenantId, scope, key, fingerprint, leaseDuration, retentionDuration, cancellationToken).ConfigureAwait(false);
        }

        public async Task<bool> MarkCompletedAsync(
            Guid tenantId,
            string scope,
            IdempotencyKey key,
            Guid ownerToken,
            int concurrencyVersion,
            int statusCode,
            IReadOnlyDictionary<string, string[]> headers,
            ReadOnlyMemory<byte> responseBody,
            TimeSpan retentionDuration,
            CancellationToken cancellationToken = default)
        {
            MarkCompletedCount++;
            LastCompletedHeaders = headers;
            LastCompletedBody = responseBody.ToArray();
            return await _inner.MarkCompletedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, statusCode, headers, responseBody, retentionDuration, cancellationToken).ConfigureAwait(false);
        }

        public async Task<bool> MarkFailedAsync(
            Guid tenantId,
            string scope,
            IdempotencyKey key,
            Guid ownerToken,
            int concurrencyVersion,
            CancellationToken cancellationToken = default)
        {
            MarkFailedCount++;
            return await _inner.MarkFailedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, cancellationToken).ConfigureAwait(false);
        }

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
            _inner.CleanupExpiredRecordsAsync(utcNow, batchSize, cancellationToken);
    }

    #region Mission Item 1: Payload Limits & Lease Non-Acquisition

    [Fact]
    public async Task PayloadLimits_ContentLengthExceedingLimit_Returns413_AndDoesNotAcquireStoreLease()
    {
        // ARRANGE
        var spyStore = new SpyStore();
        var options = new IdempotencyOptions
        {
            MaxRequestBodySizeBytes = 256,
            AllowEmptyTenant = true
        };
        var optionsAccessor = Options.Create(options);

        var executed = false;
        var middleware = new IdempotencyMiddleware(ctx =>
        {
            executed = true;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        });

        var oversizedPayload = new byte[512]; // 512 bytes > 256 bytes limit
        Array.Fill(oversizedPayload, (byte)'A');

        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/payments";
        context.Request.Headers[options.HeaderName] = "k-oversized-content-length";
        context.Request.ContentLength = oversizedPayload.Length;
        context.Request.Body = new MemoryStream(oversizedPayload);
        context.Response.Body = new MemoryStream();

        // ACT
        await middleware.InvokeAsync(context, spyStore, optionsAccessor);

        // ASSERT
        // 1. HTTP 413 Payload Too Large ProblemDetails returned
        context.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        context.Response.ContentType.Should().Contain("application/problem+json");

        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        var root = doc.RootElement;
        root.GetProperty("status").GetInt32().Should().Be(413);
        root.GetProperty("title").GetString().Should().Be("Payload Too Large");
        root.GetProperty("detail").GetString().Should().Contain("exceeds the maximum allowed size of 256 bytes");

        // 2. Downstream handler MUST NOT execute
        executed.Should().BeFalse();

        // 3. Store lease was NEVER acquired
        spyStore.TryAcquireCount.Should().Be(0, "Store lease must NEVER be acquired when request payload exceeds MaxRequestBodySizeBytes");

        // 4. Recovery invariant: a subsequent valid request with the SAME idempotency key must succeed and acquire lease cleanly
        var validPayload = Encoding.UTF8.GetBytes("{\"amount\":100}");
        var recoveryContext = new DefaultHttpContext();
        recoveryContext.Request.Method = "POST";
        recoveryContext.Request.Path = "/api/v1/payments";
        recoveryContext.Request.Headers[options.HeaderName] = "k-oversized-content-length"; // Same key!
        recoveryContext.Request.ContentLength = validPayload.Length;
        recoveryContext.Request.Body = new MemoryStream(validPayload);
        recoveryContext.Response.Body = new MemoryStream();

        var recoveryExecuted = false;
        var recoveryMiddleware = new IdempotencyMiddleware(ctx =>
        {
            recoveryExecuted = true;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        });

        await recoveryMiddleware.InvokeAsync(recoveryContext, spyStore, optionsAccessor);

        recoveryExecuted.Should().BeTrue();
        recoveryContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        spyStore.TryAcquireCount.Should().Be(1, "The valid subsequent request must now acquire the lease without being blocked by an orphaned lock");
    }

    [Fact]
    public async Task PayloadLimits_ChunkedStreamingWithoutContentLength_ExceedingLimit_Returns413_AndDoesNotAcquireStoreLease()
    {
        // ARRANGE
        var spyStore = new SpyStore();
        var options = new IdempotencyOptions
        {
            MaxRequestBodySizeBytes = 128,
            AllowEmptyTenant = true
        };
        var optionsAccessor = Options.Create(options);

        var executed = false;
        var middleware = new IdempotencyMiddleware(ctx =>
        {
            executed = true;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        });

        // 200 bytes stream with NO ContentLength header (chunked transfer)
        var streamBytes = new byte[200];
        Array.Fill(streamBytes, (byte)'Z');

        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/transfers";
        context.Request.Headers[options.HeaderName] = "k-chunked-oversized";
        context.Request.ContentLength = null; // No Content-Length!
        context.Request.Body = new MemoryStream(streamBytes);
        context.Response.Body = new MemoryStream();

        // ACT
        await middleware.InvokeAsync(context, spyStore, optionsAccessor);

        // ASSERT
        context.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        context.Response.ContentType.Should().Contain("application/problem+json");
        executed.Should().BeFalse();
        spyStore.TryAcquireCount.Should().Be(0, "Store lease must NOT be acquired when chunked request body exceeds MaxRequestBodySizeBytes");
    }

    [Fact]
    public async Task PayloadLimits_EndpointFilter_ExceedingLimit_Returns413_AndZeroLeasesAcquired()
    {
        // ARRANGE
        var spyStore = new SpyStore();
        var options = new IdempotencyOptions
        {
            MaxRequestBodySizeBytes = 64,
            AllowEmptyTenant = true
        };

        var filter = new IdempotentEndpointFilter(spyStore, options);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/api/v1/orders";
        httpContext.Request.Headers[options.HeaderName] = "k-filter-oversized";
        httpContext.Request.ContentLength = 128; // 128 > 64
        httpContext.Request.Body = new MemoryStream(new byte[128]);

        var invocationContext = EndpointFilterInvocationContext.Create(httpContext);
        var downstreamRan = false;

        // ACT
        var result = await filter.InvokeAsync(invocationContext, ctx =>
        {
            downstreamRan = true;
            return ValueTask.FromResult<object?>(Results.Ok());
        });

        // ASSERT
        downstreamRan.Should().BeFalse();
        spyStore.TryAcquireCount.Should().Be(0, "EndpointFilter must not acquire store lease on payload size limit violation");
        result.Should().BeAssignableTo<IStatusCodeHttpResult>();
        ((IStatusCodeHttpResult)result!).StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
    }

    #endregion

    #region Mission Item 2: Response Buffer Protection & FromUncached

    [Fact]
    public async Task ResponseBufferProtection_LargeResponse_StreamsFullyToClient_AndBypassesCachingViaUncached()
    {
        // ARRANGE
        var spyStore = new SpyStore();
        var options = new IdempotencyOptions
        {
            MaxResponseBodySizeBytes = 512, // Limit response caching to 512 bytes
            AllowEmptyTenant = true
        };
        var optionsAccessor = Options.Create(options);

        // Downstream generates 2048 bytes (exceeding 512 bytes)
        var largeResponseBody = new byte[2048];
        for (int i = 0; i < largeResponseBody.Length; i++)
        {
            largeResponseBody[i] = (byte)(i % 256);
        }

        var middleware = new IdempotencyMiddleware(async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/octet-stream";
            // Write in multiple chunks to simulate streaming large file or payload
            await ctx.Response.Body.WriteAsync(largeResponseBody.AsMemory(0, 1024));
            await ctx.Response.Body.WriteAsync(largeResponseBody.AsMemory(1024, 1024));
        });

        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/reports/export";
        context.Request.Headers[options.HeaderName] = "k-large-response-stream";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        var clientResponseBody = new MemoryStream();
        context.Response.Body = clientResponseBody;

        // ACT
        await middleware.InvokeAsync(context, spyStore, optionsAccessor);

        // ASSERT
        // 1. Client receives HTTP 200 with the COMPLETE 2048 bytes intact
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        clientResponseBody.Length.Should().Be(2048, "Client must receive the full streamed response without truncation");
        clientResponseBody.ToArray().Should().BeEquivalentTo(largeResponseBody, "Streamed bytes received by client must match exactly byte-for-byte");

        // 2. Lease was acquired, but MarkCompletedAsync was NOT called
        spyStore.TryAcquireCount.Should().Be(1);
        spyStore.MarkCompletedCount.Should().Be(0, "Store must NEVER persist response that exceeds MaxResponseBodySizeBytes");

        // 3. Store was marked failed/released to prevent lease lock orphaning
        spyStore.MarkFailedCount.Should().Be(1, "Store lease must be released via MarkFailed when caching is bypassed");

        // 4. Subsequent request with the same idempotency key executes fresh (FromUncached bypasses caching)
        var secondContext = new DefaultHttpContext();
        secondContext.Request.Method = "POST";
        secondContext.Request.Path = "/api/v1/reports/export";
        secondContext.Request.Headers[options.HeaderName] = "k-large-response-stream";
        secondContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        secondContext.Response.Body = new MemoryStream();

        var secondExecutionCount = 0;
        var secondMiddleware = new IdempotencyMiddleware(async ctx =>
        {
            secondExecutionCount++;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("fresh-run"));
        });

        await secondMiddleware.InvokeAsync(secondContext, spyStore, optionsAccessor);

        secondExecutionCount.Should().Be(1, "Uncached response must NOT be served from cache on subsequent request; handler must re-execute");
    }

    [Fact]
    public async Task ResponseBufferProtection_DirectStreamStress_LargeDataDoesNotExhaustMemory()
    {
        // Stress test BoundedResponseCaptureStream directly with 5 MB of data and a 32 KB limit
        const int limit = 32 * 1024; // 32 KB
        var destination = new MemoryStream();
        await using (var captureStream = new BoundedResponseCaptureStream(destination, limit))
        {
            var chunk = new byte[64 * 1024]; // 64 KB per chunk
            Array.Fill(chunk, (byte)0x42);

            // Write 80 chunks = 5 MB
            for (int i = 0; i < 80; i++)
            {
                await captureStream.WriteAsync(chunk.AsMemory());
            }

            // Flush
            await captureStream.FlushToTargetAsync();

            captureStream.LimitExceeded.Should().BeTrue();
            // Memory buffer must be emptied, not holding 5 MB in RAM
            captureStream.GetCapturedBytes().Length.Should().Be(0);
        }

        destination.Length.Should().Be(5 * 1024 * 1024, "All 5 MB must be written directly to target stream without OutOfMemoryException");
    }

    #endregion

    #region Mission Item 3: Header Allowlist & Baggage Defense

    [Fact]
    public async Task HeaderAllowlistAndBaggageDefense_ForbiddenHeaders_NeverPersistedOrReplayed()
    {
        // ARRANGE
        var spyStore = new SpyStore();
        var options = new IdempotencyOptions
        {
            AllowEmptyTenant = true
        };
        var optionsAccessor = Options.Create(options);

        // Downstream emits sensitive and tracing headers
        var middleware = new IdempotencyMiddleware(async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.Headers["Set-Cookie"] = "session_token=secret_12345; Secure; HttpOnly";
            ctx.Response.Headers["Set-Cookie2"] = "obsolete_cookie=secret_67890";
            ctx.Response.Headers["Authorization"] = "Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.sensitive";
            ctx.Response.Headers["baggage"] = "userId=alice,role=admin,tenantId=confidential";
            ctx.Response.Headers["traceparent"] = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";
            ctx.Response.Headers["tracestate"] = "congo=t61rcWkgMzE";
            ctx.Response.Headers["Server-Timing"] = "db;dur=53, app;dur=47.2";
            ctx.Response.Headers["Date"] = DateTimeOffset.UtcNow.ToString("R");
            ctx.Response.Headers["X-Custom-Safe-Header"] = "safe_public_data";
            ctx.Response.Headers["Content-Type"] = "application/json";

            await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("{\"result\":\"ok\"}"));
        });

        // First Request: initial execution
        var key = "k-security-headers-defense";
        var context1 = new DefaultHttpContext();
        context1.Request.Method = "POST";
        context1.Request.Path = "/api/v1/auth/action";
        context1.Request.Headers[options.HeaderName] = key;
        context1.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        context1.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context1, spyStore, optionsAccessor);

        // ASSERT FIRST RUN PERSISTENCE:
        spyStore.MarkCompletedCount.Should().Be(1);
        var persistedHeaders = spyStore.LastCompletedHeaders!;
        persistedHeaders.Should().NotBeNull();

        // FORBIDDEN HEADERS MUST BE STRIPPED FROM PERSISTENCE
        persistedHeaders.ContainsKey("Set-Cookie").Should().BeFalse("Set-Cookie must never be persisted");
        persistedHeaders.ContainsKey("Set-Cookie2").Should().BeFalse("Set-Cookie2 must never be persisted");
        persistedHeaders.ContainsKey("Authorization").Should().BeFalse("Authorization must never be persisted");
        persistedHeaders.ContainsKey("baggage").Should().BeFalse("W3C baggage must never be persisted");
        persistedHeaders.ContainsKey("traceparent").Should().BeFalse("traceparent must never be persisted");
        persistedHeaders.ContainsKey("tracestate").Should().BeFalse("tracestate must never be persisted");
        persistedHeaders.ContainsKey("Server-Timing").Should().BeFalse("Server-Timing must never be persisted");
        persistedHeaders.ContainsKey("Date").Should().BeFalse("Date must never be persisted");

        // Safe headers must be retained
        persistedHeaders.ContainsKey("X-Custom-Safe-Header").Should().BeTrue();
        persistedHeaders.ContainsKey("Content-Type").Should().BeTrue();

        // ACT: Replay the request with the same idempotency key
        var context2 = new DefaultHttpContext();
        context2.Request.Method = "POST";
        context2.Request.Path = "/api/v1/auth/action";
        context2.Request.Headers[options.HeaderName] = key;
        context2.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        context2.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context2, spyStore, optionsAccessor);

        // ASSERT REPLAY DEFENSE:
        context2.Response.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");
        context2.Response.Headers.ContainsKey("Set-Cookie").Should().BeFalse("Set-Cookie must NEVER be replayed");
        context2.Response.Headers.ContainsKey("Set-Cookie2").Should().BeFalse("Set-Cookie2 must NEVER be replayed");
        context2.Response.Headers.ContainsKey("Authorization").Should().BeFalse("Authorization must NEVER be replayed");
        context2.Response.Headers.ContainsKey("baggage").Should().BeFalse("W3C baggage must NEVER be replayed");
        context2.Response.Headers.ContainsKey("traceparent").Should().BeFalse("traceparent must NEVER be replayed");
        context2.Response.Headers.ContainsKey("tracestate").Should().BeFalse("tracestate must NEVER be replayed");

        // Safe headers must be replayed
        context2.Response.Headers["X-Custom-Safe-Header"].ToString().Should().Be("safe_public_data");
    }

    [Fact]
    public void HeaderAllowlist_TamperResistance_ForbiddenHeadersCannotBeBypassedViaAllowlist()
    {
        var options = new IdempotencyOptions();

        // Adversary or misconfiguration attempts to allow Set-Cookie and baggage
        options.ResponseHeadersAllowlist.Add("Set-Cookie");
        options.ResponseHeadersAllowlist.Add("baggage");
        options.ResponseHeadersAllowlist.Add("Authorization");
        options.ResponseHeadersAllowlist.Add("traceparent");
        options.ResponseHeadersAllowlist.Add("Content-Type");

        // Options validator MUST reject this configuration
        var validator = new IdempotencyOptionsValidator();
        var validationResult = validator.Validate(null, options);
        validationResult.Failed.Should().BeTrue();
        validationResult.FailureMessage.Should().Contain("ResponseHeadersAllowlist cannot contain forbidden sensitive or transport header 'Set-Cookie'");
        validationResult.FailureMessage.Should().Contain("ResponseHeadersAllowlist cannot contain forbidden sensitive or transport header 'baggage'");

        // Even if options were somehow used without validation, IsHeaderCacheable MUST still reject them (defense-in-depth)
        options.IsHeaderCacheable("Set-Cookie").Should().BeFalse();
        options.IsHeaderCacheable("set-cookie").Should().BeFalse();
        options.IsHeaderCacheable("baggage").Should().BeFalse();
        options.IsHeaderCacheable("Authorization").Should().BeFalse();
        options.IsHeaderCacheable("traceparent").Should().BeFalse();
        options.IsHeaderCacheable("Content-Type").Should().BeTrue();
    }

    #endregion
}
