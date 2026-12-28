// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.E2ETests.Tier1_Smoke;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Mediator;
using EricksonLopez.Idempotency.Testing;
using EricksonLopez.Mediator;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier4_RealWorldScenarios;

public sealed record ProcessEnterpriseOrderCommand<TDetails, TPaymentInfo>(
    IdempotencyKey IdempotencyKey,
    TDetails OrderDetails,
    TPaymentInfo PaymentInfo,
    Guid TenantId,
    string? AuthenticatedSubject = null) : IIdempotentRequest;

public sealed record OrderLineItem(string Sku, int Quantity, decimal UnitPrice);
public sealed record ComplexOrderDetails(string CustomerId, List<OrderLineItem> Lines, string ShippingAddress);
public sealed record CreditCardPaymentInfo(string CardNumberMasked, string AuthorizationCode, decimal TotalAmount);

public sealed record EnterpriseOrderResult(
    string OrderConfirmationNumber,
    string Status,
    decimal TotalCharged,
    DateTimeOffset ProcessedAtUtc);

public sealed class Scenario6_DistributedCqrsMediatorOrderProcessingTests
{
    private readonly InMemoryIdempotencyStore _store = new();
    private readonly SystemTextJsonIdempotencySerializer _serializer = new();

    [Fact]
    public async Task DistributedCqrs_ComplexGenericCommandExceeding64Chars_ProcessedAndCached()
    {
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey($"cqrs-{Guid.NewGuid():N}");

        var lines = new List<OrderLineItem>
        {
            new("PROD-SERVER-1U", 2, 1499.00m),
            new("PROD-ROUTER-10G", 1, 799.00m)
        };
        var details = new ComplexOrderDetails("CORP-90021", lines, "100 Enterprise Way, Silicon Valley, CA");
        var payment = new CreditCardPaymentInfo("************4242", "AUTH-99281", 3797.00m);

        var command = new ProcessEnterpriseOrderCommand<ComplexOrderDetails, CreditCardPaymentInfo>(
            key, details, payment, tenantId, "user-admin-1");

        var policy = new DefaultIdempotencyPolicy(new IdempotencyOptions
        {
            DefaultLeaseDuration = TimeSpan.FromMinutes(2),
            DefaultRetentionDuration = TimeSpan.FromDays(30)
        });

        var behavior = new IdempotencyPipelineBehavior<
            ProcessEnterpriseOrderCommand<ComplexOrderDetails, CreditCardPaymentInfo>,
            EnterpriseOrderResult>(_store, _serializer, policy);

        var businessLogicExecutions = 0;
        var next = new E2ENext<EnterpriseOrderResult>(() =>
        {
            businessLogicExecutions++;
            return ValueTask.FromResult(new EnterpriseOrderResult(
                "ENT-CONF-88201",
                "CONFIRMED_AND_BILLED",
                3797.00m,
                DateTimeOffset.UtcNow));
        });

        // Act 1: Initial CQRS command execution
        var result1 = await behavior.Handle(command, next, CancellationToken.None);

        result1.Should().NotBeNull();
        result1.OrderConfirmationNumber.Should().Be("ENT-CONF-88201");
        result1.TotalCharged.Should().Be(3797.00m);
        businessLogicExecutions.Should().Be(1);

        // Act 2: Replay CQRS command with same key and payload
        var result2 = await behavior.Handle(command, next, CancellationToken.None);

        result2.Should().NotBeNull();
        result2.OrderConfirmationNumber.Should().Be("ENT-CONF-88201");
        result2.TotalCharged.Should().Be(3797.00m);
        businessLogicExecutions.Should().Be(1, "Mediator CQRS handler must NOT re-execute on duplicate command dispatch");
    }

    [Fact]
    public async Task DistributedCqrs_TamperedPayloadWithSameKey_ThrowsFingerprintMismatch()
    {
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey($"cqrs-tamper-{Guid.NewGuid():N}");

        var details1 = new ComplexOrderDetails("CORP-101", new List<OrderLineItem> { new("SKU-1", 1, 100m) }, "Addr 1");
        var details2 = new ComplexOrderDetails("CORP-101", new List<OrderLineItem> { new("SKU-1", 10, 1000m) }, "Addr 1");
        var payment = new CreditCardPaymentInfo("****1111", "AUTH-1", 100m);

        var cmd1 = new ProcessEnterpriseOrderCommand<ComplexOrderDetails, CreditCardPaymentInfo>(key, details1, payment, tenantId);
        var cmd2 = new ProcessEnterpriseOrderCommand<ComplexOrderDetails, CreditCardPaymentInfo>(key, details2, payment, tenantId);

        var policy = new DefaultIdempotencyPolicy(new IdempotencyOptions());
        var behavior = new IdempotencyPipelineBehavior<
            ProcessEnterpriseOrderCommand<ComplexOrderDetails, CreditCardPaymentInfo>,
            EnterpriseOrderResult>(_store, _serializer, policy);

        var next = new E2ENext<EnterpriseOrderResult>(() =>
            ValueTask.FromResult(new EnterpriseOrderResult("ORD-1", "OK", 100m, DateTimeOffset.UtcNow)));

        // Command 1 executes
        await behavior.Handle(cmd1, next, CancellationToken.None);

        // Command 2 with altered details throws IdempotencyFingerprintMismatchException
        var act = async () => await behavior.Handle(cmd2, next, CancellationToken.None);
        await act.Should().ThrowAsync<IdempotencyFingerprintMismatchException>();
    }

    [Fact]
    public async Task DistributedCqrs_ConcurrentCommandDispatch_RejectsWithConflict()
    {
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey($"cqrs-concurrency-{Guid.NewGuid():N}");

        var details = new ComplexOrderDetails("CORP-303", new List<OrderLineItem>(), "Addr");
        var payment = new CreditCardPaymentInfo("****9999", "AUTH-9", 50m);
        var command = new ProcessEnterpriseOrderCommand<ComplexOrderDetails, CreditCardPaymentInfo>(key, details, payment, tenantId);

        var policy = new DefaultIdempotencyPolicy(new IdempotencyOptions());
        var behavior = new IdempotencyPipelineBehavior<
            ProcessEnterpriseOrderCommand<ComplexOrderDetails, CreditCardPaymentInfo>,
            EnterpriseOrderResult>(_store, _serializer, policy);

        var inFlightSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var next = new E2ENext<EnterpriseOrderResult>(async () =>
        {
            inFlightSignal.TrySetResult();
            await releaseSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return new EnterpriseOrderResult("ORD-CONC", "OK", 50m, DateTimeOffset.UtcNow);
        });

        var task1 = Task.Run(async () => await behavior.Handle(command, next, CancellationToken.None));
        await inFlightSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var task2 = Task.Run(async () =>
        {
            try
            {
                return await behavior.Handle(command, next, CancellationToken.None);
            }
            finally
            {
                releaseSignal.TrySetResult();
            }
        });

        var act2 = async () => await task2;
        await act2.Should().ThrowAsync<IdempotencyConflictException>();

        var result1 = await task1;
        result1.OrderConfirmationNumber.Should().Be("ORD-CONC");
    }
}
