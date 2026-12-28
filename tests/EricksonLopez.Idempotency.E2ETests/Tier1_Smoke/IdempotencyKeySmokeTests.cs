// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier1_Smoke;

public sealed class IdempotencyKeySmokeTests
{
    [Fact]
    public void Constructor_WithValidKeys_InstantiatesCorrectly()
    {
        var key1 = new IdempotencyKey("a");
        var key2 = new IdempotencyKey("simple-key-123");
        var key3 = new IdempotencyKey(new string('x', 128));

        key1.Value.Should().Be("a");
        key2.Value.Should().Be("simple-key-123");
        key3.Value.Length.Should().Be(128);
    }

    [Fact]
    public void NewKey_GeneratesUniqueCryptographicKeys()
    {
        var keys = new HashSet<string>();
        for (int i = 0; i < 100; i++)
        {
            var key = IdempotencyKey.NewKey();
            key.Value.Should().NotBeNullOrWhiteSpace();
            key.Value.Length.Should().Be(32); // Guid "N" format
            keys.Add(key.Value).Should().BeTrue();
        }
    }

    [Fact]
    public void ImplicitAndExplicitConversions_BehaveCorrectly()
    {
        var key = (IdempotencyKey)"converted-key";
        string raw = key;

        key.Value.Should().Be("converted-key");
        raw.Should().Be("converted-key");
        key.ToString().Should().Be("converted-key");
    }

    [Fact]
    public void EqualityAndHashCode_FollowValueSemantics()
    {
        var keyA = new IdempotencyKey("match-key");
        var keyB = new IdempotencyKey("match-key");
        var keyC = new IdempotencyKey("different-key");

        (keyA == keyB).Should().BeTrue();
        (keyA != keyC).Should().BeTrue();
        keyA.Equals(keyB).Should().BeTrue();
        keyA.Equals(keyC).Should().BeFalse();
        keyA.GetHashCode().Should().Be(keyB.GetHashCode());
    }

    [Fact]
    public void TryParse_ValidString_ReturnsTrueAndSetsOutParameter()
    {
        var success = IdempotencyKey.TryParse("parsed-key-42", out var key);

        success.Should().BeTrue();
        key.Value.Should().Be("parsed-key-42");
    }
}
