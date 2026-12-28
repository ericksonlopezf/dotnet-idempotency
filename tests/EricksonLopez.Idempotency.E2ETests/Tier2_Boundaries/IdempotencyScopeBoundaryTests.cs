// Copyright © Erickson Lopez. MIT License.
using System;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier2_Boundaries;

public sealed class IdempotencyScopeBoundaryTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Constructor_NullOrEmptyScope_ThrowsArgumentException(string? invalidScope)
    {
        var act = () => new IdempotencyScope(invalidScope!);
        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void Constructor_WhitespaceOnlyScope_ThrowsArgumentException(string whitespaceScope)
    {
        var act = () => new IdempotencyScope(whitespaceScope);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Constructor_Exactly1Char_IsValid()
    {
        var scope = new IdempotencyScope("s");
        scope.Value.Should().Be("s");
        scope.Value.Length.Should().Be(1);
    }

    [Fact]
    public void Constructor_Exactly64Chars_IsValid()
    {
        var boundaryScope = new string('s', 64);
        var scope = new IdempotencyScope(boundaryScope);

        scope.Value.Should().Be(boundaryScope);
        scope.Value.Length.Should().Be(64);
    }

    [Fact]
    public void Constructor_65Chars_ThrowsArgumentOutOfRangeException()
    {
        var overLimitScope = new string('s', 65);

        var act = () => new IdempotencyScope(overLimitScope);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_InvalidInput_ThrowsArgumentException(string? invalidScope)
    {
        var act = () => IdempotencyScope.Create(invalidScope!);
        act.Should().Throw<ArgumentException>();
    }
}
