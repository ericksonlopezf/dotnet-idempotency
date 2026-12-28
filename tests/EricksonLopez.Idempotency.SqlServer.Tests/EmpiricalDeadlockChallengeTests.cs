// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.SqlServer;
using Xunit;

namespace EricksonLopez.Idempotency.SqlServer.Tests;

/// <summary>
/// Regression tests verifying FINDING-CHAOS-003:
/// Database deadlock handling in SqlServerIdempotencyStore.
/// </summary>
public sealed class EmpiricalDeadlockChallengeTests
{
    [Fact]
    public async Task FINDING_CHAOS_003_SqlServerDeadlock1205_WithoutTransaction_ThrowsIdempotencyTransientException()
    {
        // ARRANGE:
        // When SQL Server detects a deadlock (Error 1205) on INSERT, the command is aborted and no row is inserted.
        var deadlockException = new TestDbException(
            "Transaction (Process ID 88) was deadlocked on lock resources with another process and has been chosen as the deadlock victim. Rerun the transaction. (Error 1205)");

        using var connection = new TestDbConnection(
            onExecuteNonQuery: _ => throw deadlockException,
            onExecuteReader: _ => new TestDbDataReader(new List<Dictionary<string, object?>>()));

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("deadlock-key-01");

        // ACT:
        var act = async () => await SqlServerIdempotencyStore.TryAcquireCoreAsync(
            connection,
            transaction: null,
            tenantId,
            "/api/v1/payments",
            key,
            "fp-deadlock-test",
            TimeSpan.FromMinutes(1),
            TimeSpan.FromDays(7));

        // ASSERTION:
        // Remediation verified: Deadlock 1205 is NOT swallowed, but thrown as IdempotencyTransientException.
        var ex = await act.Should().ThrowAsync<IdempotencyTransientException>();
        ex.Which.InnerException.Should().BeSameAs(deadlockException);
    }

    [Fact]
    public async Task FINDING_CHAOS_003_SqlServerDeadlock1205_WithAmbientTransaction_ThrowsTransientExceptionBeforeDoomedExecution()
    {
        var deadlockException = new TestDbException("Transaction was deadlocked on lock resources. (Error 1205)");

        var isTransactionDoomed = false;
        using var connection = new TestDbConnection(
            onExecuteNonQuery: _ =>
            {
                isTransactionDoomed = true;
                throw deadlockException;
            },
            onExecuteReader: _ =>
            {
                if (isTransactionDoomed)
                {
                    throw new InvalidOperationException("This SqlTransaction has completed; it is no longer usable.");
                }
                return new TestDbDataReader(new List<Dictionary<string, object?>>());
            });

        using var tx = connection.BeginTransaction();
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("deadlock-tx-key");

        // ACT:
        var act = async () => await SqlServerIdempotencyStore.TryAcquireCoreAsync(
            connection,
            tx,
            tenantId,
            "/api/v1/payments",
            key,
            "fp-deadlock-test",
            TimeSpan.FromMinutes(1),
            TimeSpan.FromDays(7));

        // ASSERTION:
        // Fast-fail with IdempotencyTransientException prevents execution on doomed transaction
        var ex = await act.Should().ThrowAsync<IdempotencyTransientException>();
        ex.Which.InnerException.Should().BeSameAs(deadlockException);
    }
}
