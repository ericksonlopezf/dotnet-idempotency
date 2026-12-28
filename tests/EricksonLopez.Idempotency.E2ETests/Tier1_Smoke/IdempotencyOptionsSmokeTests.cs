// Copyright © Erickson Lopez. MIT License.
using System;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier1_Smoke;

public sealed class IdempotencyOptionsSmokeTests
{
    [Fact]
    public void DefaultOptions_InitializesWithStandardDefaults()
    {
        var options = new IdempotencyOptions();

        options.Enabled.Should().BeTrue();
        options.HeaderName.Should().Be("Idempotency-Key");
        options.DefaultLeaseDuration.Should().Be(TimeSpan.FromSeconds(30));
        options.DefaultRetentionDuration.Should().Be(TimeSpan.FromDays(7));
        options.RequireIdempotencyKey.Should().BeFalse();
        options.CacheOnlySuccessResponses.Should().BeTrue();
    }

    [Fact]
    public void CustomOptions_AllowsModifyingProperties()
    {
        var options = new IdempotencyOptions
        {
            HeaderName = "X-Operation-Id",
            DefaultLeaseDuration = TimeSpan.FromSeconds(45),
            DefaultRetentionDuration = TimeSpan.FromDays(30),
            RequireIdempotencyKey = true,
            CacheOnlySuccessResponses = false,
            MaxRequestBodySizeBytes = 1024 * 1024
        };

        options.HeaderName.Should().Be("X-Operation-Id");
        options.DefaultLeaseDuration.Should().Be(TimeSpan.FromSeconds(45));
        options.DefaultRetentionDuration.Should().Be(TimeSpan.FromDays(30));
        options.RequireIdempotencyKey.Should().BeTrue();
        options.CacheOnlySuccessResponses.Should().BeFalse();
        options.MaxRequestBodySizeBytes.Should().Be(1024 * 1024);
    }

    [Fact]
    public void ResponseHeadersBlocklist_ContainsSensitiveDefaultHeaders()
    {
        var options = new IdempotencyOptions();

        options.ResponseHeadersBlocklist.Contains("Authorization").Should().BeTrue();
        options.ResponseHeadersBlocklist.Contains("Set-Cookie").Should().BeTrue();
        options.ResponseHeadersBlocklist.Contains("Content-Type").Should().BeFalse();
    }

    [Fact]
    public void ResponseHeadersBlocklist_AllowsAddingCustomHeader()
    {
        var options = new IdempotencyOptions();
        options.ResponseHeadersBlocklist.Add("X-Internal-Token");

        options.ResponseHeadersBlocklist.Contains("X-Internal-Token").Should().BeTrue();
    }

    [Fact]
    public void ResponseHeadersBlocklist_IsCaseInsensitive()
    {
        var options = new IdempotencyOptions();

        options.ResponseHeadersBlocklist.Contains("authorization").Should().BeTrue();
        options.ResponseHeadersBlocklist.Contains("AUTHORIZATION").Should().BeTrue();
        options.ResponseHeadersBlocklist.Contains("set-cookie").Should().BeTrue();
    }
}
