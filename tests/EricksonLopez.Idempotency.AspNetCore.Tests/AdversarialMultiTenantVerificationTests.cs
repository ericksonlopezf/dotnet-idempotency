// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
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

public sealed class AdversarialMultiTenantVerificationTests
{
    [Fact]
    public async Task Middleware_WhenAllowEmptyTenantFalse_TenantViaItems_SucceedsWithoutFalse401()
    {
        var store = new InMemoryIdempotencyStore();
        var options = Options.Create(new IdempotencyOptions { AllowEmptyTenant = false });
        var expectedTenant = Guid.NewGuid();

        var executed = false;
        var middleware = new IdempotencyMiddleware(ctx =>
        {
            executed = true;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return ctx.Response.WriteAsync("{\"status\":\"ok\"}");
        });

        var context = new DefaultHttpContext();
        context.Items["TenantId"] = expectedTenant;
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/tenant-test";
        context.Request.Headers["Idempotency-Key"] = "item-tenant-key";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context, store, options);

        executed.Should().BeTrue("Handler must execute successfully when tenant is in Items");
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, "Must NOT produce false 401");
    }

    [Fact]
    public async Task Middleware_WhenAllowEmptyTenantFalse_TenantViaJwtClaim_SucceedsWithoutFalse401()
    {
        var store = new InMemoryIdempotencyStore();
        var options = Options.Create(new IdempotencyOptions { AllowEmptyTenant = false });
        var expectedTenant = Guid.NewGuid();

        var executed = false;
        var middleware = new IdempotencyMiddleware(ctx =>
        {
            executed = true;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return ctx.Response.WriteAsync("{\"status\":\"ok\"}");
        });

        var context = new DefaultHttpContext();
        context.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("tenant_id", expectedTenant.ToString())
        }, "JwtBearer"));
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/tenant-test";
        context.Request.Headers["Idempotency-Key"] = "jwt-tenant-key";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context, store, options);

        executed.Should().BeTrue("Handler must execute successfully when tenant is in JWT claim");
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, "Must NOT produce false 401");
    }

    [Fact]
    public async Task Middleware_WhenAllowEmptyTenantFalse_TenantViaCustomExtractor_SucceedsWithoutFalse401()
    {
        var store = new InMemoryIdempotencyStore();
        var expectedTenant = Guid.NewGuid();
        var options = Options.Create(new IdempotencyOptions
        {
            AllowEmptyTenant = false,
            TenantIdExtractor = _ => expectedTenant
        });

        var executed = false;
        var middleware = new IdempotencyMiddleware(ctx =>
        {
            executed = true;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return ctx.Response.WriteAsync("{\"status\":\"ok\"}");
        });

        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/tenant-test";
        context.Request.Headers["Idempotency-Key"] = "extractor-tenant-key";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context, store, options);

        executed.Should().BeTrue("Handler must execute successfully when tenant is extracted via custom extractor");
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, "Must NOT produce false 401");
    }

    [Fact]
    public async Task EndpointFilter_WhenAllowEmptyTenantFalse_TenantViaItems_SucceedsWithoutFalse401()
    {
        var store = new InMemoryIdempotencyStore();
        var expectedTenant = Guid.NewGuid();
        var options = new IdempotencyOptions { AllowEmptyTenant = false };
        var filter = new IdempotentEndpointFilter(store, options);

        var context = new DefaultHttpContext();
        context.Items["TenantId"] = expectedTenant;
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/filter-tenant-test";
        context.Request.Headers["Idempotency-Key"] = "filter-tenant-key";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        context.Response.Body = new MemoryStream();

        var endpointContext = new DefaultEndpointFilterInvocationContext(context);
        var result = await filter.InvokeAsync(endpointContext, ctx => ValueTask.FromResult<object?>("Success"));

        result.Should().Be("Success");
    }

    [Fact]
    public async Task CrossTenant_ReplayIsolation_UnderAllowEmptyTenantFalse_StrictlyIsolated()
    {
        var store = new InMemoryIdempotencyStore();
        var options = Options.Create(new IdempotencyOptions { AllowEmptyTenant = false });

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var sharedKey = "shared-cross-tenant-key";

        var executionCountA = 0;
        var executionCountB = 0;

        var middleware = new IdempotencyMiddleware(async ctx =>
        {
            var tenant = (Guid)ctx.Items["TenantId"]!;
            if (tenant == tenantA)
            {
                executionCountA++;
                ctx.Response.StatusCode = 200;
                await ctx.Response.WriteAsync("Response-TenantA");
            }
            else
            {
                executionCountB++;
                ctx.Response.StatusCode = 200;
                await ctx.Response.WriteAsync("Response-TenantB");
            }
        });

        // 1. Tenant A initial execution
        var ctxA1 = CreateContext(tenantA, sharedKey);
        await middleware.InvokeAsync(ctxA1, store, options);
        var bodyA1 = GetResponseBody(ctxA1);
        bodyA1.Should().Be("Response-TenantA");
        executionCountA.Should().Be(1);

        // 2. Tenant B initial execution with identical key
        var ctxB1 = CreateContext(tenantB, sharedKey);
        await middleware.InvokeAsync(ctxB1, store, options);
        var bodyB1 = GetResponseBody(ctxB1);
        bodyB1.Should().Be("Response-TenantB");
        executionCountB.Should().Be(1);

        // 3. Tenant A replay execution
        var ctxA2 = CreateContext(tenantA, sharedKey);
        await middleware.InvokeAsync(ctxA2, store, options);
        var bodyA2 = GetResponseBody(ctxA2);
        bodyA2.Should().Be("Response-TenantA");
        ctxA2.Response.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");
        executionCountA.Should().Be(1, "Tenant A replay must not increment execution count");

        // 4. Tenant B replay execution
        var ctxB2 = CreateContext(tenantB, sharedKey);
        await middleware.InvokeAsync(ctxB2, store, options);
        var bodyB2 = GetResponseBody(ctxB2);
        bodyB2.Should().Be("Response-TenantB");
        ctxB2.Response.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");
        executionCountB.Should().Be(1, "Tenant B replay must not increment execution count");
    }

    [Fact]
    public async Task AllowEmptyTenantFalse_ExplicitGuidEmpty_IsRejectedWith401()
    {
        var store = new InMemoryIdempotencyStore();
        var options = Options.Create(new IdempotencyOptions { AllowEmptyTenant = false });

        var executed = false;
        var middleware = new IdempotencyMiddleware(ctx =>
        {
            executed = true;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext();
        context.Items["TenantId"] = Guid.Empty; // Explicit Guid.Empty
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/tenant-test";
        context.Request.Headers["Idempotency-Key"] = "empty-guid-key";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context, store, options);

        executed.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    private static DefaultHttpContext CreateContext(Guid tenantId, string idempotencyKey)
    {
        var context = new DefaultHttpContext();
        context.Items["TenantId"] = tenantId;
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/orders";
        context.Request.Headers["Idempotency-Key"] = idempotencyKey;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"orderId\":1}"));
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static string GetResponseBody(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8, leaveOpen: true);
        return reader.ReadToEnd();
    }

    private sealed class DefaultEndpointFilterInvocationContext : EndpointFilterInvocationContext
    {
        public DefaultEndpointFilterInvocationContext(HttpContext httpContext) => HttpContext = httpContext;
        public override HttpContext HttpContext { get; }
        public override IList<object?> Arguments { get; } = new List<object?>();
        public override T GetArgument<T>(int index) => (T)Arguments[index]!;
    }
}
