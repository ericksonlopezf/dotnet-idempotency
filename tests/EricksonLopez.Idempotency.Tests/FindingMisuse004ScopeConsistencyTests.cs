// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Idempotency.Tests;

public sealed class FindingMisuse004ScopeConsistencyTests
{
    [Fact]
    public void CompareTo_ConsistentWithEquals_UsesOrdinalComparison()
    {
        var scopeLower = new IdempotencyScope("orders.checkout");
        var scopeUpper = new IdempotencyScope("ORDERS.CHECKOUT");

        // Equals contract
        scopeLower.Equals(scopeUpper).Should().BeFalse("Record struct default equals uses Ordinal string equality");
        (scopeLower == scopeUpper).Should().BeFalse();

        // CompareTo contract (IComparable): x.CompareTo(y) == 0 iff x.Equals(y)
        scopeLower.CompareTo(scopeUpper).Should().NotBe(0, "CompareTo must be consistent with Equals (Ordinal)");

        // Collections behavior alignment
        var hashSet = new HashSet<IdempotencyScope> { scopeLower, scopeUpper };
        var sortedSet = new SortedSet<IdempotencyScope> { scopeLower, scopeUpper };

        hashSet.Count.Should().Be(2);
        sortedSet.Count.Should().Be(2, "SortedSet and HashSet must agree on element uniqueness");
    }

    [Fact]
    public void CompareTo_WithIdenticalScopes_ReturnsZero()
    {
        var scope1 = new IdempotencyScope("orders.create");
        var scope2 = new IdempotencyScope("orders.create");

        scope1.CompareTo(scope2).Should().Be(0);
        scope1.Equals(scope2).Should().BeTrue();
        (scope1 == scope2).Should().BeTrue();
    }
}
