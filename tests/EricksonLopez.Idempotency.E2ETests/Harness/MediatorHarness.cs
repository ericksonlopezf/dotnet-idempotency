// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Idempotency.Mediator;
using EricksonLopez.Mediator;

namespace EricksonLopez.Idempotency.E2ETests.Harness;

public sealed record E2EOrderCommand(
    IdempotencyKey IdempotencyKey,
    string ItemId,
    decimal Price,
    Guid TenantId) : IIdempotentRequest;

public sealed record E2EOrderResult(
    string OrderId,
    string Status,
    decimal Total);

public readonly struct E2ENext<T> : INext<T>
{
    private readonly Func<ValueTask<T>> _func;

    public E2ENext(Func<ValueTask<T>> func) => _func = func;

    public ValueTask<T> InvokeAsync() => _func();
}

public static class MediatorHarness
{
    public static async Task<E2EOrderResult> ExecuteCommandAsync(
        IIdempotencyStore store,
        E2EOrderCommand command,
        Func<ValueTask<E2EOrderResult>> handler,
        IIdempotencyPolicy? policy = null,
        IIdempotencySerializer? serializer = null)
    {
        serializer ??= new SystemTextJsonIdempotencySerializer();
        policy ??= new DefaultIdempotencyPolicy(new IdempotencyOptions
        {
            DefaultLeaseDuration = TimeSpan.FromMinutes(2),
            DefaultRetentionDuration = TimeSpan.FromDays(7)
        });

        var behavior = new IdempotencyPipelineBehavior<E2EOrderCommand, E2EOrderResult>(store, serializer, policy);
        var next = new E2ENext<E2EOrderResult>(handler);

        return await behavior.Handle(command, next, CancellationToken.None);
    }
}
