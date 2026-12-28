// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using EricksonLopez.Idempotency.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace EricksonLopez.Idempotency.E2ETests.Harness;

public sealed record E2EHttpResponse(
    int StatusCode,
    IHeaderDictionary Headers,
    string BodyString,
    byte[] BodyBytes);

public static class HttpPipelineHarness
{
    public static readonly Guid DefaultTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    public static async Task<E2EHttpResponse> ExecuteMiddlewareAsync(
        IIdempotencyStore store,
        IdempotencyOptions options,
        string? idempotencyKey,
        string path = "/api/v1/orders",
        string method = "POST",
        string body = "{}",
        Guid? tenantId = null,
        IDictionary<string, string>? customHeaders = null,
        RequestDelegate? downstream = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.Method = method;

        if (idempotencyKey != null)
        {
            context.Request.Headers[options.HeaderName] = idempotencyKey;
        }

        var effectiveTenant = tenantId ?? (options.AllowEmptyTenant ? (Guid?)null : DefaultTenantId);
        if (effectiveTenant.HasValue)
        {
            context.Items["TenantId"] = effectiveTenant.Value;
        }

        if (customHeaders != null)
        {
            foreach (var kvp in customHeaders)
            {
                context.Request.Headers[kvp.Key] = kvp.Value;
            }
        }

        var bodyBytes = Encoding.UTF8.GetBytes(body);
        context.Request.Body = new MemoryStream(bodyBytes);
        context.Request.ContentLength = bodyBytes.Length;

        var responseBodyStream = new MemoryStream();
        context.Response.Body = responseBodyStream;

        downstream ??= async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status201Created;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("{\"id\":\"order-123\",\"status\":\"confirmed\"}");
        };

        var middleware = new IdempotencyMiddleware(downstream);
        var optionsAccessor = Options.Create(options);

        await middleware.InvokeAsync(context, store, optionsAccessor);

        responseBodyStream.Position = 0;
        var responseBytes = responseBodyStream.ToArray();
        var responseString = Encoding.UTF8.GetString(responseBytes);

        return new E2EHttpResponse(
            context.Response.StatusCode,
            context.Response.Headers,
            responseString,
            responseBytes);
    }
}
