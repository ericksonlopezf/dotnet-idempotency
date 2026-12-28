// Copyright © Erickson Lopez. MIT License.
using System;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace EricksonLopez.Idempotency.Tests;

public sealed class IdempotencyOptionsValidatorTests
{
    private readonly IdempotencyOptionsValidator _validator = new();

    [Fact]
    public void Validate_DefaultOptions_ReturnsSuccess()
    {
        var options = new IdempotencyOptions();
        var result = _validator.Validate(null, options);

        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public void Validate_NullOptions_ReturnsFailure()
    {
        var result = _validator.Validate(null, null!);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("cannot be null");
    }

    [Fact]
    public void Validate_NonPositiveLeaseDuration_ReturnsFailure()
    {
        var options = new IdempotencyOptions();
        // Use reflection to bypass setter guard for direct validator verification
        typeof(IdempotencyOptions)
            .GetField("_defaultLeaseDuration", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(options, TimeSpan.Zero);

        var result = _validator.Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("DefaultLeaseDuration must be strictly positive");
    }

    [Fact]
    public void Validate_RetentionDurationLessThanLease_ReturnsFailure()
    {
        var options = new IdempotencyOptions();
        typeof(IdempotencyOptions)
            .GetField("_defaultRetentionDuration", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(options, TimeSpan.FromSeconds(5));

        var result = _validator.Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("DefaultRetentionDuration");
        result.FailureMessage.Should().Contain("must be greater than or equal to DefaultLeaseDuration");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_InvalidHeaderName_ReturnsFailure(string? invalidHeader)
    {
        var options = new IdempotencyOptions();
        typeof(IdempotencyOptions)
            .GetField("_headerName", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(options, invalidHeader);

        var result = _validator.Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("HeaderName cannot be null, empty, or whitespace");
    }

    [Fact]
    public void Validate_NonPositiveRequestBodyLimit_ReturnsFailure()
    {
        var options = new IdempotencyOptions();
        typeof(IdempotencyOptions)
            .GetField("_maxRequestBodySizeBytes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(options, 0L);

        var result = _validator.Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("MaxRequestBodySizeBytes must be greater than zero");
    }

    [Fact]
    public void Validate_NonPositiveResponseBodyLimit_ReturnsFailure()
    {
        var options = new IdempotencyOptions();
        typeof(IdempotencyOptions)
            .GetField("_maxResponseBodySizeBytes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(options, -1L);

        var result = _validator.Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("MaxResponseBodySizeBytes must be greater than zero");
    }

    [Fact]
    public void Validate_ForbiddenHeadersInAllowlist_ReturnsFailure()
    {
        var options = new IdempotencyOptions();
        options.ResponseHeadersAllowlist.Add("Content-Type");
        options.ResponseHeadersAllowlist.Add("Set-Cookie");
        options.ResponseHeadersAllowlist.Add("traceparent");

        var result = _validator.Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("cannot contain forbidden sensitive or transport header 'Set-Cookie'");
        result.FailureMessage.Should().Contain("cannot contain forbidden sensitive or transport header 'traceparent'");
    }

    [Fact]
    public void Validate_SafeHeadersInAllowlist_ReturnsSuccess()
    {
        var options = new IdempotencyOptions();
        options.ResponseHeadersAllowlist.Add("Content-Type");
        options.ResponseHeadersAllowlist.Add("ETag");
        options.ResponseHeadersAllowlist.Add("Location");

        var result = _validator.Validate(null, options);

        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public void AddIdempotencyCore_RegistersValidator_AndEnforcesValidationAtResolution()
    {
        var services = new ServiceCollection();
        services.AddIdempotencyCore(options =>
        {
            options.ResponseHeadersAllowlist.Add("Set-Cookie");
        });

        var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IdempotencyOptions>();

        act.Should().Throw<OptionsValidationException>();
    }
}
