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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace EricksonLopez.Idempotency.AspNetCore.Tests;

public sealed class FindingEco001IOptionsDissociationTests
{
    [Fact]
    public void AddAspNetCoreIdempotency_WithConfigureAction_RegistersConfiguredIOptions()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();

        services.AddAspNetCoreIdempotency(opt =>
        {
            opt.HeaderName = "X-Custom-Idempotency";
            opt.DefaultLeaseDuration = TimeSpan.FromMinutes(5);
            opt.DefaultRetentionDuration = TimeSpan.FromDays(14);
            opt.RequireIdempotencyKey = true;
            opt.AllowEmptyTenant = true;
        });

        var sp = services.BuildServiceProvider();

        // Direct options instance
        var directOptions = sp.GetRequiredService<IdempotencyOptions>();
        directOptions.HeaderName.Should().Be("X-Custom-Idempotency");
        directOptions.DefaultLeaseDuration.Should().Be(TimeSpan.FromMinutes(5));
        directOptions.DefaultRetentionDuration.Should().Be(TimeSpan.FromDays(14));
        directOptions.RequireIdempotencyKey.Should().BeTrue();
        directOptions.AllowEmptyTenant.Should().BeTrue();

        // IOptions<IdempotencyOptions> instance
        var ioptions = sp.GetRequiredService<IOptions<IdempotencyOptions>>();
        ioptions.Value.Should().NotBeNull();
        ioptions.Value.HeaderName.Should().Be("X-Custom-Idempotency");
        ioptions.Value.DefaultLeaseDuration.Should().Be(TimeSpan.FromMinutes(5));
        ioptions.Value.DefaultRetentionDuration.Should().Be(TimeSpan.FromDays(14));
        ioptions.Value.RequireIdempotencyKey.Should().BeTrue();
        ioptions.Value.AllowEmptyTenant.Should().BeTrue();
    }

    [Fact]
    public async Task IdempotencyMiddleware_ConfiguredCustomHeader_ResolvesFromIOptions()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        services.AddAspNetCoreIdempotency(opt =>
        {
            opt.HeaderName = "X-My-Header";
            opt.AllowEmptyTenant = true;
        });

        var sp = services.BuildServiceProvider();
        var store = sp.GetRequiredService<IIdempotencyStore>();
        var options = sp.GetRequiredService<IOptions<IdempotencyOptions>>();

        var executed = false;
        var middleware = new IdempotencyMiddleware(ctx =>
        {
            executed = true;
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/test";
        context.Request.Headers["X-My-Header"] = "custom-hdr-key-1";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context, store, options);

        executed.Should().BeTrue();
        context.Response.StatusCode.Should().Be(200);

        // Subsequent call with same custom header key is replayed
        var replayContext = new DefaultHttpContext();
        replayContext.Request.Method = "POST";
        replayContext.Request.Path = "/api/test";
        replayContext.Request.Headers["X-My-Header"] = "custom-hdr-key-1";
        replayContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        replayContext.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(replayContext, store, options);

        replayContext.Response.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");
    }
}
