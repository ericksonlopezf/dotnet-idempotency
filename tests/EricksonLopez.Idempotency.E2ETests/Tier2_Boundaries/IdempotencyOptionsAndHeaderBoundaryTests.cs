// Copyright © Erickson Lopez. MIT License.
using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier2_Boundaries;

public sealed class IdempotencyOptionsAndHeaderBoundaryTests
{
    private readonly InMemoryIdempotencyStore _store = new();

    [Fact]
    public async Task Middleware_MissingKeyWhenRequired_Returns400BadRequest()
    {
        var options = new IdempotencyOptions { RequireIdempotencyKey = true };

        var response = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            options,
            idempotencyKey: null);

        response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        response.Headers["Content-Type"].ToString().Should().Contain("application/problem+json");
        response.BodyString.Should().Contain("Missing Idempotency Key");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Middleware_WhitespaceKeyWhenRequired_Returns400BadRequest(string whitespaceKey)
    {
        var options = new IdempotencyOptions { RequireIdempotencyKey = true };

        var response = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            options,
            idempotencyKey: whitespaceKey);

        response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        response.BodyString.Should().Contain("Missing Idempotency Key");
    }

    [Fact]
    public async Task Middleware_OverLengthKey_Returns400BadRequest()
    {
        var options = new IdempotencyOptions { RequireIdempotencyKey = true };
        var overLengthKey = new string('k', 129);

        var response = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            options,
            idempotencyKey: overLengthKey);

        response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        response.BodyString.Should().Contain("Invalid Idempotency Key");
    }

    [Fact]
    public async Task Middleware_CustomHeaderName_IsRespected()
    {
        var options = new IdempotencyOptions
        {
            HeaderName = "X-Custom-Idempotency",
            RequireIdempotencyKey = true
        };

        // When standard header is passed instead of configured custom header -> 400
        var customHeaders = new System.Collections.Generic.Dictionary<string, string>
        {
            ["Idempotency-Key"] = "test-key-1"
        };

        var response = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            options,
            idempotencyKey: null,
            customHeaders: customHeaders);

        response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        response.BodyString.Should().Contain("X-Custom-Idempotency");
        response.BodyString.Should().Contain("request header is mandatory");
    }

    [Fact]
    public async Task Middleware_MaxRequestBodySizeLimit_RejectsWith413PayloadTooLarge()
    {
        var options = new IdempotencyOptions
        {
            MaxRequestBodySizeBytes = 64 // 64 bytes limit
        };

        // Large payload > 64 bytes
        var largePayload = new string('A', 500);

        var response = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            options,
            idempotencyKey: "key-large-payload",
            body: largePayload);

        response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        response.Headers["Content-Type"].ToString().Should().Contain("application/problem+json");
        response.BodyString.Should().Contain("Payload Too Large");
    }
}
