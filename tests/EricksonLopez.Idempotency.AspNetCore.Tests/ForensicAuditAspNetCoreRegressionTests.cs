// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace EricksonLopez.Idempotency.AspNetCore.Tests;

/// <summary>
/// Regression tests verifying remediation of forensic audit findings in <see cref="EricksonLopez.Idempotency.AspNetCore"/>
/// (FND-ASPNET-001, 002, 004, 005, 006).
/// </summary>
public sealed class ForensicAuditAspNetCoreRegressionTests
{
    [Fact]
    public async Task ParameterizedRoute_And_QueryString_WithSameKey_ProduceFingerprintMismatchInsteadOfSilentCrossResourceReplay()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions { AllowEmptyTenant = true };
        var filter = new IdempotentEndpointFilter(store, options);
        var deleteEndpoint = CreateRouteEndpoint("/api/orders/{id:int}");

        // 1. DELETE /api/orders/1 vs DELETE /api/orders/2 with same key
        var ctx1 = CreateHttpContext("DELETE", "/api/orders/1", "", "k-delete-collision", deleteEndpoint);
        var res1 = await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(ctx1), _ => ValueTask.FromResult<object?>(Results.Ok(new { deletedId = 1 })));
        if (res1 is IResult r1) await r1.ExecuteAsync(ctx1);
        ctx1.Response.StatusCode.Should().Be(StatusCodes.Status200OK);

        var ctx2 = CreateHttpContext("DELETE", "/api/orders/2", "", "k-delete-collision", deleteEndpoint);
        var res2 = await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(ctx2), _ => ValueTask.FromResult<object?>(Results.Ok(new { deletedId = 2 })));
        if (res2 is IResult r2) await r2.ExecuteAsync(ctx2);
        ctx2.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict, "Different resolved route parameters (/orders/1 vs /orders/2) must NOT share the same fingerprint");

        // 2. POST /api/reports?year=2025 vs POST /api/reports?year=2026 with same key
        var reportEndpoint = CreateRouteEndpoint("/api/reports");
        var qCtx1 = CreateHttpContext("POST", "/api/reports", "?year=2025", "k-query-collision", reportEndpoint);
        var qRes1 = await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(qCtx1), _ => ValueTask.FromResult<object?>(Results.Ok(new { year = 2025 })));
        if (qRes1 is IResult qr1) await qr1.ExecuteAsync(qCtx1);
        qCtx1.Response.StatusCode.Should().Be(StatusCodes.Status200OK);

        var qCtx2 = CreateHttpContext("POST", "/api/reports", "?year=2026", "k-query-collision", reportEndpoint);
        var qRes2 = await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(qCtx2), _ => ValueTask.FromResult<object?>(Results.Ok(new { year = 2026 })));
        if (qRes2 is IResult qr2) await qr2.ExecuteAsync(qCtx2);
        qCtx2.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict, "Different query strings (?year=2025 vs ?year=2026) must NOT share the same fingerprint");
    }

    [Fact]
    public async Task EndpointFilter_MinimalApiReturningPocoOrString_PersistsAndReplaysFullSerializedPayload()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions { AllowEmptyTenant = true };
        var filter = new IdempotentEndpointFilter(store, options);
        var endpoint = CreateRouteEndpoint("/api/poco-orders");
        var executions = 0;

        var ctx1 = CreateHttpContext("POST", "/api/poco-orders", "", "k-poco-replay", endpoint, "{\"sku\":\"A\"}");
        var res1 = await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(ctx1), _ =>
        {
            Interlocked.Increment(ref executions);
            return ValueTask.FromResult<object?>(new PocoOrderDto("ORD-777", 42));
        });
        if (res1 is IResult r1) await r1.ExecuteAsync(ctx1);

        var ctx2 = CreateHttpContext("POST", "/api/poco-orders", "", "k-poco-replay", endpoint, "{\"sku\":\"A\"}");
        var res2 = await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(ctx2), _ =>
        {
            Interlocked.Increment(ref executions);
            return ValueTask.FromResult<object?>(new PocoOrderDto("ORD-999", 99));
        });
        if (res2 is IResult r2) await r2.ExecuteAsync(ctx2);

        ctx2.Response.Body.Position = 0;
        var replayedBody = await new StreamReader(ctx2.Response.Body, Encoding.UTF8).ReadToEndAsync();

        executions.Should().Be(1);
        ctx2.Response.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");
        replayedBody.Should().Contain("ORD-777", "Minimal API endpoints returning POCOs directly (non-IResult) must persist and replay the JSON body instead of 0 bytes");
    }

    [Fact]
    public async Task CombinedMiddlewareAndEndpointFilter_DoesNotSelfDeadlock_AndSafeGetSkipsMandatoryKeyRequirement()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions
        {
            AllowEmptyTenant = true,
            RequireIdempotencyKey = true
        };
        var optionsWrapper = Options.Create(options);

        // 1. Safe GET without Idempotency-Key must pass through even when RequireIdempotencyKey = true
        var getExecuted = false;
        var getMiddleware = new IdempotencyMiddleware(ctx =>
        {
            getExecuted = true;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        });
        var getCtx = CreateHttpContext("GET", "/health", "", idempotencyKey: null, CreateRouteEndpoint("/health"));
        await getMiddleware.InvokeAsync(getCtx, store, optionsWrapper);
        getExecuted.Should().BeTrue();
        getCtx.Response.StatusCode.Should().Be(StatusCodes.Status200OK);

        // 2. POST passing through BOTH IdempotencyMiddleware AND IdempotentEndpointFilter must NOT self-conflict with 409
        var filter = new IdempotentEndpointFilter(store, options);
        var postMiddleware = new IdempotencyMiddleware(async ctx =>
        {
            var filterResult = await filter.InvokeAsync(
                new DefaultEndpointFilterInvocationContext(ctx),
                _ => ValueTask.FromResult<object?>(Results.Ok(new { created = true })));
            if (filterResult is IResult httpRes)
            {
                await httpRes.ExecuteAsync(ctx);
            }
        });

        var postCtx = CreateHttpContext("POST", "/api/double-guarded", "", "k-double-guard", CreateRouteEndpoint("/api/double-guarded"));
        await postMiddleware.InvokeAsync(postCtx, store, optionsWrapper);
        postCtx.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task EndpointFilter_FallbackCacheMode_CacheMissDuringStoreOutage_Returns503Gracefully()
    {
        var store = new AlwaysOutageStore();
        var options = new IdempotencyOptions
        {
            AllowEmptyTenant = true,
            StoreResilience = new StoreResilienceOptions
            {
                Mode = StoreFailureMode.FallbackCache,
                EnableFallbackCache = true
            }
        };
        var filter = new IdempotentEndpointFilter(store, options);
        var ctx = CreateHttpContext("POST", "/api/outage-miss", "", "k-cold-miss-outage", CreateRouteEndpoint("/api/outage-miss"));

        var res = await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(ctx), _ => ValueTask.FromResult<object?>(Results.Ok()));
        if (res is IResult httpRes)
        {
            await httpRes.ExecuteAsync(ctx);
        }

        ctx.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        ctx.Response.Headers.RetryAfter.ToString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task UnmodifiedAttributeInheritsOptionsLeaseAndRetention_WhileExplicitAttributeOverridesOptions_AndNonPositiveThrows()
    {
        var actInvalidLease = () => new IdempotentAttribute { LeaseDurationSeconds = 0 };
        actInvalidLease.Should().Throw<ArgumentOutOfRangeException>();

        var actInvalidRetention = () => new IdempotentAttribute { RetentionDurationDays = -1 };
        actInvalidRetention.Should().Throw<ArgumentOutOfRangeException>();

        var spyStore = new LeaseSpyStore();
        var options = new IdempotencyOptions
        {
            AllowEmptyTenant = true,
            DefaultLeaseDuration = TimeSpan.FromMinutes(12),
            DefaultRetentionDuration = TimeSpan.FromDays(21)
        };
        var optionsWrapper = Options.Create(options);
        var executions = 0;

        var middleware = new IdempotencyMiddleware(async ctx =>
        {
            Interlocked.Increment(ref executions);
            ctx.Response.StatusCode = StatusCodes.Status201Created;
            await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("{\"ok\":true}"));
        });

        var endpointWithDefaultAttr = CreateRouteEndpoint("/api/inherit-options", new IdempotentAttribute());
        var ctx1 = CreateHttpContext("POST", "/api/inherit-options", "", "k-inherit-lease", endpointWithDefaultAttr);
        await middleware.InvokeAsync(ctx1, spyStore, optionsWrapper);
        ctx1.Response.StatusCode.Should().Be(StatusCodes.Status201Created);
        spyStore.LastLeaseDuration.Should().Be(TimeSpan.FromMinutes(12), "Unmodified [Idempotent] must inherit IdempotencyOptions.DefaultLeaseDuration");

        var endpointWithExplicitAttr = CreateRouteEndpoint("/api/explicit-attr", new IdempotentAttribute { LeaseDurationSeconds = 95 });
        var ctx2 = CreateHttpContext("POST", "/api/explicit-attr", "", "k-explicit-lease", endpointWithExplicitAttr);
        await middleware.InvokeAsync(ctx2, spyStore, optionsWrapper);
        spyStore.LastLeaseDuration.Should().Be(TimeSpan.FromSeconds(95), "Explicit LeaseDurationSeconds on [Idempotent] must override global options");
        executions.Should().Be(2);
    }

    private static DefaultHttpContext CreateHttpContext(
        string method,
        string path,
        string queryString,
        string? idempotencyKey,
        Endpoint? endpoint = null,
        string? requestJson = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var sp = services.BuildServiceProvider();

        var ctx = new DefaultHttpContext
        {
            RequestServices = sp
        };
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        if (!string.IsNullOrEmpty(queryString))
        {
            ctx.Request.QueryString = new QueryString(queryString);
        }
        if (idempotencyKey is not null)
        {
            ctx.Request.Headers["Idempotency-Key"] = idempotencyKey;
        }
        if (requestJson is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(requestJson);
            ctx.Request.Body = new MemoryStream(bytes);
            ctx.Request.ContentLength = bytes.Length;
            ctx.Request.ContentType = "application/json";
        }
        else
        {
            ctx.Request.Body = new MemoryStream();
        }

        ctx.Response.Body = new MemoryStream();
        if (endpoint is not null)
        {
            ctx.SetEndpoint(endpoint);
        }

        return ctx;
    }

    private static RouteEndpoint CreateRouteEndpoint(string pattern, params object[] metadata) =>
        new(
            _ => Task.CompletedTask,
            RoutePatternFactory.Parse(pattern),
            order: 0,
            new EndpointMetadataCollection(metadata),
            displayName: pattern);

    private sealed record PocoOrderDto(string OrderId, int Total);

    private sealed class AlwaysOutageStore : IIdempotencyStore
    {
        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            throw new IdempotencyTransientException("Simulated primary store outage");

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            throw new IdempotencyTransientException("Simulated primary store outage");

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) =>
            throw new IdempotencyTransientException("Simulated primary store outage");

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }

    private sealed class LeaseSpyStore : IIdempotencyStore
    {
        private readonly InMemoryIdempotencyStore _inner = new();
        public TimeSpan LastLeaseDuration { get; private set; }

        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            LastLeaseDuration = leaseDuration;
            return _inner.TryAcquireAsync(tenantId, scope, key, fingerprint, leaseDuration, retentionDuration, cancellationToken);
        }

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            _inner.MarkCompletedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, statusCode, headers, responseBody, retentionDuration, cancellationToken);

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) =>
            _inner.MarkFailedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, cancellationToken);

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
            _inner.CleanupExpiredRecordsAsync(utcNow, batchSize, cancellationToken);
    }
}
