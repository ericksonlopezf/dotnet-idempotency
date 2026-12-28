// Copyright © Erickson Lopez. MIT License.
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier4_RealWorldScenarios;

public sealed record CheckoutRequest(string CustomerId, decimal TotalAmount, string PaymentMethod);
public sealed record CheckoutResponse(string OrderId, string Status, decimal ChargedAmount, DateTimeOffset Timestamp);

public sealed class Scenario1_EcommerceCheckoutWorkflowTests
{
    private readonly InMemoryIdempotencyStore _store = new();
    private readonly IdempotencyOptions _options = new();

    [Fact]
    public async Task CustomerClicksPayMultipleTimes_PaymentProcessedExactlyOnce()
    {
        // Scenario: Mobile user on a high-latency flaky cellular connection clicks "Pay Now" 3 times in rapid succession.
        // Idempotency key is generated on the client device.
        var idempotencyKey = $"checkout-{Guid.NewGuid():N}";
        var checkoutPayload = JsonSerializer.Serialize(new CheckoutRequest("cust-492", 299.95m, "credit_card"));

        var paymentGatewayCalls = 0;
        var inventoryReservations = 0;

        RequestDelegate checkoutHandler = async ctx =>
        {
            // Simulate payment processing
            Interlocked.Increment(ref paymentGatewayCalls);
            Interlocked.Increment(ref inventoryReservations);

            ctx.Response.StatusCode = StatusCodes.Status201Created;
            ctx.Response.ContentType = "application/json";

            var responseObj = new CheckoutResponse("ORD-98421", "PAID", 299.95m, DateTimeOffset.UtcNow);
            await ctx.Response.WriteAsync(JsonSerializer.Serialize(responseObj));
        };

        // First click (Process)
        var response1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            _options,
            idempotencyKey,
            path: "/checkout/orders",
            body: checkoutPayload,
            downstream: checkoutHandler);

        response1.StatusCode.Should().Be(StatusCodes.Status201Created);
        response1.Headers.Should().NotContainKey("X-Idempotency-Replayed");

        // Second click (Rapid replay due to button re-click)
        var response2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            _options,
            idempotencyKey,
            path: "/checkout/orders",
            body: checkoutPayload,
            downstream: checkoutHandler);

        response2.StatusCode.Should().Be(StatusCodes.Status201Created);
        response2.Headers.Should().ContainKey("X-Idempotency-Replayed");
        response2.BodyString.Should().Be(response1.BodyString);

        // Third click (Network retry after client-side timeout)
        var response3 = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            _options,
            idempotencyKey,
            path: "/checkout/orders",
            body: checkoutPayload,
            downstream: checkoutHandler);

        response3.StatusCode.Should().Be(StatusCodes.Status201Created);
        response3.Headers.Should().ContainKey("X-Idempotency-Replayed");
        response3.BodyString.Should().Be(response1.BodyString);

        // Crucial invariant: Gateway was invoked exactly ONCE, inventory reserved ONCE
        paymentGatewayCalls.Should().Be(1, "Payment gateway must never be charged more than once");
        inventoryReservations.Should().Be(1, "Inventory reservation must not be duplicated");
    }

    [Fact]
    public async Task ConcurrentPaymentWebhookAndCustomerRetry_ReplaysIdenticalReceipt()
    {
        // Scenario: Customer retries request while external payment provider webhook simultaneously posts with same transaction key
        var idempotencyKey = $"checkout-webhook-{Guid.NewGuid():N}";
        var checkoutPayload = JsonSerializer.Serialize(new CheckoutRequest("cust-781", 150.00m, "paypal"));

        var executions = 0;
        RequestDelegate checkoutHandler = async ctx =>
        {
            Interlocked.Increment(ref executions);
            ctx.Response.StatusCode = StatusCodes.Status201Created;
            var responseObj = new CheckoutResponse("ORD-55443", "PAID", 150.00m, DateTimeOffset.UtcNow);
            await ctx.Response.WriteAsync(JsonSerializer.Serialize(responseObj));
        };

        // Customer request initiates and completes
        var initial = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            _options,
            idempotencyKey,
            path: "/checkout/orders",
            body: checkoutPayload,
            downstream: checkoutHandler);

        initial.StatusCode.Should().Be(StatusCodes.Status201Created);

        // Webhook arrives with same key & payload
        var webhookResponse = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            _options,
            idempotencyKey,
            path: "/checkout/orders",
            body: checkoutPayload,
            downstream: checkoutHandler);

        webhookResponse.StatusCode.Should().Be(StatusCodes.Status201Created);
        webhookResponse.Headers.Should().ContainKey("X-Idempotency-Replayed");
        webhookResponse.BodyString.Should().Be(initial.BodyString);
        executions.Should().Be(1);
    }
}
