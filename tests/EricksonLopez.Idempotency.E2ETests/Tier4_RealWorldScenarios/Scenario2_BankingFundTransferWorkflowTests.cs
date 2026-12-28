// Copyright © Erickson Lopez. MIT License.
using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier4_RealWorldScenarios;

public sealed record TransferRequest(string FromAccount, string ToAccount, decimal Amount);
public sealed record TransferReceipt(string TransactionId, string FromAccount, string ToAccount, decimal Amount, decimal RemainingBalance);

public sealed class Scenario2_BankingFundTransferWorkflowTests
{
    private readonly InMemoryIdempotencyStore _store = new();
    private readonly IdempotencyOptions _options = new();

    [Fact]
    public async Task ConcurrentTransferRequests_AccountDebitedExactlyOnce_NoDoubleSpending()
    {
        // Account balance state
        decimal accountBalance = 1000.00m;
        var transferAmount = 400.00m;
        var idempotencyKey = $"tx-transfer-{Guid.NewGuid():N}";

        var transferPayload = JsonSerializer.Serialize(new TransferRequest("ACC-1001", "ACC-2002", transferAmount));
        var debitOperations = 0;
        var inFlightEvent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTask1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        RequestDelegate transferHandler = async ctx =>
        {
            // Debit logic
            Interlocked.Increment(ref debitOperations);
            accountBalance -= transferAmount;

            // Signal that transfer 1 is actively processing
            inFlightEvent.TrySetResult();
            await releaseTask1.Task.WaitAsync(TimeSpan.FromSeconds(5)); // Keep lease in-flight until task 2 attempts

            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/json";

            var receipt = new TransferReceipt("TX-998877", "ACC-1001", "ACC-2002", transferAmount, accountBalance);
            await ctx.Response.WriteAsync(JsonSerializer.Serialize(receipt));
        };

        // Task 1 starts and acquires the key
        var task1 = Task.Run(() => HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store, _options, idempotencyKey, path: "/transfers", body: transferPayload, downstream: transferHandler));

        // Wait until task 1 has acquired the lease and entered processing (defensive 5-second timeout)
        await inFlightEvent.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Task 2 arrives concurrently while task 1 is in-flight
        var task2 = Task.Run(async () =>
        {
            try
            {
                return await HttpPipelineHarness.ExecuteMiddlewareAsync(
                    _store, _options, idempotencyKey, path: "/transfers", body: transferPayload, downstream: transferHandler);
            }
            finally
            {
                releaseTask1.TrySetResult();
            }
        });

        var responses = await Task.WhenAll(task1, task2);

        // One request must succeed with 200 OK, the other must receive 409 Conflict (InFlightConflict)
        var successResponse = responses.FirstOrDefault(r => r.StatusCode == StatusCodes.Status200OK);
        var conflictResponse = responses.FirstOrDefault(r => r.StatusCode == StatusCodes.Status409Conflict);

        successResponse.Should().NotBeNull("One of the concurrent transfer requests must succeed");
        conflictResponse.Should().NotBeNull("The competing concurrent transfer request must be rejected with 409 Conflict");

        // CRITICAL INVARIANT: Exactly one debit operation occurred!
        debitOperations.Should().Be(1, "Account must never suffer double-spend from concurrent duplicate requests");
        accountBalance.Should().Be(600.00m, "Balance must be exactly $600 after single $400 debit from $1000");

        // Subsequent query with same key returns the exact cached receipt
        var retryResponse = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store, _options, idempotencyKey, path: "/transfers", body: transferPayload, downstream: transferHandler);

        retryResponse.StatusCode.Should().Be(StatusCodes.Status200OK);
        retryResponse.Headers.Should().ContainKey("X-Idempotency-Replayed");
        var receiptParsed = JsonSerializer.Deserialize<TransferReceipt>(retryResponse.BodyString);
        receiptParsed.Should().NotBeNull();
        receiptParsed!.RemainingBalance.Should().Be(600.00m);
    }
}
