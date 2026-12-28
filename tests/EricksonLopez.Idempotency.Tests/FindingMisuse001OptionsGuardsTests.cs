// Copyright © Erickson Lopez. MIT License.
using System;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Idempotency.Tests;

public sealed class FindingMisuse001OptionsGuardsTests
{
    [Fact]
    public void DefaultLeaseDuration_ZeroOrNegative_ThrowsArgumentOutOfRangeException()
    {
        var options = new IdempotencyOptions();

        var actZero = () => options.DefaultLeaseDuration = TimeSpan.Zero;
        var actNegative = () => options.DefaultLeaseDuration = TimeSpan.FromSeconds(-5);

        actZero.Should().Throw<ArgumentOutOfRangeException>()
            .WithMessage("*DefaultLeaseDuration must be greater than TimeSpan.Zero.*");
        actNegative.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void DefaultLeaseDuration_GreaterThanRetention_ThrowsArgumentException()
    {
        var options = new IdempotencyOptions
        {
            DefaultRetentionDuration = TimeSpan.FromHours(1)
        };

        var actExceed = () => options.DefaultLeaseDuration = TimeSpan.FromHours(2);

        actExceed.Should().Throw<ArgumentException>()
            .WithMessage("*DefaultRetentionDuration must be greater than or equal to DefaultLeaseDuration.*");
    }

    [Fact]
    public void DefaultRetentionDuration_LessThanLease_ThrowsArgumentException()
    {
        var options = new IdempotencyOptions
        {
            DefaultLeaseDuration = TimeSpan.FromMinutes(5)
        };

        var actShorter = () => options.DefaultRetentionDuration = TimeSpan.FromMinutes(2);

        actShorter.Should().Throw<ArgumentException>()
            .WithMessage("*DefaultRetentionDuration must be greater than or equal to DefaultLeaseDuration.*");
    }

    [Fact]
    public void MaxRequestBodySizeBytes_ZeroOrNegative_ThrowsArgumentOutOfRangeException()
    {
        var options = new IdempotencyOptions();

        var actZero = () => options.MaxRequestBodySizeBytes = 0;
        var actNegative = () => options.MaxRequestBodySizeBytes = -100;

        actZero.Should().Throw<ArgumentOutOfRangeException>()
            .WithMessage("*MaxRequestBodySizeBytes must be greater than zero.*");
        actNegative.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void HeaderName_NullOrEmptyOrWhitespace_ThrowsArgumentException(string? invalidHeader)
    {
        var options = new IdempotencyOptions();

        var act = () => options.HeaderName = invalidHeader!;

        act.Should().Throw<ArgumentException>()
            .WithMessage("*HeaderName cannot be null, empty, or whitespace.*");
    }

    [Fact]
    public void AllowEmptyTenant_DefaultOptions_DefaultsToFalse()
    {
        var options = new IdempotencyOptions();
        options.AllowEmptyTenant.Should().BeFalse();

        options.AllowEmptyTenant = true;
        options.AllowEmptyTenant.Should().BeTrue();
    }
}
