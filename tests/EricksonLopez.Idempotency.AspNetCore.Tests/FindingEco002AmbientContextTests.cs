// Copyright © Erickson Lopez. MIT License.
using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace EricksonLopez.Idempotency.AspNetCore.Tests;

public sealed class FindingEco002AmbientContextTests
{
    [Fact]
    public async Task Middleware_PopulatesAmbientContext_DuringExecution_AndClearsAfterwards()
    {
        var store = new InMemoryIdempotencyStore();
        var options = Options.Create(new IdempotencyOptions());
        var contextAccessor = new AsyncLocalIdempotencyContextAccessor();

        IdempotencyContext? capturedContext = null;
        var tenant = Guid.NewGuid();
        var key = new IdempotencyKey("mid-ambient-1");

        var middleware = new IdempotencyMiddleware(ctx =>
        {
            capturedContext = contextAccessor.IdempotencyContext;
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        });

        var httpContext = new DefaultHttpContext();
        httpContext.Items["TenantId"] = tenant;
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/api/v1/checkout";
        httpContext.Request.Headers["Idempotency-Key"] = key.Value;
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        httpContext.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(httpContext, store, options, contextAccessor);

        capturedContext.Should().NotBeNull("IdempotencyContext must be set during downstream execution (FINDING-ECO-002 / ARCH-001)");
        capturedContext!.Key.Should().Be(key);
        capturedContext.TenantId.Should().Be(tenant);
        capturedContext.Scope.Should().Be("/api/v1/checkout");
        capturedContext.IsReplay.Should().BeFalse();

        contextAccessor.IdempotencyContext.Should().BeNull("IdempotencyContext must be cleared after middleware completes");
    }

    [Fact]
    public async Task EndpointFilter_PopulatesAmbientContext_DuringExecution_AndClearsAfterwards()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions();
        var contextAccessor = new AsyncLocalIdempotencyContextAccessor();

        IdempotencyContext? capturedContext = null;
        var tenant = Guid.NewGuid();
        var key = new IdempotencyKey("filter-ambient-1");

        var filter = new IdempotentEndpointFilter(store, options, contextAccessor);

        var httpContext = new DefaultHttpContext();
        httpContext.Items["TenantId"] = tenant;
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/api/v1/minimal";
        httpContext.Request.Headers["Idempotency-Key"] = key.Value;
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        httpContext.Response.Body = new MemoryStream();

        var endpointContext = new DefaultEndpointFilterInvocationContext(httpContext);

        var result = await filter.InvokeAsync(endpointContext, ctx =>
        {
            capturedContext = contextAccessor.IdempotencyContext;
            ctx.HttpContext.Response.StatusCode = 200;
            return ValueTask.FromResult<object?>("OK");
        });

        result.Should().Be("OK");
        capturedContext.Should().NotBeNull("IdempotencyContext must be populated inside filter execution");
        capturedContext!.Key.Should().Be(key);
        capturedContext.TenantId.Should().Be(tenant);
        capturedContext.Scope.Should().Be("/api/v1/minimal");

        contextAccessor.IdempotencyContext.Should().BeNull("IdempotencyContext must be cleared after filter invocation completes");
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
