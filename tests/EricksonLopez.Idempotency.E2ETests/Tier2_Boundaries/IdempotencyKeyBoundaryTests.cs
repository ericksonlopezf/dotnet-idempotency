// Copyright © Erickson Lopez. MIT License.
using System;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier2_Boundaries;

public sealed class IdempotencyKeyBoundaryTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Constructor_NullOrEmptyString_ThrowsArgumentException(string? invalidKey)
    {
        var act = () => new IdempotencyKey(invalidKey!);
        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("   \t  ")]
    [InlineData("\r\n")]
    public void Constructor_WhitespaceOnlyString_ThrowsArgumentException(string whitespaceKey)
    {
        var act = () => new IdempotencyKey(whitespaceKey);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Constructor_Exactly1Char_IsValid()
    {
        var key = new IdempotencyKey("k");
        key.Value.Should().Be("k");
        key.Value.Length.Should().Be(1);
    }

    [Fact]
    public void Constructor_Exactly128Chars_IsValid()
    {
        var boundaryKey = new string('z', 128);
        var key = new IdempotencyKey(boundaryKey);

        key.Value.Should().Be(boundaryKey);
        key.Value.Length.Should().Be(128);
    }

    [Fact]
    public void Constructor_129Chars_ThrowsArgumentOutOfRangeException()
    {
        var overLimitKey = new string('z', 129);

        var act = () => new IdempotencyKey(overLimitKey);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Constructor_TrimsLeadingAndTrailingWhitespace_WithinLimit()
    {
        var padded = "   valid-key   ";
        var key = new IdempotencyKey(padded);

        key.Value.Should().Be("valid-key");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TryParse_InvalidInput_ReturnsFalse(string? input)
    {
        var success = IdempotencyKey.TryParse(input, out var key);

        success.Should().BeFalse();
        key.Value.Should().Be(string.Empty);
    }
}
