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
using Microsoft.AspNetCore.Http.HttpResults;
using Xunit;

namespace EricksonLopez.Idempotency.AspNetCore.Tests;

public sealed class FindingApi002EndpointFilterBodyTests
{
    private sealed class CustomJsonResult : IResult
    {
        private readonly string _json;
        public CustomJsonResult(string json) => _json = json;

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = 201;
            httpContext.Response.ContentType = "application/json";
            await httpContext.Response.WriteAsync(_json);
        }
    }

    [Fact]
    public async Task EndpointFilter_WhenHandlerReturnsIResult_BuffersAndCachesResponseBodyCorrectly()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions { StoreResponseBody = true };
        var filter = new IdempotentEndpointFilter(store, options);
        var tenant = Guid.NewGuid();
        var key = new IdempotencyKey("api-002-key-1");
        var executionCount = 0;

        // First Request: Handler returns IResult
        var ctx1 = new DefaultHttpContext();
        ctx1.Items["TenantId"] = tenant;
        ctx1.Request.Method = "POST";
        ctx1.Request.Path = "/api/v1/orders";
        ctx1.Request.Headers["Idempotency-Key"] = key.Value;
        ctx1.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"item\":\"gadget\"}"));
        ctx1.Response.Body = new MemoryStream();

        var endpointCtx1 = new DefaultEndpointFilterInvocationContext(ctx1);

        var result1 = await filter.InvokeAsync(endpointCtx1, ctx =>
        {
            executionCount++;
            return ValueTask.FromResult<object?>(new CustomJsonResult("{\"orderId\":98765,\"status\":\"created\"}"));
        });

        // The filter returns Results.Empty for IResult types so ASP.NET Core does not double-execute
        result1.Should().BeOfType<EmptyHttpResult>("Filter returns EmptyHttpResult when IResult was already executed into the response stream (API-002)");

        ctx1.Response.StatusCode.Should().Be(201);
        ctx1.Response.Body.Position = 0;
        using (var reader = new StreamReader(ctx1.Response.Body, Encoding.UTF8, leaveOpen: true))
        {
            var body = await reader.ReadToEndAsync();
            body.Should().Be("{\"orderId\":98765,\"status\":\"created\"}");
        }

        // Second Request: Replay should return the cached body without executing handler
        var ctx2 = new DefaultHttpContext();
        ctx2.Items["TenantId"] = tenant;
        ctx2.Request.Method = "POST";
        ctx2.Request.Path = "/api/v1/orders";
        ctx2.Request.Headers["Idempotency-Key"] = key.Value;
        ctx2.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"item\":\"gadget\"}"));
        ctx2.Response.Body = new MemoryStream();

        var endpointCtx2 = new DefaultEndpointFilterInvocationContext(ctx2);

        var result2 = await filter.InvokeAsync(endpointCtx2, ctx =>
        {
            executionCount++;
            return ValueTask.FromResult<object?>("ShouldNotBeCalled");
        });

        executionCount.Should().Be(1, "Downstream handler must not be executed on replay");
        result2.Should().BeOfType<EmptyHttpResult>();
        ctx2.Response.StatusCode.Should().Be(201);
        ctx2.Response.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");

        ctx2.Response.Body.Position = 0;
        using (var reader = new StreamReader(ctx2.Response.Body, Encoding.UTF8))
        {
            var replayedBody = await reader.ReadToEndAsync();
            replayedBody.Should().Be("{\"orderId\":98765,\"status\":\"created\"}");
        }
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
