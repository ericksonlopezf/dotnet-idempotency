// Copyright © Erickson Lopez. MIT License.
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace EricksonLopez.Idempotency.AspNetCore.Tests;

public sealed class FindingChaosDisconnectAndLeaseTests
{
    [Fact]
    public async Task Middleware_ClientDisconnectDuringStreaming_DoesNotMarkFailed_AndPreservesCompletedRecord()
    {
        var store = new InMemoryIdempotencyStore();
        var options = Options.Create(new IdempotencyOptions());
        var tenant = Guid.NewGuid();
        var key = new IdempotencyKey("chaos-disc-01");
        var executionCount = 0;

        var middleware = new IdempotencyMiddleware(async ctx =>
        {
            executionCount++;
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("{\"status\":\"charged\"}");
        });

        // Request 1: Client drops socket during streaming to client
        var ctx1 = new DefaultHttpContext();
        ctx1.Items["TenantId"] = tenant;
        ctx1.Request.Method = "POST";
        ctx1.Request.Path = "/api/v1/charge";
        ctx1.Request.Headers["Idempotency-Key"] = key.Value;

        var cts = new CancellationTokenSource();
        ctx1.RequestAborted = cts.Token;
        ctx1.Response.Body = new DisconnectOnWriteMemoryStream(cts);

        // Streaming cancellation should be suppressed/caught gracefully
        await middleware.InvokeAsync(ctx1, store, options);

        executionCount.Should().Be(1, "Business logic executed to completion");

        // Request 2: Reconnection retry with same key
        var ctx2 = new DefaultHttpContext();
        ctx2.Items["TenantId"] = tenant;
        ctx2.Request.Method = "POST";
        ctx2.Request.Path = "/api/v1/charge";
        ctx2.Request.Headers["Idempotency-Key"] = key.Value;
        using var bodyStream2 = new MemoryStream();
        ctx2.Response.Body = bodyStream2;

        await middleware.InvokeAsync(ctx2, store, options);

        executionCount.Should().Be(1, "Business handler must NOT be executed a second time on retry (FINDING-CHAOS-001/002)");
        ctx2.Response.StatusCode.Should().Be(200);
        ctx2.Response.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");
    }

    [Fact]
    public async Task Middleware_WhenMarkCompletedAsyncReturnsFalse_ThrowsIdempotencyLeaseExpiredException()
    {
        var stolenStore = new StolenLeaseStore();
        var options = Options.Create(new IdempotencyOptions());
        var tenant = Guid.NewGuid();
        var key = new IdempotencyKey("chaos-stolen-01");

        var middleware = new IdempotencyMiddleware(ctx =>
        {
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext();
        context.Items["TenantId"] = tenant;
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/order";
        context.Request.Headers["Idempotency-Key"] = key.Value;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        context.Response.Body = new MemoryStream();

        var act = () => middleware.InvokeAsync(context, stolenStore, options);

        await act.Should().ThrowAsync<IdempotencyLeaseExpiredException>(
            "Middleware must not return silent HTTP 200 OK when MarkCompletedAsync returns false (FINDING-CHAOS-004)");
    }

    [Fact]
    public async Task EndpointFilter_WhenMarkCompletedAsyncReturnsFalse_ThrowsIdempotencyLeaseExpiredException()
    {
        var stolenStore = new StolenLeaseStore();
        var options = new IdempotencyOptions();
        var tenant = Guid.NewGuid();
        var key = new IdempotencyKey("chaos-stolen-02");

        var filter = new IdempotentEndpointFilter(stolenStore, options);

        var context = new DefaultHttpContext();
        context.Items["TenantId"] = tenant;
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/items";
        context.Request.Headers["Idempotency-Key"] = key.Value;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        context.Response.Body = new MemoryStream();

        var endpointContext = new DefaultEndpointFilterInvocationContext(context);

        var act = () => filter.InvokeAsync(endpointContext, ctx => ValueTask.FromResult<object?>("OK")).AsTask();

        await act.Should().ThrowAsync<IdempotencyLeaseExpiredException>(
            "Filter must throw IdempotencyLeaseExpiredException when lease ownership was lost");
    }

    private sealed class DisconnectOnWriteMemoryStream : MemoryStream
    {
        private readonly CancellationTokenSource _cts;

        public DisconnectOnWriteMemoryStream(CancellationTokenSource cts)
        {
            _cts = cts;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            _cts.Cancel();
            throw new OperationCanceledException(_cts.Token);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _cts.Cancel();
            throw new OperationCanceledException(_cts.Token);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            _cts.Cancel();
            throw new OperationCanceledException(_cts.Token);
        }
    }

    private sealed class StolenLeaseStore : IIdempotencyStore
    {
        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null));

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, System.Collections.Generic.IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            Task.FromResult(false); // Stolen lease!

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class DefaultEndpointFilterInvocationContext : EndpointFilterInvocationContext
    {
        public DefaultEndpointFilterInvocationContext(HttpContext httpContext)
        {
            HttpContext = httpContext;
        }

        public override HttpContext HttpContext { get; }
        public override System.Collections.Generic.IList<object?> Arguments { get; } = new System.Collections.Generic.List<object?>();
        public override T GetArgument<T>(int index) => (T)Arguments[index]!;
    }
}
