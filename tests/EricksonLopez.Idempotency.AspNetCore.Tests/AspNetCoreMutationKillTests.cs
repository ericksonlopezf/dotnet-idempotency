// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace EricksonLopez.Idempotency.AspNetCore.Tests;

public sealed partial class AspNetCoreMutationKillTests
{
    [Fact]
    public async Task BoundedResponseCaptureStream_WriteAndAsyncExceedingLimit_StreamsDirectlyToTarget()
    {
        using var target = new TrackingFlushMemoryStream();
        using var capture = new BoundedResponseCaptureStream(target, maxLimit: 5);

        capture.CanRead.Should().BeFalse();
        capture.CanSeek.Should().BeFalse();
        capture.CanWrite.Should().BeTrue();
        capture.Length.Should().Be(0);

        capture.GetCapturedBytes().Should().BeEmpty();
        capture.GetCapturedMemory().IsEmpty.Should().BeTrue();

        // Sync Write within exact boundary (3 + 2 == 5)
        capture.Write(new byte[] { 1, 2, 3 }, 0, 3);
        capture.Write(new byte[] { 4, 5 }, 0, 2);
        capture.LimitExceeded.Should().BeFalse();
        capture.Length.Should().Be(5);
        capture.GetCapturedBytes().Should().Equal(1, 2, 3, 4, 5);
        capture.GetCapturedMemory().ToArray().Should().Equal(1, 2, 3, 4, 5);
        capture.Flush();
        await capture.FlushAsync(CancellationToken.None);
        target.SyncFlushCount.Should().Be(0);
        target.AsyncFlushCount.Should().Be(0);
        target.Length.Should().Be(0);

        await capture.FlushToTargetAsync();
        await capture.FlushToTargetAsync();
        target.ToArray().Should().Equal(1, 2, 3, 4, 5);

        // Async WriteAsync exact boundary (2 + 3 == 5) must NOT trigger LimitExceeded
        using var targetExactAsync = new TrackingFlushMemoryStream();
        using var captureExactAsync = new BoundedResponseCaptureStream(targetExactAsync, maxLimit: 5);
        await captureExactAsync.WriteAsync(new ReadOnlyMemory<byte>(new byte[] { 1, 2 }), CancellationToken.None);
        await captureExactAsync.WriteAsync(new ReadOnlyMemory<byte>(new byte[] { 3, 4, 5 }), CancellationToken.None);
        captureExactAsync.LimitExceeded.Should().BeFalse();
        captureExactAsync.Length.Should().Be(5);

        // Exceed limit via sync Write
        using var targetSyncOverflow = new TrackingFlushMemoryStream();
        using var captureSyncOverflow = new BoundedResponseCaptureStream(targetSyncOverflow, maxLimit: 4);
        captureSyncOverflow.Write(new byte[] { 10, 20 }, 0, 2);
        captureSyncOverflow.Write(new byte[] { 30, 40, 50 }, 0, 3);
        captureSyncOverflow.Position.Should().Be(0, "overflow must clear _buffer and return without writing to _buffer");
        captureSyncOverflow.LimitExceeded.Should().BeTrue();
        captureSyncOverflow.Length.Should().Be(5);
        captureSyncOverflow.GetCapturedBytes().Should().BeEmpty();
        captureSyncOverflow.GetCapturedMemory().IsEmpty.Should().BeTrue();
        captureSyncOverflow.Write(new byte[] { 60 }, 0, 1);
        captureSyncOverflow.Write(new byte[] { 61, 62, 63, 64, 65 }, 0, 5);
        captureSyncOverflow.Flush();
        targetSyncOverflow.SyncFlushCount.Should().Be(1);
        await captureSyncOverflow.FlushAsync(CancellationToken.None);
        targetSyncOverflow.AsyncFlushCount.Should().Be(1);
        targetSyncOverflow.ToArray().Should().Equal(10, 20, 30, 40, 50, 60, 61, 62, 63, 64, 65);

        // Exceed limit via WriteAsync on non-seekable target stream (Length returns 0)
        using var nonSeekableTarget = new NonSeekableStream();
        using var captureAsyncOverflow = new BoundedResponseCaptureStream(nonSeekableTarget, maxLimit: 4);
#pragma warning disable CA1835
        await captureAsyncOverflow.WriteAsync(new byte[] { 1, 2 }, 0, 2, CancellationToken.None);
#pragma warning restore CA1835
        await captureAsyncOverflow.WriteAsync(new ReadOnlyMemory<byte>(new byte[] { 3, 4, 5 }), CancellationToken.None);
        captureAsyncOverflow.Position.Should().Be(0, "async overflow must clear _buffer and return without writing to _buffer");
        captureAsyncOverflow.LimitExceeded.Should().BeTrue();
        captureAsyncOverflow.Length.Should().Be(0);
        await captureAsyncOverflow.WriteAsync(new ReadOnlyMemory<byte>(new byte[] { 6 }), CancellationToken.None);
        await captureAsyncOverflow.WriteAsync(new ReadOnlyMemory<byte>(new byte[] { 7, 8, 9, 10, 11 }), CancellationToken.None);
        await captureAsyncOverflow.FlushToTargetAsync();
        nonSeekableTarget.ToArray().Should().Equal(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11);

        // Dispose(true) disposes internal _buffer -> Position throws ObjectDisposedException
        var disposeSync = new BoundedResponseCaptureStream(new MemoryStream(), 10);
        disposeSync.Dispose();
        ((Action)(() => _ = disposeSync.Position)).Should().Throw<ObjectDisposedException>();

        var disposeAsync = new BoundedResponseCaptureStream(new MemoryStream(), 10);
        await disposeAsync.DisposeAsync();
        ((Action)(() => _ = disposeAsync.Position)).Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void IdempotentAttribute_InvalidBoundaries_ThrowWithDescriptiveMessages()
    {
        var attr = new IdempotentAttribute();
        var actBadLease = () => attr.LeaseDurationSeconds = 0;
        actBadLease.Should().Throw<ArgumentOutOfRangeException>().Which.Message.Should().Contain("LeaseDurationSeconds");

        var actBadRetention = () => attr.RetentionDurationDays = 0;
        actBadRetention.Should().Throw<ArgumentOutOfRangeException>().Which.Message.Should().Contain("RetentionDurationDays");

        attr.LeaseDurationSeconds = 1;
        attr.HasExplicitLeaseDuration.Should().BeTrue();
        attr.RetentionDurationDays = 1;
        attr.HasExplicitRetentionDuration.Should().BeTrue();
    }

    [Fact]
    public void IdempotencyMiddleware_BuildOperationDescriptor_NormalizesEmptyPathAndQuery()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.Path = PathString.Empty;
        ctx.Request.QueryString = new QueryString("?a=1");

        var desc = IdempotencyMiddleware.BuildOperationDescriptor(ctx.Request, "/other");
        desc.Should().Be("POST /?a=1");

        var ctxNoQuery = new DefaultHttpContext();
        ctxNoQuery.Request.Method = "POST";
        ctxNoQuery.Request.Path = "/orders";
        IdempotencyMiddleware.BuildOperationDescriptor(ctxNoQuery.Request, "/orders").Should().Be("POST");
    }

    [Fact]
    public async Task IdempotentEndpointFilter_NullGuardsAndDefaultSpiExecution_WorkEndToEnd()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions { AllowEmptyTenant = true };
        var explicitEngine = new IdempotencyEngine(
            store,
            new DefaultIdempotencyPolicy(options),
            SystemTextJsonIdempotencySerializer.Create(options),
            new AsyncLocalIdempotencyContextAccessor(),
            NullLogger<IdempotencyEngine>.Instance,
            null,
            options);

        var actNullStore = () => new IdempotentEndpointFilter(null!, options, engine: explicitEngine);
        actNullStore.Should().Throw<ArgumentNullException>().WithParameterName("store");

        var actNullOptions = () => new IdempotentEndpointFilter(store, null!, engine: explicitEngine);
        actNullOptions.Should().Throw<ArgumentNullException>().WithParameterName("options");

        // Verify custom SPI instances (contextAccessor, fingerprintGenerator, engine) are honored instead of fallbacks
        var services = new ServiceCollection();
        services.AddLogging();
        await using var sp = services.BuildServiceProvider();

        var customAccessor = new SpyContextAccessor();
        var customFp = new SpyFingerprintGenerator();
        var customEngineCalls = 0;
        var customFilter = new IdempotentEndpointFilter(
            store,
            options,
            contextAccessor: customAccessor,
            fingerprintGenerator: customFp,
            engine: explicitEngine);
        var customHttp = new DefaultHttpContext { RequestServices = sp };
        customHttp.Request.Method = "POST";
        customHttp.Request.Path = "/filter-custom-spi";
        customHttp.Request.Headers["Idempotency-Key"] = "filter-custom-k1";
        customHttp.Response.Body = new MemoryStream();
        await customFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(customHttp), _ =>
        {
            customEngineCalls++;
            return ValueTask.FromResult<object?>(Results.Ok(new { Ok = true }));
        });
        customEngineCalls.Should().Be(1);
        customFp.CallCount.Should().Be(1);

        // Verify non-null explicit engine bypasses creating a fallback engine and default contextAccessor is used when null
        var spyStore = new SpyCountingStore(store);
        var spyFilter = new IdempotentEndpointFilter(spyStore, options, contextAccessor: null, fingerprintGenerator: customFp, engine: explicitEngine);
        var spyHttp = new DefaultHttpContext { RequestServices = sp };
        spyHttp.Request.Method = "POST";
        spyHttp.Request.Path = "/filter-explicit-engine";
        spyHttp.Request.Headers["Idempotency-Key"] = "filter-explicit-k1";
        spyHttp.Response.Body = new MemoryStream();
        await spyFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(spyHttp), _ => ValueTask.FromResult<object?>(Results.Ok(new { Ok = true })));
        spyStore.TryAcquireCalls.Should().Be(0, "Explicit engine uses inner store, not the wrapper spyStore");

        // Verify custom contextAccessor IS used when engine == null (kills IdempotentEndpointFilter L91)
        var accessorOnly = new SpyContextAccessor();
        var accessorOnlyFilter = new IdempotentEndpointFilter(store, options, contextAccessor: accessorOnly);
        var accHttp = new DefaultHttpContext { RequestServices = sp };
        accHttp.Request.Method = "POST";
        accHttp.Request.Path = "/filter-accessor-only";
        accHttp.Request.Headers["Idempotency-Key"] = "filter-acc-k1";
        accHttp.Response.Body = new MemoryStream();
        IdempotencyContext? observedInHandler = null;
        await accessorOnlyFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(accHttp), _ =>
        {
            observedInHandler = accessorOnly.IdempotencyContext;
            return ValueTask.FromResult<object?>(Results.Ok(new { Ok = true }));
        });
        observedInHandler.Should().NotBeNull("custom contextAccessor must receive active IdempotencyContext when engine is null");

        // Construct with default SPIs (null contextAccessor, null fingerprintGenerator, null engine) and invoke!
        var filter = new IdempotentEndpointFilter(store, options);
        var httpContext = new DefaultHttpContext { RequestServices = sp };
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/filter-default";
        httpContext.Request.Headers["Idempotency-Key"] = "filter-default-k1";
        httpContext.Response.Body = new MemoryStream();

        var endpointCtx = new DefaultEndpointFilterInvocationContext(httpContext);
        var execCount = 0;
        EndpointFilterDelegate next = _ =>
        {
            execCount++;
            return ValueTask.FromResult<object?>(Results.Ok(new { Ok = true }));
        };

        var r1 = await filter.InvokeAsync(endpointCtx, next);
        var r2 = await filter.InvokeAsync(endpointCtx, next);
        r1.Should().NotBeNull();
        r2.Should().NotBeNull();
        execCount.Should().Be(1);
    }

    [Fact]
    public async Task UseIdempotency_MiddlewarePipeline_ResolvesDependenciesAndInvokesNext()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAspNetCoreIdempotency();
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        await using var provider = services.BuildServiceProvider();

        var app = new ApplicationBuilder(provider);
        app.UseIdempotency();
        var nextCalled = false;
        app.Run(ctx =>
        {
            nextCalled = true;
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        });

        var pipeline = app.Build();
        var httpContext = new DefaultHttpContext { RequestServices = provider };
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/test-use-idempotency";
        httpContext.Response.Body = new MemoryStream();

        await pipeline(httpContext);
        nextCalled.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(200);
    }

    [Fact]
    public async Task IdempotencyMiddleware_ReentrancyInvalidKeyAndTenantGuards_ReturnExpectedProblemResponses()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions { AllowEmptyTenant = false };
        var reentrantCalls = 0;
        var mw = new IdempotencyMiddleware(ctx =>
        {
            reentrantCalls++;
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        });

        // 1. ActivePipelineItemKey set while options.Enabled == true -> must bypass without store acquire
        var spyStore = new SpyCountingStore(store);
        var reentrantCtx = new DefaultHttpContext();
        reentrantCtx.Items[IdempotencyMiddleware.ActivePipelineItemKey] = true;
        reentrantCtx.Request.Method = "POST";
        reentrantCtx.Request.Path = "/reentrant";
        reentrantCtx.Response.Body = new MemoryStream();
        await mw.InvokeAsync(reentrantCtx, spyStore, Options.Create(options));
        reentrantCalls.Should().Be(1);
        spyStore.TryAcquireCalls.Should().Be(0);

        // 1b. options.Enabled == false without ActivePipelineItemKey -> bypasses without store acquire (kills L70)
        var disabledOpts = new IdempotencyOptions { Enabled = false, AllowEmptyTenant = true };
        var disabledCtx = new DefaultHttpContext();
        disabledCtx.Request.Method = "POST";
        disabledCtx.Request.Path = "/disabled-mw";
        disabledCtx.Response.Body = new MemoryStream();
        await mw.InvokeAsync(disabledCtx, spyStore, Options.Create(disabledOpts));
        reentrantCalls.Should().Be(2);
        spyStore.TryAcquireCalls.Should().Be(0);

        // 1c. [Idempotent(Required = false)] without header -> passes through via return at L126 without throwing InvalidOperationException
        var optEp = new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/opt-req"), 0, new EndpointMetadataCollection(new IdempotentAttribute { Required = false }), "opt-req");
        var optCtx = new DefaultHttpContext();
        optCtx.SetEndpoint(optEp);
        optCtx.Request.Method = "POST";
        optCtx.Request.Path = "/opt-req";
        optCtx.Response.Body = new MemoryStream();
        await mw.InvokeAsync(optCtx, spyStore, Options.Create(options));
        reentrantCalls.Should().Be(3);
        spyStore.TryAcquireCalls.Should().Be(0);

        // 2. Invalid key (control char / >256 chars) -> 400 ProblemDetails
        var invalidKeyCtx = new DefaultHttpContext();
        invalidKeyCtx.Request.Method = "POST";
        invalidKeyCtx.Request.Path = "/invalid-key";
        invalidKeyCtx.Request.Headers["Idempotency-Key"] = new string('x', 300);
        invalidKeyCtx.Response.Body = new MemoryStream();
        await mw.InvokeAsync(invalidKeyCtx, store, Options.Create(options));
        invalidKeyCtx.Response.StatusCode.Should().Be(400);
        invalidKeyCtx.Response.ContentType.Should().Be("application/problem+json");
        invalidKeyCtx.Response.Body.Position = 0;
        var invalidKeyBody = await new StreamReader(invalidKeyCtx.Response.Body).ReadToEndAsync();
        invalidKeyBody.Should().Contain("Invalid Idempotency Key").And.Contain("rfc9110#section-15.5.1");

        // 3. Missing Tenant when AllowEmptyTenant == false -> 401 ProblemDetails
        var noTenantCtx = new DefaultHttpContext();
        noTenantCtx.Request.Method = "POST";
        noTenantCtx.Request.Path = "/no-tenant";
        noTenantCtx.Request.Headers["Idempotency-Key"] = "valid-k1";
        noTenantCtx.Response.Body = new MemoryStream();
        await mw.InvokeAsync(noTenantCtx, store, Options.Create(options));
        noTenantCtx.Response.StatusCode.Should().Be(401);
        noTenantCtx.Response.ContentType.Should().Be("application/problem+json");
        noTenantCtx.Response.Body.Position = 0;
        var noTenantBody = await new StreamReader(noTenantCtx.Response.Body).ReadToEndAsync();
        noTenantBody.Should().Contain("Tenant Resolution Failed").And.Contain("rfc9110#section-15.5.2").And.Contain("AllowEmptyTenant is false");

        // 3b. Missing Tenant on Filter returns 401 ProblemDetails with exact message
        var fServices = new ServiceCollection();
        fServices.AddLogging();
        await using var fSp = fServices.BuildServiceProvider();
        var fNoTenantFilter = new IdempotentEndpointFilter(store, options);
        var fNoTenantCtx = new DefaultHttpContext { RequestServices = fSp };
        fNoTenantCtx.Request.Method = "POST"; fNoTenantCtx.Request.Path = "/f-no-tenant"; fNoTenantCtx.Request.Headers["Idempotency-Key"] = "f-nt-1"; fNoTenantCtx.Response.Body = new MemoryStream();
        var fNtRes = await fNoTenantFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fNoTenantCtx), _ => ValueTask.FromResult<object?>(Results.Ok()));
        if (fNtRes is IResult fNtIr) await fNtIr.ExecuteAsync(fNoTenantCtx);
        fNoTenantCtx.Response.StatusCode.Should().Be(401);
        fNoTenantCtx.Response.Body.Position = 0;
        (await new StreamReader(fNoTenantCtx.Response.Body).ReadToEndAsync()).Should().Contain("Tenant Resolution Failed").And.Contain("rfc9110#section-15.5.2").And.Contain("AllowEmptyTenant is false");
    }

    [Fact]
    public async Task IdempotencyMiddlewareAndFilter_ScopeSubjectAndRequestBodyLimits_EnforceBoundariesAndRestoreBody()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions
        {
            AllowEmptyTenant = true,
            MaxRequestBodySizeBytes = 5,
            DefaultLeaseDuration = TimeSpan.FromSeconds(10),
            DefaultRetentionDuration = TimeSpan.FromMinutes(1)
        };

        var capturedScopes = new List<string>();
        var capturingFp = new CapturingFingerprintGenerator(capturedScopes);
        var mw = new IdempotencyMiddleware(async ctx =>
        {
            ctx.Request.Body.CanSeek.Should().BeTrue();
            ctx.Request.Body.Position.Should().Be(0);
            using var reader = new StreamReader(ctx.Request.Body, leaveOpen: true);
            _ = await reader.ReadToEndAsync();
            ctx.Response.StatusCode = 200;
        });

        // RoutePattern without leading '/' normalized to '/orders/{id}' + User subject fallback chain
        var epNoLeadingSlash = new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("orders/{id}"), 0, EndpointMetadataCollection.Empty, "orders");
        var ctxSub = new DefaultHttpContext();
        ctxSub.SetEndpoint(epNoLeadingSlash);
        ctxSub.Request.Method = "POST";
        ctxSub.Request.Path = "/orders/42";
        ctxSub.Request.Headers["Idempotency-Key"] = "scope-sub-1";
        ctxSub.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("12345")); // exact MaxRequestBodySizeBytes == 5 allowed!
        ctxSub.Request.ContentLength = 5;
        ctxSub.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "u-sub"), new Claim(ClaimTypes.NameIdentifier, "u-nid")], "test"));
        ctxSub.Response.Body = new MemoryStream();
        await mw.InvokeAsync(ctxSub, store, Options.Create(options), fingerprintGenerator: capturingFp);
        ctxSub.Response.StatusCode.Should().Be(200);
        capturedScopes[0].Should().Be("/orders/{id}");
        capturingFp.Subjects[0].Should().Be("u-sub");

        // NameIdentifier & Identity.Name fallbacks in Middleware & Filter
        var ctxNid = new DefaultHttpContext();
        ctxNid.Request.Method = "POST";
        ctxNid.Request.Path = "/nid";
        ctxNid.Request.Headers["Idempotency-Key"] = "scope-nid-1";
        ctxNid.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "u-nid"), new Claim(ClaimTypes.Name, "u-name")], "test"));
        ctxNid.Response.Body = new MemoryStream();
        await mw.InvokeAsync(ctxNid, store, Options.Create(options), fingerprintGenerator: capturingFp);
        capturingFp.Subjects[^1].Should().Be("u-nid");

        var ctxName = new DefaultHttpContext();
        ctxName.Request.Method = "POST";
        ctxName.Request.Path = "/uname";
        ctxName.Request.Headers["Idempotency-Key"] = "scope-name-1";
        ctxName.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "u-name")], "test"));
        ctxName.Response.Body = new MemoryStream();
        await mw.InvokeAsync(ctxName, store, Options.Create(options), fingerprintGenerator: capturingFp);
        capturingFp.Subjects[^1].Should().Be("u-name");

        // ContentLength > MaxRequestBodySizeBytes -> 413
        var ctxLenOver = new DefaultHttpContext();
        ctxLenOver.Request.Method = "POST";
        ctxLenOver.Request.Path = "/too-big-len";
        ctxLenOver.Request.Headers["Idempotency-Key"] = "big-len-1";
        ctxLenOver.Request.ContentLength = 6;
        ctxLenOver.Request.Body = new MemoryStream(new byte[6]);
        ctxLenOver.Response.Body = new MemoryStream();
        await mw.InvokeAsync(ctxLenOver, store, Options.Create(options));
        ctxLenOver.Response.StatusCode.Should().Be(413);
        ctxLenOver.Response.ContentType.Should().Be("application/problem+json");
        ctxLenOver.Response.Body.Position = 0;
        (await new StreamReader(ctxLenOver.Response.Body).ReadToEndAsync()).Should().Contain("Payload Too Large").And.Contain("rfc9110#section-15.5.14").And.Contain("exceeds the maximum allowed size");

        // Non-seekable stream <= 5 allowed AND original stream restored in finally!
        var nonSeekOk = new ReadableNonSeekableStream(Encoding.UTF8.GetBytes("abcde"));
        var ctxStreamOk = new DefaultHttpContext();
        ctxStreamOk.Request.Method = "POST";
        ctxStreamOk.Request.Path = "/stream-ok";
        ctxStreamOk.Request.Headers["Idempotency-Key"] = "stream-ok-1";
        ctxStreamOk.Request.Body = nonSeekOk;
        ctxStreamOk.Response.Body = new MemoryStream();
        await mw.InvokeAsync(ctxStreamOk, store, Options.Create(options));
        ctxStreamOk.Response.StatusCode.Should().Be(200);
        ctxStreamOk.Request.Body.CanSeek.Should().BeTrue();

        // Non-seekable stream == 6 bytes (no ContentLength) -> 413
        var ctxStreamOver = new DefaultHttpContext();
        ctxStreamOver.Request.Method = "POST";
        ctxStreamOver.Request.Path = "/stream-over";
        ctxStreamOver.Request.Headers["Idempotency-Key"] = "stream-over-1";
        ctxStreamOver.Request.Body = new ReadableNonSeekableStream(Encoding.UTF8.GetBytes("abcdef"));
        ctxStreamOver.Response.Body = new MemoryStream();
        await mw.InvokeAsync(ctxStreamOver, store, Options.Create(options));
        ctxStreamOver.Response.StatusCode.Should().Be(413);
        ctxStreamOver.Response.Body.Position = 0;
        (await new StreamReader(ctxStreamOver.Response.Body).ReadToEndAsync()).Should().Contain("exceeds the maximum allowed size");

        // MaxRequestBodySizeBytes == 0 via backing field disables body size limit
        var noLimitOpts = new IdempotencyOptions { AllowEmptyTenant = true };
        typeof(IdempotencyOptions).GetField("_maxRequestBodySizeBytes", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(noLimitOpts, 0L);
        var ctxNoLimit = new DefaultHttpContext();
        ctxNoLimit.Request.Method = "POST";
        ctxNoLimit.Request.Path = "/no-limit";
        ctxNoLimit.Request.Headers["Idempotency-Key"] = "nolim-1";
        ctxNoLimit.Request.Body = new MemoryStream(new byte[20]);
        ctxNoLimit.Response.Body = new MemoryStream();
        await mw.InvokeAsync(ctxNoLimit, store, Options.Create(noLimitOpts));
        ctxNoLimit.Response.StatusCode.Should().Be(200);

        // Retention < Lease throws InvalidOperationException; Retention == Lease succeeds
        var shortRetOpts = new IdempotencyOptions { AllowEmptyTenant = true, DefaultLeaseDuration = TimeSpan.FromDays(2), DefaultRetentionDuration = TimeSpan.FromDays(3) };
        var shortRetEp = new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/ret"), 0, new EndpointMetadataCollection(new IdempotentAttribute { RetentionDurationDays = 1 }), "ret");
        var ctxShortRet = new DefaultHttpContext();
        ctxShortRet.SetEndpoint(shortRetEp);
        ctxShortRet.Request.Method = "POST";
        ctxShortRet.Request.Path = "/ret";
        ctxShortRet.Request.Headers["Idempotency-Key"] = "ret-short-1";
        ctxShortRet.Response.Body = new MemoryStream();
        await ((Func<Task>)(() => mw.InvokeAsync(ctxShortRet, store, Options.Create(shortRetOpts))))
            .Should().ThrowAsync<InvalidOperationException>().Where(e => e.Message.Contains("Effective retention duration", StringComparison.Ordinal));

        // Check ActivePipelineItemKey set inside delegate and removed afterwards + DI IdempotencyEngine & contextAccessor honored + normal response logs 0 warnings
        var akMwLogger = new SpyCategoryLogger<IdempotencyMiddleware>();
        var engLogger = new SpyCategoryLogger<IdempotencyEngine>();
        var spyAccessor = new SpyContextAccessor();
        var diEngineOpts = new IdempotencyOptions { AllowEmptyTenant = true };
        var diEngine = new IdempotencyEngine(store, new DefaultIdempotencyPolicy(diEngineOpts), SystemTextJsonIdempotencySerializer.Create(diEngineOpts), spyAccessor, engLogger, null, diEngineOpts);
        var diServices = new ServiceCollection();
        diServices.AddSingleton<ILogger<IdempotencyMiddleware>>(akMwLogger);
        diServices.AddSingleton<ILogger<IdempotencyEngine>>(engLogger);
        diServices.AddSingleton(diEngine);
        await using var diSp = diServices.BuildServiceProvider();

        var itemKeyInside = false;
        var mwActiveKey = new IdempotencyMiddleware(ctx =>
        {
            itemKeyInside = ctx.Items.ContainsKey(IdempotencyMiddleware.ActivePipelineItemKey);
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        });
        var akCtx = new DefaultHttpContext { RequestServices = diSp };
        akCtx.Request.Method = "POST"; akCtx.Request.Path = "/ak-mw"; akCtx.Request.Headers["Idempotency-Key"] = "ak-mw-1"; akCtx.Response.Body = new MemoryStream();
        await mwActiveKey.InvokeAsync(akCtx, new SpyCountingStore(store), Options.Create(diEngineOpts), contextAccessor: spyAccessor);
        itemKeyInside.Should().BeTrue();
        akCtx.Items.ContainsKey(IdempotencyMiddleware.ActivePipelineItemKey).Should().BeFalse();
        akMwLogger.Warnings.Should().BeEmpty();

        // Filter ActivePipelineItemKey inside/after & no warnings on small body
        var fItemKeyInside = false;
        var fAkFilter = new IdempotentEndpointFilter(store, diEngineOpts);
        var fAkCtx = new DefaultHttpContext { RequestServices = diSp };
        fAkCtx.Request.Method = "POST"; fAkCtx.Request.Path = "/ak-f"; fAkCtx.Request.Headers["Idempotency-Key"] = "ak-f-1"; fAkCtx.Response.Body = new MemoryStream();
        await fAkFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fAkCtx), ctx =>
        {
            fItemKeyInside = ctx.HttpContext.Items.ContainsKey(IdempotencyMiddleware.ActivePipelineItemKey);
            return ValueTask.FromResult<object?>("ok");
        });
        fItemKeyInside.Should().BeTrue();
        fAkCtx.Items.ContainsKey(IdempotencyMiddleware.ActivePipelineItemKey).Should().BeFalse();

        // Same RequestBody/Scope/Subject/Retention guards on IdempotentEndpointFilter!
        var filter = new IdempotentEndpointFilter(store, options, fingerprintGenerator: capturingFp);
        var fServices = new ServiceCollection();
        fServices.AddLogging();
        await using var fSp = fServices.BuildServiceProvider();
        var fCtxInvalidKey = new DefaultHttpContext { RequestServices = fSp };
        fCtxInvalidKey.Request.Method = "POST";
        fCtxInvalidKey.Request.Path = "/f-bad-k";
        fCtxInvalidKey.Request.Headers["Idempotency-Key"] = new string('z', 300);
        fCtxInvalidKey.Response.Body = new MemoryStream();
        var fInvalidRes = await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fCtxInvalidKey), _ => ValueTask.FromResult<object?>(Results.Ok()));
        if (fInvalidRes is IResult fInvalidIRes) await fInvalidIRes.ExecuteAsync(fCtxInvalidKey);
        fCtxInvalidKey.Response.StatusCode.Should().Be(400);
        fInvalidRes.Should().NotBeNull();

        var fCtxSub = new DefaultHttpContext { RequestServices = fSp };
        fCtxSub.SetEndpoint(epNoLeadingSlash);
        fCtxSub.Request.Method = "POST";
        fCtxSub.Request.Path = "/orders/99";
        fCtxSub.Request.Headers["Idempotency-Key"] = "f-sub-1";
        fCtxSub.Request.ContentLength = 5;
        fCtxSub.Request.Body = new ReadableNonSeekableStream(Encoding.UTF8.GetBytes("12345"));
        fCtxSub.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "f-sub-top"), new Claim(ClaimTypes.NameIdentifier, "f-nid"), new Claim(ClaimTypes.Name, "f-name")], "test"));
        fCtxSub.Response.Body = new MemoryStream();
        await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fCtxSub), ctx =>
        {
            ctx.HttpContext.Request.Body.CanSeek.Should().BeTrue();
            ctx.HttpContext.Request.Body.Position.Should().Be(0);
            return ValueTask.FromResult<object?>(Results.Ok(new { Ok = true }));
        });
        capturedScopes[^1].Should().Be("/orders/{id}");
        capturingFp.Subjects[^1].Should().Be("f-sub-top");
        fCtxSub.Request.Body.CanSeek.Should().BeTrue();

        var epWithSlash = new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/orders/{id}"), 0, EndpointMetadataCollection.Empty, "orders-slash");
        var fCtxNid = new DefaultHttpContext { RequestServices = fSp };
        fCtxNid.SetEndpoint(epWithSlash);
        fCtxNid.Request.Method = "POST";
        fCtxNid.Request.Path = "/orders/98";
        fCtxNid.Request.Headers["Idempotency-Key"] = "f-nid-1";
        fCtxNid.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "f-nid"), new Claim(ClaimTypes.Name, "f-name")], "test"));
        fCtxNid.Response.Body = new MemoryStream();
        await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fCtxNid), _ => ValueTask.FromResult<object?>(Results.Ok()));
        capturedScopes[^1].Should().Be("/orders/{id}");
        capturingFp.Subjects[^1].Should().Be("f-nid");

        var fCtxName = new DefaultHttpContext { RequestServices = fSp };
        fCtxName.Request.Method = "POST";
        fCtxName.Request.Path = "/f-uname";
        fCtxName.Request.Headers["Idempotency-Key"] = "f-name-1";
        fCtxName.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "f-name")], "test"));
        fCtxName.Response.Body = new MemoryStream();
        await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fCtxName), _ => ValueTask.FromResult<object?>(Results.Ok()));
        capturingFp.Subjects[^1].Should().Be("f-name");

        var fCtxLenOver = new DefaultHttpContext { RequestServices = fSp };
        fCtxLenOver.Request.Method = "POST";
        fCtxLenOver.Request.Path = "/f-len";
        fCtxLenOver.Request.Headers["Idempotency-Key"] = "f-len-1";
        fCtxLenOver.Request.ContentLength = 6;
        fCtxLenOver.Request.Body = new MemoryStream(new byte[6]);
        fCtxLenOver.Response.Body = new MemoryStream();
        var fLenRes = await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fCtxLenOver), _ => ValueTask.FromResult<object?>(Results.Ok()));
        if (fLenRes is IResult fLenIRes) await fLenIRes.ExecuteAsync(fCtxLenOver);
        fCtxLenOver.Response.StatusCode.Should().Be(413);
        fCtxLenOver.Response.Body.Position = 0;
        (await new StreamReader(fCtxLenOver.Response.Body).ReadToEndAsync()).Should().Contain("Payload Too Large").And.Contain("rfc9110#section-15.5.14").And.Contain("exceeds the maximum allowed size");

        var fCtxStreamOver = new DefaultHttpContext { RequestServices = fSp };
        fCtxStreamOver.Request.Method = "POST";
        fCtxStreamOver.Request.Path = "/f-sover";
        fCtxStreamOver.Request.Headers["Idempotency-Key"] = "f-sover-1";
        fCtxStreamOver.Request.Body = new ReadableNonSeekableStream(new byte[6]);
        fCtxStreamOver.Response.Body = new MemoryStream();
        var fStreamRes = await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fCtxStreamOver), _ => ValueTask.FromResult<object?>(Results.Ok()));
        if (fStreamRes is IResult fStreamIRes) await fStreamIRes.ExecuteAsync(fCtxStreamOver);
        fCtxStreamOver.Response.StatusCode.Should().Be(413);
        fCtxStreamOver.Response.Body.Position = 0;
        (await new StreamReader(fCtxStreamOver.Response.Body).ReadToEndAsync()).Should().Contain("Payload Too Large").And.Contain("rfc9110#section-15.5.14").And.Contain("exceeds the maximum allowed size");

        var noLimFilter = new IdempotentEndpointFilter(store, noLimitOpts);
        var fCtxNoLim = new DefaultHttpContext { RequestServices = fSp };
        fCtxNoLim.Request.Method = "POST";
        fCtxNoLim.Request.Path = "/f-nolim";
        fCtxNoLim.Request.Headers["Idempotency-Key"] = "f-nolim-1";
        fCtxNoLim.Request.Body = new MemoryStream(new byte[20]);
        fCtxNoLim.Response.Body = new MemoryStream();
        var fNoLimRes = await noLimFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fCtxNoLim), _ => ValueTask.FromResult<object?>(Results.Ok()));
        if (fNoLimRes is IResult fNoLimIRes) await fNoLimIRes.ExecuteAsync(fCtxNoLim);
        fCtxNoLim.Response.StatusCode.Should().Be(200);

        var shortRetFilter = new IdempotentEndpointFilter(store, shortRetOpts);
        var fCtxShortRet = new DefaultHttpContext { RequestServices = fSp };
        fCtxShortRet.SetEndpoint(shortRetEp);
        fCtxShortRet.Request.Method = "POST";
        fCtxShortRet.Request.Path = "/f-ret";
        fCtxShortRet.Request.Headers["Idempotency-Key"] = "f-ret-1";
        fCtxShortRet.Response.Body = new MemoryStream();
        await ((Func<Task>)(() => shortRetFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fCtxShortRet), _ => ValueTask.FromResult<object?>(Results.Ok())).AsTask()))
            .Should().ThrowAsync<InvalidOperationException>().Where(e => e.Message.Contains("retention duration", StringComparison.OrdinalIgnoreCase));

        // Exact equal Retention == Lease succeeds on both Middleware and Filter
        var eqRetOpts = new IdempotencyOptions { AllowEmptyTenant = true, DefaultLeaseDuration = TimeSpan.FromDays(1), DefaultRetentionDuration = TimeSpan.FromDays(1) };
        var eqRetEp = new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/ret-eq"), 0, new EndpointMetadataCollection(new IdempotentAttribute { RetentionDurationDays = 1 }), "ret-eq");
        var ctxEqRet = new DefaultHttpContext { RequestServices = fSp };
        ctxEqRet.SetEndpoint(eqRetEp); ctxEqRet.Request.Method = "POST"; ctxEqRet.Request.Path = "/ret-eq"; ctxEqRet.Request.Headers["Idempotency-Key"] = "ret-eq-mw"; ctxEqRet.Response.Body = new MemoryStream();
        await mw.InvokeAsync(ctxEqRet, store, Options.Create(eqRetOpts));
        ctxEqRet.Response.StatusCode.Should().Be(200);

        var eqRetFilter = new IdempotentEndpointFilter(store, eqRetOpts);
        var fCtxEqRet = new DefaultHttpContext { RequestServices = fSp };
        fCtxEqRet.SetEndpoint(eqRetEp); fCtxEqRet.Request.Method = "POST"; fCtxEqRet.Request.Path = "/ret-eq"; fCtxEqRet.Request.Headers["Idempotency-Key"] = "ret-eq-f"; fCtxEqRet.Response.Body = new MemoryStream();
        await eqRetFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fCtxEqRet), _ => ValueTask.FromResult<object?>(Results.Ok()));
        fCtxEqRet.Response.StatusCode.Should().Be(200);
    }

    [Fact]
    public async Task IdempotencyMiddlewareAndFilter_FallbackOutageOversizedAndPostExecutionFailures_HandleAllResiliencePaths()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions
        {
            AllowEmptyTenant = true,
            MaxResponseBodySizeBytes = 4,
            EnableSensitiveDataLogging = false,
            StoreResilience = new StoreResilienceOptions
            {
                Mode = StoreFailureMode.FallbackCache,
                EnableFallbackCache = true,
                StoreUnavailableRetryAfterSeconds = 7
            }
        };
        options.ResponseHeadersAllowlist.Add("X-Cached-Hdr");

        var mwLogger = new SpyCategoryLogger<IdempotencyMiddleware>();
        var filterLogger = new SpyCategoryLogger<IdempotentEndpointFilter>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ILogger<IdempotencyMiddleware>>(mwLogger);
        services.AddSingleton<ILogger<IdempotentEndpointFilter>>(filterLogger);
        services.Configure<JsonOptions>(jo => jo.SerializerOptions.TypeInfoResolverChain.Add(AspKillJsonContext.Default));
        await using var sp = services.BuildServiceProvider();

        // 1. Oversized response bypasses caching & logs warning (masked key vs sensitive key)
        var mwExecs = 0;
        var mw = new IdempotencyMiddleware(async ctx =>
        {
            mwExecs++;
            ctx.Response.StatusCode = 200;
            await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("12345")); // 5 > 4
        });
        var ovCtx = new DefaultHttpContext { RequestServices = sp };
        ovCtx.Request.Method = "POST";
        ovCtx.Request.Path = "/ov-mw";
        ovCtx.Request.Headers["Idempotency-Key"] = "oversized-secret-key";
        ovCtx.Response.Body = new MemoryStream();
        await mw.InvokeAsync(ovCtx, store, Options.Create(options));
        await mw.InvokeAsync(ovCtx, store, Options.Create(options));
        mwExecs.Should().Be(2);
        mwLogger.Warnings.Should().Contain(m => m.Contains("ov****ey", StringComparison.Ordinal));

        // Sensitive key logging
        var sensOpts = new IdempotencyOptions
        {
            AllowEmptyTenant = true,
            MaxResponseBodySizeBytes = 4,
            EnableSensitiveDataLogging = true
        };
        var sensCtx = new DefaultHttpContext { RequestServices = sp };
        sensCtx.Request.Method = "POST";
        sensCtx.Request.Path = "/ov-mw-sens";
        sensCtx.Request.Headers["Idempotency-Key"] = "raw-secret-key";
        sensCtx.Response.Body = new MemoryStream();
        await mw.InvokeAsync(sensCtx, store, Options.Create(sensOpts));
        mwLogger.Warnings.Should().Contain(m => m.Contains("raw-secret-key", StringComparison.Ordinal));

        // 2. EndpointFilter string exact == 4 bytes cached vs 5 bytes bypassed + DTO serialization with httpJsonOptions & ContentType
        var filter = new IdempotentEndpointFilter(store, options);
        var fTextExecs = 0;
        var fTextCtxExact = new DefaultHttpContext { RequestServices = sp };
        fTextCtxExact.Request.Method = "POST";
        fTextCtxExact.Request.Path = "/f-str-exact";
        fTextCtxExact.Request.Headers["Idempotency-Key"] = "f-str-4";
        fTextCtxExact.Response.Body = new MemoryStream();
        await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fTextCtxExact), _ => { fTextExecs++; return ValueTask.FromResult<object?>("1234"); });
        await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fTextCtxExact), _ => { fTextExecs++; return ValueTask.FromResult<object?>("1234"); });
        fTextExecs.Should().Be(1, "4-byte string equals MaxResponseBodySizeBytes and must be cached");
        filterLogger.Warnings.Should().BeEmpty();

        var fTextOverExecs = 0;
        var fTextCtxOver = new DefaultHttpContext { RequestServices = sp };
        fTextCtxOver.Request.Method = "POST";
        fTextCtxOver.Request.Path = "/f-str-over";
        fTextCtxOver.Request.Headers["Idempotency-Key"] = "f-str-5";
        fTextCtxOver.Response.Body = new MemoryStream();
        await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fTextCtxOver), _ => { fTextOverExecs++; return ValueTask.FromResult<object?>("12345"); });
        await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fTextCtxOver), _ => { fTextOverExecs++; return ValueTask.FromResult<object?>("12345"); });
        fTextOverExecs.Should().Be(2);
        filterLogger.Warnings.Should().Contain(m => m.Contains("f-****-5", StringComparison.Ordinal));

        // Plain DTO serialization sets ContentType when empty, preserves custom ContentType when set, and falls back to IdempotencyOptions.JsonTypeInfoResolvers
        var dtoOpts = new IdempotencyOptions { AllowEmptyTenant = true, MaxResponseBodySizeBytes = 1024 };
        dtoOpts.JsonTypeInfoResolvers.Add(AspFallbackOnlyJsonContext.Default);
        var dtoFilter = new IdempotentEndpointFilter(store, dtoOpts);
        var dtoCtx = new DefaultHttpContext { RequestServices = sp };
        dtoCtx.Request.Method = "POST";
        dtoCtx.Request.Path = "/f-dto-1";
        dtoCtx.Request.Headers["Idempotency-Key"] = "f-dto-k1";
        dtoCtx.Response.Body = new MemoryStream();
        var dtoRes = await dtoFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(dtoCtx), _ => ValueTask.FromResult<object?>(new AspKillDto("ok-1")));
        dtoRes.Should().BeSameAs(Results.Empty, "renderedIntoCapturedStream=true must return Results.Empty");
        dtoCtx.Response.ContentType.Should().Be("application/json; charset=utf-8");

        var dtoFbCtx = new DefaultHttpContext { RequestServices = sp };
        dtoFbCtx.Request.Method = "POST";
        dtoFbCtx.Request.Path = "/f-dto-fb";
        dtoFbCtx.Request.Headers["Idempotency-Key"] = "f-dto-fb-k1";
        dtoFbCtx.Response.Body = new MemoryStream();
        await dtoFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(dtoFbCtx), _ => ValueTask.FromResult<object?>(new AspFallbackOnlyDto("fb-1")));
        dtoFbCtx.Response.Body.Position = 0;
        (await new StreamReader(dtoFbCtx.Response.Body).ReadToEndAsync()).Should().Contain("fb-1");

        var dtoCustomCtCtx = new DefaultHttpContext { RequestServices = sp };
        dtoCustomCtCtx.Request.Method = "POST";
        dtoCustomCtCtx.Request.Path = "/f-dto-2";
        dtoCustomCtCtx.Request.Headers["Idempotency-Key"] = "f-dto-k2";
        dtoCustomCtCtx.Response.ContentType = "application/vnd.custom+json";
        dtoCustomCtCtx.Response.Body = new MemoryStream();
        await dtoFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(dtoCustomCtCtx), _ => ValueTask.FromResult<object?>(new AspKillDto("ok-2")));
        dtoCustomCtCtx.Response.ContentType.Should().Be("application/vnd.custom+json");

        // 3. Store Outage with FallbackCache: hit (with body & headers), hit (empty body), mismatch (409), miss (503 Retry-After)
        var outageStore = new OutageMockStore(new TimeoutException("store down"));
        var fbCache = new MemoryFallbackCache();
        var fpHasher = new IdempotencyFingerprintHasher();
        var scopeMw = "/fb-outage";
        var expectedFp = fpHasher.GenerateFingerprint("POST", scopeMw, Guid.Empty.ToString(), null, ReadOnlySpan<byte>.Empty);

        fbCache.Set(IdempotencyEngine.BuildCompositeCacheKey(Guid.Empty, scopeMw, "fb-hit"),
            new FallbackCacheEntry(
                expectedFp, 201,
                new Dictionary<string, string[]> { ["X-Cached-Hdr"] = ["v1"], ["Set-Cookie"] = ["secret"] },
                Encoding.UTF8.GetBytes("replayed"),
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5)),
            TimeSpan.FromMinutes(5));

        fbCache.Set(IdempotencyEngine.BuildCompositeCacheKey(Guid.Empty, scopeMw, "fb-empty"),
            new FallbackCacheEntry(expectedFp, 204, new Dictionary<string, string[]>(), Array.Empty<byte>(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5)),
            TimeSpan.FromMinutes(5));

        fbCache.Set(IdempotencyEngine.BuildCompositeCacheKey(Guid.Empty, scopeMw, "fb-mismatch"),
            new FallbackCacheEntry("other-fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5)),
            TimeSpan.FromMinutes(5));

        // 3a. Middleware FallbackCache hits, mismatch, miss (503) via engine without inner fallbackCache so Middleware catch handles fallback!
        var noFbInnerEngine = new IdempotencyEngine(
            outageStore,
            new DefaultIdempotencyPolicy(options),
            SystemTextJsonIdempotencySerializer.Create(options),
            new AsyncLocalIdempotencyContextAccessor(),
            NullLogger<IdempotencyEngine>.Instance,
            fallbackCache: null,
            options: options);
        var mwNoDelegate = new IdempotencyMiddleware(_ => Task.CompletedTask);
        var cHit = new DefaultHttpContext { RequestServices = sp };
        cHit.Request.Method = "POST"; cHit.Request.Path = scopeMw; cHit.Request.Headers["Idempotency-Key"] = "fb-hit"; cHit.Response.Body = new MemoryStream();
        await mwNoDelegate.InvokeAsync(cHit, outageStore, Options.Create(options), engine: noFbInnerEngine, fallbackCache: fbCache);
        cHit.Response.StatusCode.Should().Be(201);
        cHit.Response.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");
        cHit.Response.Headers["X-Cached-Hdr"].ToString().Should().Be("v1");
        cHit.Response.Headers.ContainsKey("Set-Cookie").Should().BeFalse();
        cHit.Response.Body.Position = 0;
        (await new StreamReader(cHit.Response.Body).ReadToEndAsync()).Should().Be("replayed");

        var cEmpty = new DefaultHttpContext { RequestServices = sp };
        cEmpty.Request.Method = "POST"; cEmpty.Request.Path = scopeMw; cEmpty.Request.Headers["Idempotency-Key"] = "fb-empty"; cEmpty.Response.Body = new MemoryStream();
        await mwNoDelegate.InvokeAsync(cEmpty, outageStore, Options.Create(options), engine: noFbInnerEngine, fallbackCache: fbCache);
        cEmpty.Response.StatusCode.Should().Be(204);
        cEmpty.Response.Body.Length.Should().Be(0);

        var cMis = new DefaultHttpContext { RequestServices = sp };
        cMis.Request.Method = "POST"; cMis.Request.Path = scopeMw; cMis.Request.Headers["Idempotency-Key"] = "fb-mismatch"; cMis.Response.Body = new MemoryStream();
        long aspFpMismatchCount = 0;
        using (var ml = new MeterListener())
        {
            ml.InstrumentPublished = (inst, l) => { if (inst.Name == "idempotency.fingerprint_mismatch") l.EnableMeasurementEvents(inst); };
            ml.SetMeasurementEventCallback<long>((_, v, tags, _) =>
            {
                foreach (var t in tags)
                {
                    if (t.Key == "scope" && string.Equals(t.Value?.ToString(), scopeMw, StringComparison.Ordinal))
                    {
                        Interlocked.Add(ref aspFpMismatchCount, v);
                    }
                }
            });
            ml.Start();
            await mwNoDelegate.InvokeAsync(cMis, outageStore, Options.Create(options), engine: noFbInnerEngine, fallbackCache: fbCache);
        }
        aspFpMismatchCount.Should().Be(1);
        cMis.Response.StatusCode.Should().Be(409);
        cMis.Response.ContentType.Should().Be("application/problem+json");
        cMis.Response.Body.Position = 0;
        (await new StreamReader(cMis.Response.Body).ReadToEndAsync()).Should().Contain("Idempotency Key Conflict").And.Contain("rfc9110#section-15.5.10").And.Contain("different payload parameters");

        var cMiss = new DefaultHttpContext { RequestServices = sp };
        cMiss.Request.Method = "POST"; cMiss.Request.Path = scopeMw; cMiss.Request.Headers["Idempotency-Key"] = "fb-miss"; cMiss.Response.Body = new MemoryStream();
        await mwNoDelegate.InvokeAsync(cMiss, outageStore, Options.Create(options), engine: noFbInnerEngine, fallbackCache: fbCache);
        cMiss.Response.StatusCode.Should().Be(503);
        int.Parse(cMiss.Response.Headers.RetryAfter.ToString(), System.Globalization.CultureInfo.InvariantCulture).Should().BeInRange(7, 9);
        cMiss.Response.Body.Position = 0;
        (await new StreamReader(cMiss.Response.Body).ReadToEndAsync()).Should().Contain("Idempotency Store Unavailable").And.Contain("rfc9110#section-15.6.4").And.Contain("temporarily unable");

        // 3b. Filter FallbackCache hits, mismatch, miss (and DI IFallbackCache fallback + ctor wins over DI!)
        var emptyDiCache = new MemoryFallbackCache();
        var diAndCtorServices = new ServiceCollection();
        diAndCtorServices.AddLogging();
        diAndCtorServices.AddSingleton<IFallbackCache>(emptyDiCache);
        await using var diAndCtorSp = diAndCtorServices.BuildServiceProvider();

        var fbFilter = new IdempotentEndpointFilter(outageStore, options, engine: noFbInnerEngine, fallbackCache: fbCache);
        var fcHit = new DefaultHttpContext { RequestServices = diAndCtorSp };
        fcHit.Request.Method = "POST"; fcHit.Request.Path = scopeMw; fcHit.Request.Headers["Idempotency-Key"] = "fb-hit"; fcHit.Response.Body = new MemoryStream();
        await fbFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fcHit), _ => ValueTask.FromResult<object?>(Results.Ok()));
        fcHit.Response.StatusCode.Should().Be(201, "explicit ctor fallbackCache must win over empty DI IFallbackCache");
        fcHit.Response.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");
        fcHit.Response.Headers["X-Cached-Hdr"].ToString().Should().Be("v1");
        fcHit.Response.Headers.ContainsKey("Set-Cookie").Should().BeFalse();
        fcHit.Response.Body.Position = 0;
        (await new StreamReader(fcHit.Response.Body).ReadToEndAsync()).Should().Be("replayed");

        // Verify DI IFallbackCache lookup when Filter ctor fallbackCache == null
        var diFbServices = new ServiceCollection();
        diFbServices.AddLogging();
        diFbServices.AddSingleton<IFallbackCache>(fbCache);
        await using var diFbSp = diFbServices.BuildServiceProvider();
        var fbFilterViaDi = new IdempotentEndpointFilter(outageStore, options, engine: noFbInnerEngine, fallbackCache: null);
        var fcDiHit = new DefaultHttpContext { RequestServices = diFbSp };
        fcDiHit.Request.Method = "POST"; fcDiHit.Request.Path = scopeMw; fcDiHit.Request.Headers["Idempotency-Key"] = "fb-hit"; fcDiHit.Response.Body = new MemoryStream();
        await fbFilterViaDi.InvokeAsync(new DefaultEndpointFilterInvocationContext(fcDiHit), _ => ValueTask.FromResult<object?>(Results.Ok()));
        fcDiHit.Response.StatusCode.Should().Be(201);

        var fcEmpty = new DefaultHttpContext { RequestServices = sp };
        fcEmpty.Request.Method = "POST"; fcEmpty.Request.Path = scopeMw; fcEmpty.Request.Headers["Idempotency-Key"] = "fb-empty"; fcEmpty.Response.Body = new MemoryStream();
        await fbFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fcEmpty), _ => ValueTask.FromResult<object?>(Results.Ok()));
        fcEmpty.Response.StatusCode.Should().Be(204);

        var fcMis = new DefaultHttpContext { RequestServices = sp };
        fcMis.Request.Method = "POST"; fcMis.Request.Path = scopeMw; fcMis.Request.Headers["Idempotency-Key"] = "fb-mismatch"; fcMis.Response.Body = new MemoryStream();
        long filterFpMismatchCount = 0;
        using (var ml = new MeterListener())
        {
            ml.InstrumentPublished = (inst, l) => { if (inst.Name == "idempotency.fingerprint_mismatch") l.EnableMeasurementEvents(inst); };
            ml.SetMeasurementEventCallback<long>((_, v, tags, _) =>
            {
                foreach (var t in tags)
                {
                    if (t.Key == "scope" && string.Equals(t.Value?.ToString(), scopeMw, StringComparison.Ordinal))
                    {
                        Interlocked.Add(ref filterFpMismatchCount, v);
                    }
                }
            });
            ml.Start();
            var fcMisRes = await fbFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fcMis), _ => ValueTask.FromResult<object?>(Results.Ok()));
            if (fcMisRes is IResult fcMisIRes) await fcMisIRes.ExecuteAsync(fcMis);
        }
        filterFpMismatchCount.Should().Be(1);
        fcMis.Response.StatusCode.Should().Be(409);
        fcMis.Response.Body.Position = 0;
        (await new StreamReader(fcMis.Response.Body).ReadToEndAsync()).Should().Contain("Idempotency Key Conflict").And.Contain("different payload parameters");

        var fcMiss = new DefaultHttpContext { RequestServices = sp };
        fcMiss.Request.Method = "POST"; fcMiss.Request.Path = scopeMw; fcMiss.Request.Headers["Idempotency-Key"] = "fb-miss"; fcMiss.Response.Body = new MemoryStream();
        var fcMissRes = await fbFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fcMiss), _ => ValueTask.FromResult<object?>(Results.Ok()));
        if (fcMissRes is IResult fcMissIRes) await fcMissIRes.ExecuteAsync(fcMiss);
        fcMiss.Response.StatusCode.Should().Be(503);

        // 4. Post-execution MarkCompleted failure -> Critical log + rethrow (delegateCompleted == true), and ConnectionResetException swallowed on flush!
        var failMarkStore = new FailOnMarkCompletedStore(new InvalidOperationException("commit failed"));
        var mwCrit = new IdempotencyMiddleware(ctx => { ctx.Response.StatusCode = 200; return Task.CompletedTask; });
        var critCtx = new DefaultHttpContext { RequestServices = sp };
        critCtx.Request.Method = "POST"; critCtx.Request.Path = "/crit"; critCtx.Request.Headers["Idempotency-Key"] = "crit-secret-key"; critCtx.Response.Body = new MemoryStream();
        await ((Func<Task>)(() => mwCrit.InvokeAsync(critCtx, failMarkStore, Options.Create(options)))).Should().ThrowAsync<InvalidOperationException>();
        mwLogger.Criticals.Should().Contain(m => m.Contains("cr****ey", StringComparison.Ordinal));

        var filterCrit = new IdempotentEndpointFilter(failMarkStore, options);
        var fCritCtx = new DefaultHttpContext { RequestServices = sp };
        fCritCtx.Request.Method = "POST"; fCritCtx.Request.Path = "/fcrit"; fCritCtx.Request.Headers["Idempotency-Key"] = "fcrit-secret-key"; fCritCtx.Response.Body = new MemoryStream();
        await ((Func<Task>)(() => filterCrit.InvokeAsync(new DefaultEndpointFilterInvocationContext(fCritCtx), _ => ValueTask.FromResult<object?>(Results.Ok())).AsTask()))
            .Should().ThrowAsync<InvalidOperationException>();
        filterLogger.Criticals.Should().Contain(m => m.Contains("fc****ey", StringComparison.Ordinal));

        // Client socket drop (ConnectionResetException) on flush -> swallowed safely for both Middleware and Filter (DTO causes capturedStream write)
        var connResetMw = new IdempotencyMiddleware(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.Body.WriteAsync(new byte[] { 1, 2 });
        });
        var resetCtx = new DefaultHttpContext { RequestServices = sp };
        resetCtx.Request.Method = "POST"; resetCtx.Request.Path = "/reset-mw"; resetCtx.Request.Headers["Idempotency-Key"] = "reset-mw-k";
        resetCtx.Response.Body = new ConnectionResetOnWriteStream();
        await connResetMw.InvokeAsync(resetCtx, store, Options.Create(dtoOpts));

        var connResetFilter = new IdempotentEndpointFilter(store, dtoOpts);
        var fResetCtx = new DefaultHttpContext { RequestServices = sp };
        fResetCtx.Request.Method = "POST"; fResetCtx.Request.Path = "/reset-f"; fResetCtx.Request.Headers["Idempotency-Key"] = "reset-f-k";
        fResetCtx.Response.Body = new ConnectionResetOnWriteStream();
        await connResetFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(fResetCtx), _ => ValueTask.FromResult<object?>(new AspKillDto("reset")));

        // Delegate throw after entered with TimeoutException -> must NOT enter 503 outage catch or log Critical!
        mwLogger.Criticals.Clear();
        filterLogger.Criticals.Clear();
        var mwDelegateThrowsTimeout = new IdempotencyMiddleware(_ => throw new TimeoutException("downstream timeout"));
        var dtCtx = new DefaultHttpContext { RequestServices = sp };
        dtCtx.Request.Method = "POST"; dtCtx.Request.Path = "/dt-mw"; dtCtx.Request.Headers["Idempotency-Key"] = "dt-mw-k"; dtCtx.Response.Body = new MemoryStream();
        await ((Func<Task>)(() => mwDelegateThrowsTimeout.InvokeAsync(dtCtx, store, Options.Create(options)))).Should().ThrowAsync<TimeoutException>();

        var dtFilter = new IdempotentEndpointFilter(store, options);
        var dtFCtx = new DefaultHttpContext { RequestServices = sp };
        dtFCtx.Request.Method = "POST"; dtFCtx.Request.Path = "/dt-f"; dtFCtx.Request.Headers["Idempotency-Key"] = "dt-f-k"; dtFCtx.Response.Body = new MemoryStream();
        await ((Func<Task>)(() => dtFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(dtFCtx), _ => ValueTask.FromException<object?>(new TimeoutException("downstream timeout"))).AsTask()))
            .Should().ThrowAsync<TimeoutException>();
        mwLogger.Criticals.Should().BeEmpty();
        filterLogger.Criticals.Should().BeEmpty();

        // EnableSensitiveDataLogging = true logs raw key on post-execution Critical failure in both Middleware & Filter
        var sensCritOpts = new IdempotencyOptions { AllowEmptyTenant = true, EnableSensitiveDataLogging = true };
        var sensCritCtx = new DefaultHttpContext { RequestServices = sp };
        sensCritCtx.Request.Method = "POST"; sensCritCtx.Request.Path = "/sens-crit"; sensCritCtx.Request.Headers["Idempotency-Key"] = "raw-crit-key-99"; sensCritCtx.Response.Body = new MemoryStream();
        await ((Func<Task>)(() => mwCrit.InvokeAsync(sensCritCtx, failMarkStore, Options.Create(sensCritOpts)))).Should().ThrowAsync<InvalidOperationException>();
        mwLogger.Criticals.Should().Contain(m => m.Contains("raw-crit-key-99", StringComparison.Ordinal));

        var filterSensCrit = new IdempotentEndpointFilter(failMarkStore, sensCritOpts);
        var fSensCritCtx = new DefaultHttpContext { RequestServices = sp };
        fSensCritCtx.Request.Method = "POST"; fSensCritCtx.Request.Path = "/f-sens-crit"; fSensCritCtx.Request.Headers["Idempotency-Key"] = "raw-fcrit-key-99"; fSensCritCtx.Response.Body = new MemoryStream();
        await ((Func<Task>)(() => filterSensCrit.InvokeAsync(new DefaultEndpointFilterInvocationContext(fSensCritCtx), _ => ValueTask.FromResult<object?>(Results.Ok())).AsTask()))
            .Should().ThrowAsync<InvalidOperationException>();
        filterLogger.Criticals.Should().Contain(m => m.Contains("raw-fcrit-key-99", StringComparison.Ordinal));

        // LeaseExpiredException on MarkCompleted -> NOT logged as Critical!
        mwLogger.Criticals.Clear();
        filterLogger.Criticals.Clear();
        var leaseLostStore = new FailOnMarkCompletedStore(new IdempotencyLeaseExpiredException("lease-lost"));
        var leaseCtx = new DefaultHttpContext { RequestServices = sp };
        leaseCtx.Request.Method = "POST"; leaseCtx.Request.Path = "/lease-mw"; leaseCtx.Request.Headers["Idempotency-Key"] = "lease-mw-k"; leaseCtx.Response.Body = new MemoryStream();
        await ((Func<Task>)(() => mwCrit.InvokeAsync(leaseCtx, leaseLostStore, Options.Create(options)))).Should().ThrowAsync<IdempotencyLeaseExpiredException>();
        mwLogger.Criticals.Should().BeEmpty();

        var filterLeaseLost = new IdempotentEndpointFilter(leaseLostStore, options);
        var fLeaseCtx = new DefaultHttpContext { RequestServices = sp };
        fLeaseCtx.Request.Method = "POST"; fLeaseCtx.Request.Path = "/lease-f"; fLeaseCtx.Request.Headers["Idempotency-Key"] = "lease-f-k"; fLeaseCtx.Response.Body = new MemoryStream();
        await ((Func<Task>)(() => filterLeaseLost.InvokeAsync(new DefaultEndpointFilterInvocationContext(fLeaseCtx), _ => ValueTask.FromResult<object?>(Results.Ok())).AsTask()))
            .Should().ThrowAsync<IdempotencyLeaseExpiredException>();
        filterLogger.Criticals.Should().BeEmpty();
    }

    [Fact]
    public async Task MiddlewareAndFilter_DisabledFallbackDiAndSerialization_KillSurvivingMutants()
    {
        var optsEnabledFalse = new IdempotencyOptions { Enabled = false, RequireIdempotencyKey = true, AllowEmptyTenant = true };
        var mwDisabled = new IdempotencyMiddleware(ctx => { ctx.Response.StatusCode = 200; return Task.CompletedTask; });
        var ctxDisabled = new DefaultHttpContext();
        ctxDisabled.Request.Method = "POST";
        ctxDisabled.Request.Path = "/disabled-no-key";
        await mwDisabled.InvokeAsync(ctxDisabled, new InMemoryIdempotencyStore(), Options.Create(optsEnabledFalse));
        ctxDisabled.Response.StatusCode.Should().Be(200);

        // [Idempotent(Required = false)] with no header short-circuits to _next (kills Middleware L126 return;)
        var reqFalseEndpoint = new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(new IdempotentAttribute { Required = false }), "req-false");
        var ctxReqFalse = new DefaultHttpContext();
        ctxReqFalse.SetEndpoint(reqFalseEndpoint);
        ctxReqFalse.Request.Method = "POST";
        ctxReqFalse.Request.Path = "/optional-key";
        await mwDisabled.InvokeAsync(ctxReqFalse, new InMemoryIdempotencyStore(), Options.Create(new IdempotencyOptions { AllowEmptyTenant = true }));
        ctxReqFalse.Response.StatusCode.Should().Be(200);

        // Control-character header throws plain ArgumentException (not ArgumentOutOfRangeException -> kills L133 & L145)
        var basicOpts = new IdempotencyOptions { AllowEmptyTenant = true };
        var ctxCtrlMw = new DefaultHttpContext();
        ctxCtrlMw.Request.Method = "POST";
        ctxCtrlMw.Request.Path = "/ctrl-mw";
        ctxCtrlMw.Request.Headers["Idempotency-Key"] = "bad\u0007key";
        ctxCtrlMw.Response.Body = new MemoryStream();
        await mwDisabled.InvokeAsync(ctxCtrlMw, new InMemoryIdempotencyStore(), Options.Create(basicOpts));
        ctxCtrlMw.Response.StatusCode.Should().Be(400);
        ctxCtrlMw.Response.Body.Position = 0;
        (await new StreamReader(ctxCtrlMw.Response.Body).ReadToEndAsync()).Should().Contain("Invalid Idempotency Key");

        var problemServices = new ServiceCollection();
        problemServices.AddLogging();
        await using var problemSp = problemServices.BuildServiceProvider();

        var ctrlFilter = new IdempotentEndpointFilter(new InMemoryIdempotencyStore(), basicOpts);
        var ctxCtrlF = new DefaultHttpContext { RequestServices = problemSp };
        ctxCtrlF.Request.Method = "POST";
        ctxCtrlF.Request.Path = "/ctrl-f";
        ctxCtrlF.Request.Headers["Idempotency-Key"] = "bad\u0007key";
        ctxCtrlF.Response.Body = new MemoryStream();
        var ctrlFRes = await ctrlFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(ctxCtrlF), _ => ValueTask.FromResult<object?>(Results.Ok()));
        ctrlFRes.Should().BeAssignableTo<IResult>();
        await ((IResult)ctrlFRes!).ExecuteAsync(ctxCtrlF);
        ctxCtrlF.Response.StatusCode.Should().Be(400);
        ctxCtrlF.Response.Body.Position = 0;
        (await new StreamReader(ctxCtrlF.Response.Body).ReadToEndAsync()).Should().Contain("Invalid Idempotency Key");

        // RoutePattern with leading '/' preserves single slash (kills Middleware L171)
        var capturedScopes = new List<string>();
        var capGen = new CapturingFingerprintGenerator(capturedScopes);
        var routeEp = new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/orders/{id}"), 0, EndpointMetadataCollection.Empty, "orders");
        var ctxRoute = new DefaultHttpContext();
        ctxRoute.SetEndpoint(routeEp);
        ctxRoute.Request.Method = "POST";
        ctxRoute.Request.Path = "/orders/42";
        ctxRoute.Request.Headers["Idempotency-Key"] = "route-slash-1";
        await mwDisabled.InvokeAsync(ctxRoute, new InMemoryIdempotencyStore(), Options.Create(basicOpts), fingerprintGenerator: capGen);
        capturedScopes.Should().Equal("/orders/{id}");

        // Streaming 413 checks exact RFC type and title (kills Middleware L218, L219)
        var smallReqOpts = new IdempotencyOptions { AllowEmptyTenant = true, MaxRequestBodySizeBytes = 3 };
        var ctxStream413 = new DefaultHttpContext();
        ctxStream413.Request.Method = "POST";
        ctxStream413.Request.Path = "/stream-413";
        ctxStream413.Request.Headers["Idempotency-Key"] = "s413-1";
        ctxStream413.Request.Body = new ReadableNonSeekableStream([1, 2, 3, 4, 5]);
        ctxStream413.Response.Body = new MemoryStream();
        await mwDisabled.InvokeAsync(ctxStream413, new InMemoryIdempotencyStore(), Options.Create(smallReqOpts));
        ctxStream413.Response.StatusCode.Should().Be(413);
        ctxStream413.Response.Body.Position = 0;
        using (var doc413 = JsonDocument.Parse(ctxStream413.Response.Body))
        {
            doc413.RootElement.GetProperty("type").GetString().Should().Be("https://tools.ietf.org/html/rfc9110#section-15.5.14");
            doc413.RootElement.GetProperty("title").GetString().Should().Be("Payload Too Large");
        }

        // Request.EnableBuffering wraps non-seekable streams so Body resets cleanly to position 0
        var origNonSeekMw = new ReadableNonSeekableStream([1, 2]);
        var ctxRestoreMw = new DefaultHttpContext();
        ctxRestoreMw.Request.Method = "POST";
        ctxRestoreMw.Request.Path = "/restore-mw";
        ctxRestoreMw.Request.Headers["Idempotency-Key"] = "restore-mw-1";
        ctxRestoreMw.Request.Body = origNonSeekMw;
        ctxRestoreMw.Response.Body = new MemoryStream();
        await mwDisabled.InvokeAsync(ctxRestoreMw, new InMemoryIdempotencyStore(), Options.Create(new IdempotencyOptions { AllowEmptyTenant = true, MaxRequestBodySizeBytes = 10 }));
        ctxRestoreMw.Request.Body.Position.Should().Be(0);

        var origNonSeekF = new ReadableNonSeekableStream([1, 2]);
        var ctxRestoreF = new DefaultHttpContext { RequestServices = problemSp };
        ctxRestoreF.Request.Method = "POST";
        ctxRestoreF.Request.Path = "/restore-f";
        ctxRestoreF.Request.Headers["Idempotency-Key"] = "restore-f-1";
        ctxRestoreF.Request.Body = origNonSeekF;
        ctxRestoreF.Response.Body = new MemoryStream();
        var restoreFilter = new IdempotentEndpointFilter(new InMemoryIdempotencyStore(), new IdempotencyOptions { AllowEmptyTenant = true, MaxRequestBodySizeBytes = 10 });
        await restoreFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(ctxRestoreF), _ => ValueTask.FromResult<object?>(Results.Ok()));
        ctxRestoreF.Request.Body.Position.Should().Be(0);

        // Middleware engineLogger (L274), explicit engine param (L275), DI IdempotencyEngine (L276), explicit contextAccessor (L281)
        var engineLoggerSpy = new SpyCategoryLogger<IdempotencyEngine>();
        var loggerOnlyServices = new ServiceCollection();
        loggerOnlyServices.AddSingleton<ILogger<IdempotencyEngine>>(engineLoggerSpy);
        await using var loggerOnlySp = loggerOnlyServices.BuildServiceProvider();
        var failOpenOpts = new IdempotencyOptions { AllowEmptyTenant = true, StoreResilience = new StoreResilienceOptions { Mode = StoreFailureMode.FailOpenWithAudit, EnableFallbackCache = false } };
        var ctxEngLog = new DefaultHttpContext { RequestServices = loggerOnlySp };
        ctxEngLog.Request.Method = "POST";
        ctxEngLog.Request.Path = "/eng-log";
        ctxEngLog.Request.Headers["Idempotency-Key"] = "eng-log-1";
        await mwDisabled.InvokeAsync(ctxEngLog, new OutageMockStore(new TimeoutException("down")), Options.Create(failOpenOpts));
        engineLoggerSpy.Warnings.Should().NotBeEmpty("Middleware must pass DI ILogger<IdempotencyEngine> to fallback engine (L274)");

        var diEngineStore = new SpyCountingStore(new InMemoryIdempotencyStore());
        var paramEngineStore = new SpyCountingStore(new InMemoryIdempotencyStore());
        var unusedStore = new SpyCountingStore(new InMemoryIdempotencyStore());
        var diEngine = new IdempotencyEngine(diEngineStore, new DefaultIdempotencyPolicy(basicOpts), SystemTextJsonIdempotencySerializer.Create(basicOpts), new AsyncLocalIdempotencyContextAccessor(), NullLogger<IdempotencyEngine>.Instance, null, basicOpts);
        var paramEngine = new IdempotencyEngine(paramEngineStore, new DefaultIdempotencyPolicy(basicOpts), SystemTextJsonIdempotencySerializer.Create(basicOpts), new AsyncLocalIdempotencyContextAccessor(), NullLogger<IdempotencyEngine>.Instance, null, basicOpts);
        var engDiServices = new ServiceCollection();
        engDiServices.AddSingleton(diEngine);
        await using var engDiSp = engDiServices.BuildServiceProvider();

        // Explicit engine parameter must beat DI IdempotencyEngine (kills L275)
        var ctxParamEng = new DefaultHttpContext { RequestServices = engDiSp };
        ctxParamEng.Request.Method = "POST";
        ctxParamEng.Request.Path = "/param-eng";
        ctxParamEng.Request.Headers["Idempotency-Key"] = "pe-1";
        await mwDisabled.InvokeAsync(ctxParamEng, unusedStore, Options.Create(basicOpts), engine: paramEngine);
        paramEngineStore.TryAcquireCalls.Should().Be(1);
        diEngineStore.TryAcquireCalls.Should().Be(0);

        // DI IdempotencyEngine must beat creating new engine from store param (kills L276)
        var ctxDiEng = new DefaultHttpContext { RequestServices = engDiSp };
        ctxDiEng.Request.Method = "POST";
        ctxDiEng.Request.Path = "/di-eng";
        ctxDiEng.Request.Headers["Idempotency-Key"] = "de-1";
        await mwDisabled.InvokeAsync(ctxDiEng, unusedStore, Options.Create(basicOpts), engine: null);
        diEngineStore.TryAcquireCalls.Should().Be(1);
        unusedStore.TryAcquireCalls.Should().Be(0);

        // Explicit contextAccessor param must receive active IdempotencyContext inside _next (kills L281)
        var spyAccessor = new SpyContextAccessor();
        IdempotencyContext? seenInNext = null;
        var mwAcc = new IdempotencyMiddleware(_ => { seenInNext = spyAccessor.IdempotencyContext; return Task.CompletedTask; });
        var ctxAcc = new DefaultHttpContext();
        ctxAcc.Request.Method = "POST";
        ctxAcc.Request.Path = "/acc-param";
        ctxAcc.Request.Headers["Idempotency-Key"] = "acc-1";
        await mwAcc.InvokeAsync(ctxAcc, new InMemoryIdempotencyStore(), Options.Create(basicOpts), contextAccessor: spyAccessor);
        seenInNext.Should().NotBeNull();

        // EndpointFilter HttpJsonOptions TypeInfoResolver priority over _fallbackSerializer (kills L318, L319, L323)
        var snakeServices = new ServiceCollection();
        snakeServices.Configure<JsonOptions>(o => o.SerializerOptions.TypeInfoResolver = AspSnakeJsonContext.Default);
        await using var snakeSp = snakeServices.BuildServiceProvider();
        var passthroughOpts = new IdempotencyOptions { AllowEmptyTenant = true };
        passthroughOpts.JsonTypeInfoResolvers.Add(AspKillJsonContext.Default);
        var dtoFilter = new IdempotentEndpointFilter(new InMemoryIdempotencyStore(), passthroughOpts);
        var ctxSnake = new DefaultHttpContext { RequestServices = snakeSp };
        ctxSnake.Request.Method = "POST";
        ctxSnake.Request.Path = "/snake-dto";
        ctxSnake.Request.Headers["Idempotency-Key"] = "snake-1";
        ctxSnake.Response.Body = new MemoryStream();
        await dtoFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(ctxSnake), _ => ValueTask.FromResult<object?>(new AspKillDto("Alice")));
        ctxSnake.Response.Body.Position = 0;
        (await new StreamReader(ctxSnake.Response.Body).ReadToEndAsync()).Should().Be("{\"name\":\"Alice\"}");

        // When HttpJsonOptions TypeInfoResolver is null, Filter falls back to _fallbackSerializer (kills L323)
        var nullResolverServices = new ServiceCollection();
        nullResolverServices.Configure<JsonOptions>(o => o.SerializerOptions.TypeInfoResolver = null);
        await using var nullResSp = nullResolverServices.BuildServiceProvider();
        var ctxNullRes = new DefaultHttpContext { RequestServices = nullResSp };
        ctxNullRes.Request.Method = "POST";
        ctxNullRes.Request.Path = "/null-res-dto";
        ctxNullRes.Request.Headers["Idempotency-Key"] = "null-res-1";
        ctxNullRes.Response.Body = new MemoryStream();
        await dtoFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(ctxNullRes), _ => ValueTask.FromResult<object?>(new AspKillDto("Bob")));
        ctxNullRes.Response.Body.Position = 0;
        (await new StreamReader(ctxNullRes.Response.Body).ReadToEndAsync()).Should().Be("{\"Name\":\"Bob\"}");

        // EndpointFilter EnableSensitiveDataLogging = true logs raw key on oversized response warning (kills Filter L354)
        var warnSpyLogger = new SpyCategoryLogger<IdempotentEndpointFilter>();
        var warnServices = new ServiceCollection();
        warnServices.AddSingleton<ILogger<IdempotentEndpointFilter>>(warnSpyLogger);
        await using var warnSp = warnServices.BuildServiceProvider();
        var sensWarnOpts = new IdempotencyOptions { AllowEmptyTenant = true, EnableSensitiveDataLogging = true, MaxResponseBodySizeBytes = 3 };
        var warnFilter = new IdempotentEndpointFilter(new InMemoryIdempotencyStore(), sensWarnOpts);
        var ctxWarn = new DefaultHttpContext { RequestServices = warnSp };
        ctxWarn.Request.Method = "POST";
        ctxWarn.Request.Path = "/warn-sens";
        ctxWarn.Request.Headers["Idempotency-Key"] = "filter-raw-oversize-99";
        ctxWarn.Response.Body = new MemoryStream();
        await warnFilter.InvokeAsync(new DefaultEndpointFilterInvocationContext(ctxWarn), _ => ValueTask.FromResult<object?>("too-large-payload"));
        warnSpyLogger.Warnings.Should().Contain(w => w.Contains("filter-raw-oversize-99", StringComparison.Ordinal));
    }

    public sealed record AspKillDto(string Name);
    public sealed record AspFallbackOnlyDto(string Tag);

    [JsonSerializable(typeof(AspKillDto))]
    internal sealed partial class AspKillJsonContext : JsonSerializerContext;

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
    [JsonSerializable(typeof(AspKillDto))]
    internal sealed partial class AspSnakeJsonContext : JsonSerializerContext;

    [JsonSerializable(typeof(AspFallbackOnlyDto))]
    internal sealed partial class AspFallbackOnlyJsonContext : JsonSerializerContext;

    private sealed class CapturingFingerprintGenerator(List<string> scopes) : IIdempotencyFingerprintGenerator
    {
        public List<string?> Subjects { get; } = [];
        public string GenerateFingerprint(string operationName, string scope, string tenantId, string? authenticatedSubject, ReadOnlySpan<byte> payload)
        {
            scopes.Add(scope);
            Subjects.Add(authenticatedSubject);
            return $"{operationName}|{scope}|{tenantId}|{authenticatedSubject}|{payload.Length}";
        }
    }

    private sealed class ReadableNonSeekableStream(byte[] data) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(count, data.Length - _pos);
            if (n <= 0) return 0;
            Array.Copy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class SpyCategoryLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];
        public List<string> Criticals { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel is LogLevel.Warning or LogLevel.Critical;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var msg = formatter(state, exception);
            if (logLevel == LogLevel.Warning) Warnings.Add(msg);
            else if (logLevel == LogLevel.Critical) Criticals.Add(msg);
        }
    }

    private sealed class OutageMockStore(Exception toThrow) : IIdempotencyStore
    {
        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            Task.FromException<IdempotencyClaimResult>(toThrow);
        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            Task.FromException<bool>(toThrow);
        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) =>
            Task.FromException<bool>(toThrow);
        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
            Task.FromException<int>(toThrow);
    }

    private sealed class FailOnMarkCompletedStore(Exception markEx) : IIdempotencyStore
    {
        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null));
        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            Task.FromException<bool>(markEx);
        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }

    private sealed class ConnectionResetException() : IOException("Client disconnected");

    private sealed class ConnectionResetOnWriteStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new ConnectionResetException();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw new ConnectionResetException();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromException(new ConnectionResetException());
    }

    private sealed class TrackingFlushMemoryStream : MemoryStream
    {
        public int SyncFlushCount { get; private set; }
        public int AsyncFlushCount { get; private set; }
        public override void Flush() { SyncFlushCount++; base.Flush(); }
        public override Task FlushAsync(CancellationToken cancellationToken) { AsyncFlushCount++; return base.FlushAsync(cancellationToken); }
    }

    private sealed class NonSeekableStream : Stream
    {
        private readonly MemoryStream _inner = new();
        public byte[] ToArray() => _inner.ToArray();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
    }

    private sealed class SpyContextAccessor : IIdempotencyContextAccessor
    {
        public IdempotencyContext? IdempotencyContext { get; set; }
    }

    private sealed class SpyFingerprintGenerator : IIdempotencyFingerprintGenerator
    {
        public int CallCount { get; private set; }
        public string GenerateFingerprint(string operationName, string scope, string tenantId, string? authenticatedSubject, ReadOnlySpan<byte> payload)
        {
            CallCount++;
            return $"spy-fp-{CallCount}";
        }
    }

    private sealed class SpyCountingStore(IIdempotencyStore inner) : IIdempotencyStore
    {
        public int TryAcquireCalls { get; private set; }
        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            TryAcquireCalls++;
            return inner.TryAcquireAsync(tenantId, scope, key, fingerprint, leaseDuration, retentionDuration, cancellationToken);
        }
        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, System.Collections.Generic.IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            inner.MarkCompletedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, statusCode, headers, responseBody, retentionDuration, cancellationToken);
        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) =>
            inner.MarkFailedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, cancellationToken);
        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
            inner.CleanupExpiredRecordsAsync(utcNow, batchSize, cancellationToken);
    }
}
