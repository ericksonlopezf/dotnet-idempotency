// Copyright © Erickson Lopez. MIT License.
using System;
using System.IO;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace EricksonLopez.Idempotency.AspNetCore.Tests;

public sealed class FindingSecTenantAndUserIsolationTests
{
    [Fact]
    public async Task Middleware_WhenTenantUnresolvedAndAllowEmptyTenantFalse_Returns401Unauthorized()
    {
        var recordingStore = new RecordingProbeStore();
        var options = Options.Create(new IdempotencyOptions { AllowEmptyTenant = false });

        var executed = false;
        var middleware = new IdempotencyMiddleware(ctx =>
        {
            executed = true;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/secure-op";
        context.Request.Headers["Idempotency-Key"] = "sec-key-01";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context, recordingStore, options);

        executed.Should().BeFalse("Downstream handler must not execute when tenant is unresolved");
        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        recordingStore.TryAcquireCalled.Should().BeFalse("Persistence store must never be accessed under Guid.Empty when AllowEmptyTenant is false (FINDING-SEC-001)");
    }

    [Fact]
    public async Task EndpointFilter_WhenTenantUnresolvedAndAllowEmptyTenantFalse_Returns401Unauthorized()
    {
        var recordingStore = new RecordingProbeStore();
        var options = new IdempotencyOptions { AllowEmptyTenant = false };
        var filter = new IdempotentEndpointFilter(recordingStore, options);

        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/secure-endpoint";
        context.Request.Headers["Idempotency-Key"] = "sec-key-02";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        context.Response.Body = new MemoryStream();

        var endpointContext = new DefaultEndpointFilterInvocationContext(context);

        var result = await filter.InvokeAsync(endpointContext, ctx => ValueTask.FromResult<object?>("OK"));

        result.Should().BeOfType<Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult>();
        var problem = (Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult)result!;
        problem.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        recordingStore.TryAcquireCalled.Should().BeFalse("Store must not be touched without tenant");
    }

    [Fact]
    public async Task Middleware_WhenAllowEmptyTenantTrue_PermitsExecutionUnderGuidEmpty()
    {
        var recordingStore = new RecordingProbeStore();
        var options = Options.Create(new IdempotencyOptions { AllowEmptyTenant = true });

        var executed = false;
        var middleware = new IdempotencyMiddleware(ctx =>
        {
            executed = true;
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/public-op";
        context.Request.Headers["Idempotency-Key"] = "sec-key-03";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context, recordingStore, options);

        executed.Should().BeTrue();
        context.Response.StatusCode.Should().Be(200);
        recordingStore.TryAcquireCalled.Should().BeTrue();
        recordingStore.LastTenantId.Should().Be(Guid.Empty);
    }

    [Fact]
    public async Task Middleware_ResolvesSubjectFromClaimTypesNameIdentifier_AndDifferentiatesFingerprint()
    {
        var recordingStore = new RecordingProbeStore();
        var options = Options.Create(new IdempotencyOptions());
        var tenant = Guid.NewGuid();

        var middleware = new IdempotencyMiddleware(ctx =>
        {
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        });

        // User Alice
        var ctxAlice = new DefaultHttpContext();
        ctxAlice.Items["TenantId"] = tenant;
        ctxAlice.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "user-alice")
        }, "TestAuth"));
        ctxAlice.Request.Method = "POST";
        ctxAlice.Request.Path = "/api/v1/transfers";
        ctxAlice.Request.Headers["Idempotency-Key"] = "transfer-01";
        ctxAlice.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"amount\":500}"));
        ctxAlice.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(ctxAlice, recordingStore, options);
        var fpAlice = recordingStore.LastFingerprint;

        // User Bob (same payload, same key, same tenant, different user)
        var ctxBob = new DefaultHttpContext();
        ctxBob.Items["TenantId"] = tenant;
        ctxBob.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "user-bob")
        }, "TestAuth"));
        ctxBob.Request.Method = "POST";
        ctxBob.Request.Path = "/api/v1/transfers";
        ctxBob.Request.Headers["Idempotency-Key"] = "transfer-01";
        ctxBob.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"amount\":500}"));
        ctxBob.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(ctxBob, recordingStore, options);
        var fpBob = recordingStore.LastFingerprint;

        fpAlice.Should().NotBeNull();
        fpBob.Should().NotBeNull();
        fpAlice.Should().NotBe(fpBob, "ClaimTypes.NameIdentifier resolution prevents cross-user replay (FINDING-SEC-002)");
    }

    private sealed class RecordingProbeStore : IIdempotencyStore
    {
        public bool TryAcquireCalled { get; private set; }
        public Guid? LastTenantId { get; private set; }
        public string? LastFingerprint { get; private set; }

        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            TryAcquireCalled = true;
            LastTenantId = tenantId;
            LastFingerprint = fingerprint;
            return Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null));
        }

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, System.Collections.Generic.IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) => Task.FromResult(true);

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
