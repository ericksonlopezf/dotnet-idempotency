// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier1_Smoke;

public sealed class IdempotencyScopeSmokeTests
{
    [Fact]
    public void Constructor_WithValidScopes_InstantiatesCorrectly()
    {
        var scope1 = new IdempotencyScope("a");
        var scope2 = new IdempotencyScope("orders.create");
        var scope3 = new IdempotencyScope(new string('s', 64));

        scope1.Value.Should().Be("a");
        scope2.Value.Should().Be("orders.create");
        scope3.Value.Length.Should().Be(64);
    }

    [Fact]
    public void ScopeEquality_IsStrictlyCaseSensitive()
    {
        var scopeUpper = new IdempotencyScope("ORDERS");
        var scopeLower = new IdempotencyScope("orders");

        (scopeUpper == scopeLower).Should().BeFalse();
        scopeUpper.Equals(scopeLower).Should().BeFalse();
    }

    [Fact]
    public void ScopeSorting_IsOrdinalCaseInsensitive()
    {
        var scopes = new List<IdempotencyScope>
        {
            new("gamma"),
            new("Alpha"),
            new("beta")
        };

        scopes.Sort();

        scopes.Select(s => s.Value).Should().Equal("Alpha", "beta", "gamma");
    }

    [Fact]
    public void ImplicitAndExplicitConversions_BehaveCorrectly()
    {
        var scope = (IdempotencyScope)"payments";
        string raw = scope;

        scope.Value.Should().Be("payments");
        raw.Should().Be("payments");
        scope.ToString().Should().Be("payments");
    }

    [Fact]
    public void Create_ValidScope_ReturnsInitializedScope()
    {
        var scope = IdempotencyScope.Create("invoices-scope");

        scope.Value.Should().Be("invoices-scope");
    }
}
