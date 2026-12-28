// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier1_Smoke;

public sealed class LeaseLostMockStore : IIdempotencyStore
{
    private readonly IIdempotencyStore _inner = new InMemoryIdempotencyStore();

    public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        => _inner.TryAcquireAsync(tenantId, scope, key, fingerprint, leaseDuration, retentionDuration, cancellationToken);

    public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        => Task.FromResult(false); // Simulates lease lost to another worker

    public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default)
        => _inner.MarkFailedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, cancellationToken);

    public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default)
        => _inner.CleanupExpiredRecordsAsync(utcNow, batchSize, cancellationToken);
}

public sealed class Features1_3_PipelineAndLifecycleFeatureTests
{
    private readonly InMemoryIdempotencyStore _store = new();
    private readonly IdempotencyOptions _options = new();

    #region Feature 1: Pipeline Unification & State Machine

    [Fact]
    public async Task Feature1_FreshKey_TransitionsToCompleted_AndCachesPayload()
    {
        var key = "f1-fresh-key";
        var downstreamRan = 0;

        var response = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            _options,
            key,
            path: "/pipeline/f1",
            body: "{\"sku\":\"item-f1\"}",
            downstream: async ctx =>
            {
                downstreamRan++;
                ctx.Response.StatusCode = StatusCodes.Status201Created;
                await ctx.Response.WriteAsync("{\"created\":true}");
            });

        response.StatusCode.Should().Be(201);
        response.BodyString.Should().Be("{\"created\":true}");
        downstreamRan.Should().Be(1);
    }

    [Fact]
    public async Task Feature1_Replay_ReturnsIdenticalResponse_WithReplayHeader()
    {
        var key = "f1-replay-key";
        var downstreamRan = 0;

        RequestDelegate downstream = async ctx =>
        {
            downstreamRan++;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.Headers.Append("X-Server-Id", "node-alpha");
            await ctx.Response.WriteAsync("{\"processed\":true}");
        };

        var initial = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream);
        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream);

        replay.StatusCode.Should().Be(200);
        replay.Headers.Should().ContainKey("X-Idempotency-Replayed");
        replay.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");
        replay.Headers.Should().ContainKey("X-Server-Id");
        replay.BodyString.Should().Be(initial.BodyString);
        downstreamRan.Should().Be(1, "Downstream must never execute on replay");
    }

    [Fact]
    public async Task Feature1_ConcurrentDuplicateRequest_Receives409Conflict()
    {
        var key = "f1-concurrent-key";
        var inFlightSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        RequestDelegate downstream = async ctx =>
        {
            inFlightSignal.TrySetResult();
            await releaseSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("{\"ok\":1}");
        };

        var task1 = Task.Run(() => HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream));
        await inFlightSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var task2 = Task.Run(async () =>
        {
            try
            {
                return await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream);
            }
            finally
            {
                releaseSignal.TrySetResult();
            }
        });

        var responses = await Task.WhenAll(task1, task2);
        responses.Should().Contain(r => r.StatusCode == StatusCodes.Status409Conflict);
        responses.Should().Contain(r => r.StatusCode == StatusCodes.Status200OK);
    }

    [Fact]
    public async Task Feature1_TamperedPayload_Receives409FingerprintMismatch()
    {
        var key = "f1-tamper-key";

        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, body: "{\"amount\":50}");
        resp1.StatusCode.Should().Be(StatusCodes.Status201Created);

        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, body: "{\"amount\":500}");
        resp2.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        resp2.BodyString.Should().Contain("Idempotency Key Conflict");
    }

    [Fact]
    public async Task Feature1_DownstreamFailure_TransitionsToFailed_AllowingRetry()
    {
        var key = "f1-fail-retry-key";
        var attemptCount = 0;

        RequestDelegate downstream = async ctx =>
        {
            attemptCount++;
            if (attemptCount == 1)
            {
                throw new InvalidOperationException("Simulated transient failure");
            }
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("{\"recovered\":true}");
        };

        // Attempt 1 throws
        var act = async () => await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream);
        await act.Should().ThrowAsync<InvalidOperationException>();

        // Attempt 2 succeeds because failed record allows retry
        var response2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream);
        response2.StatusCode.Should().Be(200);
        response2.BodyString.Should().Be("{\"recovered\":true}");
        attemptCount.Should().Be(2);
    }

    #endregion

    #region Feature 2: Replay of 204 No Content

    [Fact]
    public async Task Feature2_NoContent204_InitialExecution_CachesSuccessfully()
    {
        var key = "f2-204-key-1";
        var downstreamRan = 0;

        var response = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            _options,
            key,
            downstream: async ctx =>
            {
                downstreamRan++;
                ctx.Response.StatusCode = StatusCodes.Status204NoContent;
            });

        response.StatusCode.Should().Be(StatusCodes.Status204NoContent);
        response.BodyBytes.Length.Should().Be(0);
        downstreamRan.Should().Be(1);
    }

    [Fact]
    public async Task Feature2_NoContent204_Replay_Returns204WithReplayHeader()
    {
        var key = "f2-204-key-2";
        var downstreamRan = 0;

        RequestDelegate downstream = async ctx =>
        {
            downstreamRan++;
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
            ctx.Response.Headers.Append("X-Audit-Tag", "audited-204");
        };

        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream);
        resp1.StatusCode.Should().Be(204);

        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream);
        resp2.StatusCode.Should().Be(204);
        resp2.Headers.Should().ContainKey("X-Idempotency-Replayed");
        resp2.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");
        resp2.Headers.Should().ContainKey("X-Audit-Tag");
        resp2.BodyBytes.Length.Should().Be(0);
        downstreamRan.Should().Be(1);
    }

    [Fact]
    public async Task Feature2_NoContent204_MultipleReplays_AlwaysConsistent()
    {
        var key = "f2-204-key-3";

        RequestDelegate downstream = async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
        };

        var initial = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream);
        initial.StatusCode.Should().Be(204);

        for (int i = 0; i < 5; i++)
        {
            var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream);
            replay.StatusCode.Should().Be(204);
            replay.Headers.Should().ContainKey("X-Idempotency-Replayed");
            replay.BodyBytes.Length.Should().Be(0);
        }
    }

    [Fact]
    public async Task Feature2_NoContent204_EndpointFilter_ReplaysCleanly()
    {
        var key = "f2-204-filter";
        var tenantId = Guid.NewGuid();
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var filter = new IdempotentEndpointFilter(_store, _options);
        var invocationCount = 0;

        EndpointFilterDelegate next = _ =>
        {
            invocationCount++;
            return ValueTask.FromResult<object?>(Results.NoContent());
        };

        // First execution
        var httpContext1 = new DefaultHttpContext { RequestServices = services };
        httpContext1.Items["TenantId"] = tenantId;
        httpContext1.Request.Headers[_options.HeaderName] = key;
        httpContext1.Request.Path = "/api/v1/delete";
        httpContext1.Request.Method = "DELETE";
        httpContext1.Request.Body = new MemoryStream();
        httpContext1.Response.Body = new MemoryStream();

        var ctx1 = EndpointFilterInvocationContext.Create(httpContext1);
        var result1 = await filter.InvokeAsync(ctx1, next);
        invocationCount.Should().Be(1);
        result1.Should().NotBeNull();

        // Second execution (replay)
        var httpContext2 = new DefaultHttpContext { RequestServices = services };
        httpContext2.Items["TenantId"] = tenantId;
        httpContext2.Request.Headers[_options.HeaderName] = key;
        httpContext2.Request.Path = "/api/v1/delete";
        httpContext2.Request.Method = "DELETE";
        httpContext2.Request.Body = new MemoryStream();
        httpContext2.Response.Body = new MemoryStream();

        var ctx2 = EndpointFilterInvocationContext.Create(httpContext2);
        var result2 = await filter.InvokeAsync(ctx2, next);
        invocationCount.Should().Be(1, "Filter delegate must not be re-invoked for 204 replay");
        result2.Should().NotBeNull();
    }

    [Fact]
    public async Task Feature2_NoContent204_PreservesCustomHeadersWithoutContentHeaders()
    {
        var key = "f2-204-headers";

        RequestDelegate downstream = async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
            ctx.Response.Headers.Append("X-Tenant-Scope", "finance");
            ctx.Response.Headers.Append("X-Request-Id", "req-1234");
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream);
        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream);

        replay.StatusCode.Should().Be(204);
        replay.Headers["X-Tenant-Scope"].ToString().Should().Be("finance");
        replay.Headers["X-Request-Id"].ToString().Should().Be("req-1234");
    }

    #endregion

    #region Feature 3: Lease Loss on Completion

    [Fact]
    public async Task Feature3_LeaseLoss_ThrowsIdempotencyLeaseExpiredException()
    {
        var lostStore = new LeaseLostMockStore();
        var key = "f3-leaseloss-throw";

        RequestDelegate downstream = async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("{\"ok\":true}");
        };

        var act = async () => await HttpPipelineHarness.ExecuteMiddlewareAsync(lostStore, _options, key, downstream: downstream);
        await act.Should().ThrowAsync<IdempotencyLeaseExpiredException>();
    }

    [Fact]
    public async Task Feature3_StolenLease_CanBeCompletedByNewOwner()
    {
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f3-stolen-new-owner");
        var scope = "f3-scope";

        var claim1 = await _store.TryAcquireAsync(tenantId, scope, key, "fp-1", TimeSpan.FromMilliseconds(50), TimeSpan.FromDays(7));
        await Task.Delay(100); // Expire lease

        var claim2 = await _store.TryAcquireAsync(tenantId, scope, key, "fp-1", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim2.Status.Should().Be(ClaimResultStatus.AcquiredStale);

        var completed = await _store.MarkCompletedAsync(
            tenantId,
            scope,
            key,
            claim2.OwnerToken!.Value,
            claim2.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromDays(7));

        completed.Should().BeTrue();
    }

    [Fact]
    public async Task Feature3_StaleOwnerToken_MarkCompletedReturnsFalse()
    {
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f3-stale-owner-false");
        var scope = "f3-scope";

        var claim1 = await _store.TryAcquireAsync(tenantId, scope, key, "fp-1", TimeSpan.FromMilliseconds(50), TimeSpan.FromDays(7));
        await Task.Delay(100);

        var claim2 = await _store.TryAcquireAsync(tenantId, scope, key, "fp-1", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));

        var staleCompleted = await _store.MarkCompletedAsync(
            tenantId,
            scope,
            key,
            claim1.OwnerToken!.Value,
            claim1.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromDays(7));

        staleCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task Feature3_StaleOwnerToken_MarkFailedReturnsFalse()
    {
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f3-stale-owner-failed");
        var scope = "f3-scope";

        var claim1 = await _store.TryAcquireAsync(tenantId, scope, key, "fp-1", TimeSpan.FromMilliseconds(50), TimeSpan.FromDays(7));
        await Task.Delay(100);

        await _store.TryAcquireAsync(tenantId, scope, key, "fp-1", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));

        var staleFailed = await _store.MarkFailedAsync(
            tenantId,
            scope,
            key,
            claim1.OwnerToken!.Value,
            claim1.ConcurrencyVersion!.Value);

        staleFailed.Should().BeFalse();
    }

    [Fact]
    public async Task Feature3_ConcurrencyVersionMismatch_RejectsCompletion()
    {
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f3-version-mismatch");
        var scope = "f3-scope";

        var claim = await _store.TryAcquireAsync(tenantId, scope, key, "fp-1", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));

        var completed = await _store.MarkCompletedAsync(
            tenantId,
            scope,
            key,
            claim.OwnerToken!.Value,
            claim.ConcurrencyVersion!.Value + 10, // Mismatched version
            200,
            new Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromDays(7));

        completed.Should().BeFalse();
    }

    #endregion
}
