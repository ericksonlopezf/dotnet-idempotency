// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EricksonLopez.Idempotency.Tests;

public sealed class TwoPhaseResilienceEngineTests
{
    private readonly DefaultIdempotencyPolicy _policy = new(new IdempotencyOptions());
    private readonly SystemTextJsonIdempotencySerializer _serializer = new();
    private readonly AsyncLocalIdempotencyContextAccessor _accessor = new();

    [Fact]
    public async Task Store_Outage_With_Warm_FallbackCache_Should_Replay_Cached_Response_With_Header()
    {
        var tenantId = Guid.NewGuid();
        var scope = "payments";
        var key = new IdempotencyKey("resilient-key-1");
        var fingerprint = "fp-resilient-1";
        var cacheKey = $"{tenantId:D}:{scope}:{key.Value}";

        var fallbackCache = new MemoryFallbackCache();
        var cachedBody = Encoding.UTF8.GetBytes("{\"transactionId\":\"tx-999\"}");
        var cachedHeaders = new Dictionary<string, string[]>
        {
            ["Content-Type"] = ["application/json"]
        };
        var entry = new FallbackCacheEntry(
            fingerprint,
            200,
            cachedHeaders,
            cachedBody,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddHours(24));

        fallbackCache.Set(cacheKey, entry, TimeSpan.FromHours(24));

        var failingStore = new FailingIdempotencyStore();
        var engine = new IdempotencyEngine(
            failingStore,
            _policy,
            _serializer,
            _accessor,
            NullLogger<IdempotencyEngine>.Instance,
            fallbackCache);

        var result = await engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            fingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(24),
            ctx => Task.FromResult(new ExecutionResponse(201)));

        result.Outcome.Should().Be(IdempotencyPipelineOutcome.Replayed);
        result.StatusCode.Should().Be(200);
        Encoding.UTF8.GetString(result.Body.Span).Should().Be("{\"transactionId\":\"tx-999\"}");
    }

    [Fact]
    public async Task Store_Outage_With_Fingerprint_Mismatch_In_FallbackCache_Should_Return_Conflict()
    {
        var tenantId = Guid.NewGuid();
        var scope = "payments";
        var key = new IdempotencyKey("resilient-key-2");
        var cachedFingerprint = "original-fingerprint";
        var newFingerprint = "tampered-fingerprint";
        var cacheKey = $"{tenantId:D}:{scope}:{key.Value}";

        var fallbackCache = new MemoryFallbackCache();
        var entry = new FallbackCacheEntry(
            cachedFingerprint,
            200,
            new Dictionary<string, string[]>(),
            ReadOnlyMemory<byte>.Empty,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddHours(24));

        fallbackCache.Set(cacheKey, entry, TimeSpan.FromHours(24));

        var failingStore = new FailingIdempotencyStore();
        var engine = new IdempotencyEngine(
            failingStore,
            _policy,
            _serializer,
            _accessor,
            NullLogger<IdempotencyEngine>.Instance,
            fallbackCache);

        var result = await engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            newFingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(24),
            ctx => Task.FromResult(new ExecutionResponse(200)));

        result.Outcome.Should().Be(IdempotencyPipelineOutcome.FingerprintMismatch);
        result.ExistingFingerprint.Should().Be(cachedFingerprint);
    }

    [Fact]
    public async Task Store_Success_Should_Populate_FallbackCache_Concurrently()
    {
        var tenantId = Guid.NewGuid();
        var scope = "invoices";
        var key = new IdempotencyKey("invoice-100");
        var fingerprint = "fp-invoice-100";
        var cacheKey = $"{tenantId:D}:{scope}:{key.Value}";

        var memoryStore = new InMemoryIdempotencyStore();
        var fallbackCache = new MemoryFallbackCache();

        var engine = new IdempotencyEngine(
            memoryStore,
            _policy,
            _serializer,
            _accessor,
            NullLogger<IdempotencyEngine>.Instance,
            fallbackCache);

        var result = await engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            fingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(24),
            ctx => Task.FromResult(new ExecutionResponse
            {
                StatusCode = 200,
                Headers = new Dictionary<string, string[]> { ["X-Invoice-Id"] = ["INV-100"] },
                Body = Encoding.UTF8.GetBytes("{\"invoiceId\":\"INV-100\"}")
            }));

        result.Outcome.Should().Be(IdempotencyPipelineOutcome.Executed);

        var foundInFallback = fallbackCache.TryGet(cacheKey, out var fallbackEntry);
        foundInFallback.Should().BeTrue();
        fallbackEntry.Should().NotBeNull();
        fallbackEntry!.StatusCode.Should().Be(200);
        fallbackEntry.Fingerprint.Should().Be(fingerprint);
        fallbackEntry.Headers.Should().ContainKey("X-Invoice-Id");
        Encoding.UTF8.GetString(fallbackEntry.Body.Span).Should().Be("{\"invoiceId\":\"INV-100\"}");
    }
}
