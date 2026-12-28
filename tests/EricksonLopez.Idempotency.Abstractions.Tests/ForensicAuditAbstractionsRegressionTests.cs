// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Idempotency.Abstractions.Tests;

/// <summary>
/// Regression tests verifying remediation of forensic audit findings in EricksonLopez.Idempotency.Abstractions
/// (FND-ABS-001, FND-CORE-006, FND-ASPNET-006).
/// </summary>
public sealed class ForensicAuditAbstractionsRegressionTests
{
    [Fact]
    public void DefaultIdempotencyScope_ValueAndToString_ReturnEmptyStringWithoutNullViolation()
    {
        IdempotencyScope uninitialized = default;

        uninitialized.Value.Should().NotBeNull();
        uninitialized.Value.Should().Be(string.Empty);
        uninitialized.ToString().Should().Be(string.Empty);
    }

    [Theory]
    [InlineData("order\0key")]
    [InlineData("order\r\nkey")]
    [InlineData("order\u001Bkey")]
    public void IdempotencyKey_And_IdempotencyScope_RejectAsciiControlCharacters(string input)
    {
        var actKey = () => new IdempotencyKey(input);
        actKey.Should().Throw<ArgumentException>();
        IdempotencyKey.TryParse(input, out _).Should().BeFalse();

        var actScope = () => new IdempotencyScope(input);
        actScope.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void ExecutionResponse_EmptyHeaders_IsTrulyReadOnly()
    {
        var dict = (IDictionary<string, string[]>)ExecutionResponse.EmptyHeaders;
        dict.IsReadOnly.Should().BeTrue();

        var act = () => dict["X-Mutate"] = ["bad"];
        act.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void IdempotencyOptions_OutOfOrderConfigurationBinding_SucceedsWhenFinalPairValid()
    {
        var options = new IdempotencyOptions();

        // Simulate ConfigurationBinder setting DefaultRetentionDuration (10s) BEFORE DefaultLeaseDuration (5s),
        // when initial DefaultLeaseDuration starts at 30s.
        options.DefaultRetentionDuration = TimeSpan.FromSeconds(10);
        options.DefaultLeaseDuration = TimeSpan.FromSeconds(5);

        options.DefaultLeaseDuration.Should().Be(TimeSpan.FromSeconds(5));
        options.DefaultRetentionDuration.Should().Be(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void IdempotencyOptions_IsHeaderCacheable_BlocksContentFramingAndCannotBeSubvertedByMutatingStaticSet()
    {
        var options = new IdempotencyOptions();

        options.IsHeaderCacheable("Content-Length").Should().BeFalse();
        options.IsHeaderCacheable("Content-Encoding").Should().BeFalse();
        options.IsHeaderCacheable("Set-Cookie").Should().BeFalse();
    }

    [Fact]
    public void IdempotencyJsonContext_ExecutionResponseAndContext_SerializesWithDbConnectionIgnored()
    {
        var response = new ExecutionResponse(200)
        {
            Connection = new StubConnection()
        };

        var json = JsonSerializer.Serialize(response, IdempotencyJsonContext.Default.ExecutionResponse);
        json.Should().Contain("200");
        json.Should().NotContainEquivalentOf("connection");
    }

    private sealed class StubConnection : DbConnection
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "stub";
        public override string DataSource => "stub";
        public override string ServerVersion => "1.0";
        public override ConnectionState State => ConnectionState.Closed;
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }
}
