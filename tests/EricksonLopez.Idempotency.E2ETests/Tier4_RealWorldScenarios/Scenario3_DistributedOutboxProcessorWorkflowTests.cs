// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Sqlite;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier4_RealWorldScenarios;

public sealed class Scenario3_DistributedOutboxProcessorWorkflowTests
{
    private static readonly string[] BrokerMessageIdHeader = ["msg-12345"];

    [Fact]
    public async Task MultiWorkerOutboxProcessor_WorkerCrashes_LeaseStolenAndProcessedEffectivelyOnce()
    {
        // Setup: Shared multi-connection SQLite database simulating distributed shared database
        var (connectionString, masterConn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = masterConn;

        // Three distinct worker instances connecting to shared database
        var workerA = new SqliteIdempotencyStore(connectionString);
        var workerB = new SqliteIdempotencyStore(connectionString);
        var workerC = new SqliteIdempotencyStore(connectionString);

        var tenantId = Guid.NewGuid();
        var outboxMessageKey = new IdempotencyKey("outbox-event-order-created-991");
        var messageFingerprint = "fp-event-order-created-991";

        // Step 1: Worker A claims the message with a 500ms lease to begin processing
        var claimA = await workerA.TryAcquireAsync(
            tenantId,
            "outbox-publisher",
            outboxMessageKey,
            messageFingerprint,
            TimeSpan.FromMilliseconds(500),
            TimeSpan.FromDays(7));

        claimA.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        claimA.ConcurrencyVersion.Should().Be(1);

        // Step 2: Workers B and C immediately attempt to process same outbox message while Worker A's lease is active
        var claimB_Initial = await workerB.TryAcquireAsync(
            tenantId,
            "outbox-publisher",
            outboxMessageKey,
            messageFingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7));

        var claimC_Initial = await workerC.TryAcquireAsync(
            tenantId,
            "outbox-publisher",
            outboxMessageKey,
            messageFingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7));

        claimB_Initial.Status.Should().Be(ClaimResultStatus.InFlightConflict);
        claimC_Initial.Status.Should().Be(ClaimResultStatus.InFlightConflict);

        // Step 3: Worker A simulates a crash/unhandled timeout and fails to mark completed within 500ms.
        // Wait 700ms for Worker A's lease to cleanly expire.
        await Task.Delay(700);

        // Step 4: Worker B retries outbox polling. Since Worker A's lease expired, Worker B steals the stale lease
        var claimB_Steal = await workerB.TryAcquireAsync(
            tenantId,
            "outbox-publisher",
            outboxMessageKey,
            messageFingerprint,
            TimeSpan.FromMinutes(2),
            TimeSpan.FromDays(7));

        claimB_Steal.Status.Should().Be(ClaimResultStatus.AcquiredStale);
        claimB_Steal.ConcurrencyVersion.Should().BeGreaterThan(claimA.ConcurrencyVersion!.Value);
        claimB_Steal.OwnerToken!.Value.Should().NotBe(claimA.OwnerToken!.Value);

        // Step 5: Worker B finishes publishing message to broker and marks completed
        var workerBCompleted = await workerB.MarkCompletedAsync(
            tenantId,
            "outbox-publisher",
            outboxMessageKey,
            claimB_Steal.OwnerToken!.Value,
            claimB_Steal.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]> { ["X-Broker-MessageId"] = BrokerMessageIdHeader },
            Encoding.UTF8.GetBytes("{\"published\":true}"),
            TimeSpan.FromDays(7));

        workerBCompleted.Should().BeTrue("Worker B must successfully complete the stolen outbox record");

        // Step 6: Worker A wakes up from crash/partition and tries to commit its stale lease
        var workerAStaleCommit = await workerA.MarkCompletedAsync(
            tenantId,
            "outbox-publisher",
            outboxMessageKey,
            claimA.OwnerToken!.Value,
            claimA.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            Encoding.UTF8.GetBytes("{\"published\":true}"),
            TimeSpan.FromDays(7));

        workerAStaleCommit.Should().BeFalse("Worker A must be rejected because its lease expired and was stolen by Worker B");

        // Step 7: Worker C checks message status -> receives CompletedReplay
        var claimC_Final = await workerC.TryAcquireAsync(
            tenantId,
            "outbox-publisher",
            outboxMessageKey,
            messageFingerprint,
            TimeSpan.FromMinutes(2),
            TimeSpan.FromDays(7));

        claimC_Final.Status.Should().Be(ClaimResultStatus.CompletedReplay);
        claimC_Final.CachedResponse!.Headers.Should().ContainKey("X-Broker-MessageId");
        claimC_Final.CachedResponse.Headers["X-Broker-MessageId"].Should().Contain("msg-12345");
    }
}
