// Copyright © Erickson Lopez. MIT License.
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Mediator;
using EricksonLopez.Idempotency.Testing;
using EricksonLopez.Mediator;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Idempotency.Mediator.Tests;

public sealed class FindingEco005MediatorOpenGenericTests
{
    private sealed record NonIdempotentCommand(string Data);

    private readonly struct TestNext<T> : INext<T>
    {
        private readonly Func<ValueTask<T>> _func;
        public TestNext(Func<ValueTask<T>> func) => _func = func;
        public ValueTask<T> InvokeAsync() => _func();
    }

    [Fact]
    public void AddMediatorIdempotency_ServiceCollection_RegistersOpenGenericPipelineBehavior()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        services.AddMediatorIdempotency();

        var registration = services.FirstOrDefault(sd =>
            sd.ServiceType == typeof(IPipelineBehavior<,>) &&
            sd.ImplementationType == typeof(IdempotencyPipelineBehavior<,>));

        registration.Should().NotBeNull("AddMediatorIdempotency must register open generic IPipelineBehavior<,>");
    }

    [Fact]
    public async Task Handle_NonIdempotentRequest_BypassesIdempotencyCleanlyWithoutException()
    {
        var store = new InMemoryIdempotencyStore();
        var serializer = new SystemTextJsonIdempotencySerializer();
        var policy = new DefaultIdempotencyPolicy(new IdempotencyOptions());

        var behavior = new IdempotencyPipelineBehavior<NonIdempotentCommand, string>(store, serializer, policy);
        var request = new NonIdempotentCommand("RawData");

        var executed = false;
        var next = new TestNext<string>(() =>
        {
            executed = true;
            return ValueTask.FromResult($"Processed: {request.Data}");
        });

        var result = await behavior.Handle(request, next, CancellationToken.None);

        executed.Should().BeTrue("Non-idempotent request must pass directly to next delegate");
        result.Should().Be("Processed: RawData");
    }
}
