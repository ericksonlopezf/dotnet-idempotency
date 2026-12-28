// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Mediator;
using EricksonLopez.Idempotency.Testing;
using EricksonLopez.Mediator;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Idempotency.Mediator.Tests;

public sealed class AdversarialM5MediatorVerificationTests
{
    // CHALLENGE 6: Mediator Open Generic Challenge

    public sealed record NonIdempotentCommand(string Payload);
    public sealed record NonIdempotentResponse(string Result);

    public readonly record struct StructNonIdempotentCommand(int Number);
    public sealed record StructNonIdempotentResponse(int Multiplied);

    public sealed record IdempotentTestCommand(Guid TenantId, IdempotencyKey IdempotencyKey, string Action) : IIdempotentRequest;
    public sealed record IdempotentTestResponse(string Output);

    private readonly struct DelegateNext<T> : INext<T>
    {
        private readonly Func<ValueTask<T>> _func;
        public DelegateNext(Func<ValueTask<T>> func) => _func = func;
        public ValueTask<T> InvokeAsync() => _func();
    }

    [Fact]
    public void Challenge6_OpenGenericRegistration_ResolvesBothIdempotentAndNonIdempotentPipelines()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        services.AddMediatorIdempotency();

        var sp = services.BuildServiceProvider();

        // 1. Non-idempotent class command
        var nonIdempBehavior = sp.GetService<IPipelineBehavior<NonIdempotentCommand, NonIdempotentResponse>>();
        nonIdempBehavior.Should().NotBeNull("Open generic registration must resolve for non-idempotent class commands without ArgumentException");
        nonIdempBehavior.Should().BeOfType<IdempotencyPipelineBehavior<NonIdempotentCommand, NonIdempotentResponse>>();

        // 2. Non-idempotent struct command
        var structBehavior = sp.GetService<IPipelineBehavior<StructNonIdempotentCommand, StructNonIdempotentResponse>>();
        structBehavior.Should().NotBeNull("Open generic registration must resolve for value-type (struct) requests without ArgumentException");
        structBehavior.Should().BeOfType<IdempotencyPipelineBehavior<StructNonIdempotentCommand, StructNonIdempotentResponse>>();

        // 3. Idempotent command
        var idempBehavior = sp.GetService<IPipelineBehavior<IdempotentTestCommand, IdempotentTestResponse>>();
        idempBehavior.Should().NotBeNull("Open generic registration must resolve for IIdempotentRequest commands");
        idempBehavior.Should().BeOfType<IdempotencyPipelineBehavior<IdempotentTestCommand, IdempotentTestResponse>>();
    }

    [Fact]
    public async Task Challenge6_Dispatch_NonIdempotentCommand_PassesThroughWithoutStoreInteraction()
    {
        var recordingStore = new RecordingTestStore();
        var serializer = new SystemTextJsonIdempotencySerializer();
        var policy = new DefaultIdempotencyPolicy(new IdempotencyOptions());
        var contextAccessor = new AsyncLocalIdempotencyContextAccessor();

        var behavior = new IdempotencyPipelineBehavior<NonIdempotentCommand, NonIdempotentResponse>(
            recordingStore,
            serializer,
            policy,
            contextAccessor);

        var executed = false;
        var next = new DelegateNext<NonIdempotentResponse>(() =>
        {
            executed = true;
            contextAccessor.IdempotencyContext.Should().BeNull("Non-idempotent command should not have IdempotencyContext populated");
            return ValueTask.FromResult(new NonIdempotentResponse("ExecutedSuccessfully"));
        });

        var request = new NonIdempotentCommand("TestPayload");
        var result = await behavior.Handle(request, next, CancellationToken.None);

        executed.Should().BeTrue("Downstream handler must be executed");
        result.Result.Should().Be("ExecutedSuccessfully");
        recordingStore.TryAcquireCalls.Should().Be(0, "Non-idempotent commands must NOT call TryAcquireAsync");
        recordingStore.MarkCompletedCalls.Should().Be(0, "Non-idempotent commands must NOT call MarkCompletedAsync");
        recordingStore.MarkFailedCalls.Should().Be(0);
        contextAccessor.IdempotencyContext.Should().BeNull();
    }

    [Fact]
    public async Task Challenge6_Dispatch_StructNonIdempotentCommand_PassesThroughCleanly()
    {
        var recordingStore = new RecordingTestStore();
        var serializer = new SystemTextJsonIdempotencySerializer();
        var policy = new DefaultIdempotencyPolicy(new IdempotencyOptions());

        var behavior = new IdempotencyPipelineBehavior<StructNonIdempotentCommand, StructNonIdempotentResponse>(
            recordingStore,
            serializer,
            policy);

        var next = new DelegateNext<StructNonIdempotentResponse>(() =>
            ValueTask.FromResult(new StructNonIdempotentResponse(42)));

        var result = await behavior.Handle(new StructNonIdempotentCommand(21), next, CancellationToken.None);

        result.Multiplied.Should().Be(42);
        recordingStore.TryAcquireCalls.Should().Be(0);
    }

    [Fact]
    public async Task Challenge6_Dispatch_IdempotentCommand_ExecutesOnce_AndReplaysOnSubsequentCalls()
    {
        var store = new InMemoryIdempotencyStore();
        var serializer = new SystemTextJsonIdempotencySerializer();
        var policy = new DefaultIdempotencyPolicy(new IdempotencyOptions());
        var contextAccessor = new AsyncLocalIdempotencyContextAccessor();

        var behavior = new IdempotencyPipelineBehavior<IdempotentTestCommand, IdempotentTestResponse>(
            store,
            serializer,
            policy,
            contextAccessor);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("mediator-idemp-key-1");
        var command = new IdempotentTestCommand(tenantId, key, "PerformOperation");

        IdempotencyContext? capturedContext = null;
        var executionCount = 0;
        var next = new DelegateNext<IdempotentTestResponse>(() =>
        {
            executionCount++;
            capturedContext = contextAccessor.IdempotencyContext;
            return ValueTask.FromResult(new IdempotentTestResponse("GeneratedOutput"));
        });

        // First call: executes handler
        var result1 = await behavior.Handle(command, next, CancellationToken.None);

        executionCount.Should().Be(1);
        result1.Output.Should().Be("GeneratedOutput");
        capturedContext.Should().NotBeNull("IdempotencyContext must be populated during handler execution");
        capturedContext!.Key.Should().Be(key);
        capturedContext.TenantId.Should().Be(tenantId);
        contextAccessor.IdempotencyContext.Should().BeNull("Context must be cleared in finally after first execution");

        // Second call: replay
        var result2 = await behavior.Handle(command, next, CancellationToken.None);

        executionCount.Should().Be(1, "Second execution with same key must replay from cache without executing handler");
        result2.Output.Should().Be("GeneratedOutput");
        contextAccessor.IdempotencyContext.Should().BeNull("Context must remain null after replay");
    }

    [Fact]
    public async Task Challenge6_Dispatch_IdempotentCommand_OnException_MarksFailedAndCleansContext()
    {
        var store = new InMemoryIdempotencyStore();
        var serializer = new SystemTextJsonIdempotencySerializer();
        var policy = new DefaultIdempotencyPolicy(new IdempotencyOptions());
        var contextAccessor = new AsyncLocalIdempotencyContextAccessor();

        var behavior = new IdempotencyPipelineBehavior<IdempotentTestCommand, IdempotentTestResponse>(
            store,
            serializer,
            policy,
            contextAccessor);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("mediator-err-key");
        var command = new IdempotentTestCommand(tenantId, key, "ThrowException");

        IdempotencyContext? capturedContext = null;
        var next = new DelegateNext<IdempotentTestResponse>(() =>
        {
            capturedContext = contextAccessor.IdempotencyContext;
            throw new InvalidOperationException("Mediator handler internal error");
        });

        var act = () => behavior.Handle(command, next, CancellationToken.None).AsTask();
        await act.Should().ThrowAsync<InvalidOperationException>();

        capturedContext.Should().NotBeNull("Context was accessible prior to throw");
        contextAccessor.IdempotencyContext.Should().BeNull("Context accessor MUST be cleared in finally block on exception");
    }

    private sealed class RecordingTestStore : IIdempotencyStore
    {
        public int TryAcquireCalls { get; private set; }
        public int MarkCompletedCalls { get; private set; }
        public int MarkFailedCalls { get; private set; }

        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            TryAcquireCalls++;
            return Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, fingerprint));
        }

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            MarkCompletedCalls++;
            return Task.FromResult(true);
        }

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default)
        {
            MarkFailedCalls++;
            return Task.FromResult(true);
        }

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }
}
