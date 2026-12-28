// Copyright © Erickson Lopez. MIT License.
using System;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using Xunit;

namespace EricksonLopez.Idempotency.Tests;

public sealed class FindingObs001CardinalitySanitizationTests
{
    [Theory]
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("   ", "/")]
    [InlineData("/api/v1/orders", "/api/v1/orders")]
    [InlineData("/api/v1/orders/{id}", "/api/v1/orders/{id}")]
    [InlineData("/api/orders/e02c63c4-f25b-4c7a-a434-6c39f045d654", "/api/orders/{id}")]
    [InlineData("/api/users/12345/payments", "/api/users/{id}/payments")]
    [InlineData("/api/items/1234567890", "/api/items/{id}")]
    public void SanitizeScope_DynamicSegments_ReplacesHighCardinalityTokens(string? input, string expected)
    {
        var sanitized = IdempotencyDiagnostics.SanitizeScope(input);
        sanitized.Should().Be(expected);
    }

    [Fact]
    public void MetricRecordingMethods_ExecuteWithoutException_WithHighCardinalityScopes()
    {
        var highCardinalityScope = $"/api/orders/{Guid.NewGuid()}/transactions/{Random.Shared.Next(10000, 99999)}";

        var actExecution = () => IdempotencyDiagnostics.RecordExecution(highCardinalityScope);
        var actCompleted = () => IdempotencyDiagnostics.RecordCompleted(highCardinalityScope);
        var actFailed = () => IdempotencyDiagnostics.RecordFailed(highCardinalityScope);
        var actReplayed = () => IdempotencyDiagnostics.RecordReplayed(highCardinalityScope);
        var actConflict = () => IdempotencyDiagnostics.RecordConflict(highCardinalityScope);
        var actMismatch = () => IdempotencyDiagnostics.RecordFingerprintMismatch(highCardinalityScope);
        var actDuration = () => IdempotencyDiagnostics.RecordDuration(12.5, highCardinalityScope);

        actExecution.Should().NotThrow();
        actCompleted.Should().NotThrow();
        actFailed.Should().NotThrow();
        actReplayed.Should().NotThrow();
        actConflict.Should().NotThrow();
        actMismatch.Should().NotThrow();
        actDuration.Should().NotThrow();
    }
}
