// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Mediator;
using EricksonLopez.Idempotency.Sqlite;
using EricksonLopez.Idempotency.Testing;
using EricksonLopez.Mediator;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier3_Combinatorial;

public sealed record StringCommand(IdempotencyKey IdempotencyKey, string Message, Guid TenantId) : IIdempotentRequest;
public sealed record InventoryCommand(IdempotencyKey IdempotencyKey, string Sku, int Quantity, Guid TenantId) : IIdempotentRequest;
public sealed record ShippingCommand(IdempotencyKey IdempotencyKey, string TrackingNumber, string Destination, Guid TenantId) : IIdempotentRequest;

public sealed record ShippingResult(string ShipmentId, string Status, DateTimeOffset DispatchedAt);

public sealed class MediatorCqrsCombinatorialTests
{
    private static IIdempotencyPolicy CreatePolicy() =>
        new DefaultIdempotencyPolicy(new IdempotencyOptions
        {
            DefaultLeaseDuration = TimeSpan.FromMinutes(2),
            DefaultRetentionDuration = TimeSpan.FromDays(7)
        });

    [Theory]
    [InlineData("InMemory")]
    [InlineData("Sqlite")]
    public async Task Mediator_StringCommand_ExecutesAndReplaysWithoutHandlerReinvocation(string storeType)
    {
        IIdempotencyStore store;
        IDisposable? cleanup = null;

        if (storeType == "InMemory")
        {
            store = new InMemoryIdempotencyStore();
        }
        else
        {
            var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
            store = new SqliteIdempotencyStore(cs);
            cleanup = conn;
        }

        using var _ = cleanup;

        var key = new IdempotencyKey($"cqrs-str-{storeType}-{Guid.NewGuid():N}");
        var tenantId = Guid.NewGuid();
        var command = new StringCommand(key, "Hello Mediator", tenantId);

        var serializer = new SystemTextJsonIdempotencySerializer();
        var behavior = new IdempotencyPipelineBehavior<StringCommand, string>(store, serializer, CreatePolicy());

        var handlerExecutions = 0;
        var next = new E2ENext<string>(() =>
        {
            handlerExecutions++;
            return ValueTask.FromResult("PROCESSED: Hello Mediator");
        });

        // Act 1: Initial invocation
        var result1 = await behavior.Handle(command, next, CancellationToken.None);
        result1.Should().Be("PROCESSED: Hello Mediator");
        handlerExecutions.Should().Be(1);

        // Act 2: Replay invocation
        var result2 = await behavior.Handle(command, next, CancellationToken.None);
        result2.Should().Be("PROCESSED: Hello Mediator");
        handlerExecutions.Should().Be(1, "Handler must not execute on replay");
    }

    [Theory]
    [InlineData("InMemory")]
    [InlineData("Sqlite")]
    public async Task Mediator_NumericCommand_ExecutesAndReplaysCorrectly(string storeType)
    {
        IIdempotencyStore store;
        IDisposable? cleanup = null;

        if (storeType == "InMemory")
        {
            store = new InMemoryIdempotencyStore();
        }
        else
        {
            var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
            store = new SqliteIdempotencyStore(cs);
            cleanup = conn;
        }

        using var _ = cleanup;

        var key = new IdempotencyKey($"cqrs-num-{storeType}-{Guid.NewGuid():N}");
        var tenantId = Guid.NewGuid();
        var command = new InventoryCommand(key, "SKU-9921", 50, tenantId);

        var serializer = new SystemTextJsonIdempotencySerializer();
        var behavior = new IdempotencyPipelineBehavior<InventoryCommand, int>(store, serializer, CreatePolicy());

        var executions = 0;
        var next = new E2ENext<int>(() =>
        {
            executions++;
            return ValueTask.FromResult(150); // New balance
        });

        var res1 = await behavior.Handle(command, next, CancellationToken.None);
        res1.Should().Be(150);
        executions.Should().Be(1);

        var res2 = await behavior.Handle(command, next, CancellationToken.None);
        res2.Should().Be(150);
        executions.Should().Be(1);
    }

    [Theory]
    [InlineData("InMemory")]
    [InlineData("Sqlite")]
    public async Task Mediator_ComplexObjectCommand_ExecutesAndReplaysPreservingProperties(string storeType)
    {
        IIdempotencyStore store;
        IDisposable? cleanup = null;

        if (storeType == "InMemory")
        {
            store = new InMemoryIdempotencyStore();
        }
        else
        {
            var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
            store = new SqliteIdempotencyStore(cs);
            cleanup = conn;
        }

        using var _ = cleanup;

        var key = new IdempotencyKey($"cqrs-obj-{storeType}-{Guid.NewGuid():N}");
        var tenantId = Guid.NewGuid();
        var command = new ShippingCommand(key, "TRACK-88912", "Tokyo, Japan", tenantId);

        var serializer = new SystemTextJsonIdempotencySerializer();
        var behavior = new IdempotencyPipelineBehavior<ShippingCommand, ShippingResult>(store, serializer, CreatePolicy());

        var fixedTimestamp = DateTimeOffset.UtcNow;
        var executions = 0;
        var next = new E2ENext<ShippingResult>(() =>
        {
            executions++;
            return ValueTask.FromResult(new ShippingResult("SHIP-771", "DISPATCHED", fixedTimestamp));
        });

        var res1 = await behavior.Handle(command, next, CancellationToken.None);
        res1.ShipmentId.Should().Be("SHIP-771");
        res1.Status.Should().Be("DISPATCHED");
        executions.Should().Be(1);

        var res2 = await behavior.Handle(command, next, CancellationToken.None);
        res2.ShipmentId.Should().Be("SHIP-771");
        res2.Status.Should().Be("DISPATCHED");
        executions.Should().Be(1);
    }

    [Fact]
    public async Task Mediator_TamperedPayload_ThrowsIdempotencyConflictException()
    {
        var store = new InMemoryIdempotencyStore();
        var key = new IdempotencyKey($"cqrs-tamper-{Guid.NewGuid():N}");
        var tenantId = Guid.NewGuid();

        var command1 = new InventoryCommand(key, "SKU-A", 10, tenantId);
        var command2 = new InventoryCommand(key, "SKU-A", 9999, tenantId); // Altered quantity

        var serializer = new SystemTextJsonIdempotencySerializer();
        var behavior = new IdempotencyPipelineBehavior<InventoryCommand, int>(store, serializer, CreatePolicy());

        var next1 = new E2ENext<int>(() => ValueTask.FromResult(10));
        var next2 = new E2ENext<int>(() => ValueTask.FromResult(9999));

        var res1 = await behavior.Handle(command1, next1, CancellationToken.None);
        res1.Should().Be(10);

        var act = async () => await behavior.Handle(command2, next2, CancellationToken.None);
        await act.Should().ThrowAsync<IdempotencyFingerprintMismatchException>();
    }

    [Fact]
    public async Task Mediator_HandlerFailure_PermitsSubsequentRetry()
    {
        var store = new InMemoryIdempotencyStore();
        var key = new IdempotencyKey($"cqrs-fail-{Guid.NewGuid():N}");
        var tenantId = Guid.NewGuid();
        var command = new StringCommand(key, "Retryable", tenantId);

        var serializer = new SystemTextJsonIdempotencySerializer();
        var behavior = new IdempotencyPipelineBehavior<StringCommand, string>(store, serializer, CreatePolicy());

        var attempts = 0;
        var next = new E2ENext<string>(() =>
        {
            attempts++;
            if (attempts == 1)
            {
                throw new InvalidOperationException("Simulated transient business failure");
            }
            return ValueTask.FromResult("RECOVERED");
        });

        // Attempt 1 fails
        var act = async () => await behavior.Handle(command, next, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>();
        attempts.Should().Be(1);

        // Attempt 2 succeeds
        var res2 = await behavior.Handle(command, next, CancellationToken.None);
        res2.Should().Be("RECOVERED");
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task Mediator_ConcurrentCommands_ThrowsConflictForLosingInvocation()
    {
        var store = new InMemoryIdempotencyStore();
        var key = new IdempotencyKey($"cqrs-conc-{Guid.NewGuid():N}");
        var tenantId = Guid.NewGuid();
        var command = new StringCommand(key, "Concurrent", tenantId);

        var serializer = new SystemTextJsonIdempotencySerializer();
        var behavior = new IdempotencyPipelineBehavior<StringCommand, string>(store, serializer, CreatePolicy());

        var inFlightTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var next = new E2ENext<string>(async () =>
        {
            inFlightTcs.TrySetResult();
            await releaseTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return "SUCCESS";
        });

        var task1 = Task.Run(async () => await behavior.Handle(command, next, CancellationToken.None));
        await inFlightTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var task2 = Task.Run(async () =>
        {
            try
            {
                return await behavior.Handle(command, next, CancellationToken.None);
            }
            finally
            {
                releaseTcs.TrySetResult();
            }
        });

        var outcomes = new List<string>();
        var conflictCaught = false;

        try
        {
            outcomes.Add(await task1);
        }
        catch (IdempotencyConflictException)
        {
            conflictCaught = true;
        }

        try
        {
            outcomes.Add(await task2);
        }
        catch (IdempotencyConflictException)
        {
            conflictCaught = true;
        }

        conflictCaught.Should().BeTrue("One concurrent command must receive IdempotencyConflictException");
        outcomes.Should().Contain("SUCCESS");
    }
}
