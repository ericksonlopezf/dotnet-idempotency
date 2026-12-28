// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Result;
using EricksonLopez.Idempotency.Testing;
using EricksonLopez.Result;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier1_Smoke;

public sealed class MediatorAndResultSmokeTests
{
    private readonly InMemoryIdempotencyStore _store = new();

    [Fact]
    public async Task Mediator_FirstCommand_ExecutesAndCaches()
    {
        var key = new IdempotencyKey("mediator-smoke-1");
        var command = new E2EOrderCommand(key, "item-100", 25.00m, Guid.NewGuid());
        var executionCount = 0;

        var result = await MediatorHarness.ExecuteCommandAsync(_store, command, () =>
        {
            executionCount++;
            return ValueTask.FromResult(new E2EOrderResult("order-999", "processed", 25.00m));
        });

        executionCount.Should().Be(1);
        result.OrderId.Should().Be("order-999");
        result.Total.Should().Be(25.00m);
    }

    [Fact]
    public async Task Mediator_ReplayedCommand_ReturnsCachedResultWithoutReExecution()
    {
        var key = new IdempotencyKey("mediator-smoke-2");
        var command = new E2EOrderCommand(key, "item-200", 99.00m, Guid.NewGuid());
        var executionCount = 0;

        Func<ValueTask<E2EOrderResult>> handler = () =>
        {
            executionCount++;
            return ValueTask.FromResult(new E2EOrderResult("order-888", "processed", 99.00m));
        };

        var result1 = await MediatorHarness.ExecuteCommandAsync(_store, command, handler);
        var result2 = await MediatorHarness.ExecuteCommandAsync(_store, command, handler);

        executionCount.Should().Be(1);
        result1.Should().BeEquivalentTo(result2);
        result2.OrderId.Should().Be("order-888");
    }

    [Fact]
    public async Task Mediator_DistinctKeys_ExecutesEachCommand()
    {
        var cmd1 = new E2EOrderCommand(new IdempotencyKey("mediator-key-A"), "item-A", 10m, Guid.NewGuid());
        var cmd2 = new E2EOrderCommand(new IdempotencyKey("mediator-key-B"), "item-B", 20m, Guid.NewGuid());
        var executionCount = 0;

        await MediatorHarness.ExecuteCommandAsync(_store, cmd1, () =>
        {
            executionCount++;
            return ValueTask.FromResult(new E2EOrderResult("ord-A", "ok", 10m));
        });

        await MediatorHarness.ExecuteCommandAsync(_store, cmd2, () =>
        {
            executionCount++;
            return ValueTask.FromResult(new E2EOrderResult("ord-B", "ok", 20m));
        });

        executionCount.Should().Be(2);
    }

    [Fact]
    public void Result_InFlightConflict_MapsToConflictError()
    {
        var claim = new IdempotencyClaimResult(ClaimResultStatus.InFlightConflict, null, null, null, "fp-1");
        var errorResult = claim.AsErrorResult<string>("k-conflict");

        errorResult.Should().NotBeNull();
        var failure = errorResult!.Value;
        failure.IsFailure.Should().BeTrue();
        failure.Error.Type.Should().Be(ErrorType.Conflict);
        failure.Error.Code.Should().Be("Idempotency.InFlightConflict");
    }

    [Fact]
    public void Result_FingerprintMismatch_MapsToValidationError()
    {
        var claim = new IdempotencyClaimResult(ClaimResultStatus.FingerprintMismatch, null, null, null, "fp-old");
        var errorResult = claim.AsErrorResult<string>("k-mismatch");

        errorResult.Should().NotBeNull();
        var failure = errorResult!.Value;
        failure.IsFailure.Should().BeTrue();
        failure.Error.Type.Should().Be(ErrorType.Validation);
        failure.Error.Code.Should().Be("Idempotency.FingerprintMismatch");
    }
}
