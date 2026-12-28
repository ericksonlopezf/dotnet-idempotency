// Copyright © Erickson Lopez. MIT License.
using System;
using System.Data.Common;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.PostgreSql;
using Xunit;

namespace EricksonLopez.Idempotency.PostgreSql.Tests;

/// <summary>
/// Regression tests verifying FINDING-CHAOS-003:
/// PostgreSQL 40P01 Deadlock handling in PostgreSqlIdempotencyStore.
/// </summary>
public sealed class EmpiricalPostgreSqlDeadlockChallengeTests
{
    private sealed class TestDbException : DbException
    {
        public TestDbException(string message) : base(message) { }
    }

    [Fact]
    public async Task FINDING_CHAOS_003_PostgreSqlDeadlock40P01_ThrowsIdempotencyTransientException()
    {
        // ARRANGE:
        // Simulate PostgreSQL deadlock error 40P01 (deadlock_detected) thrown during INSERT
        var pgDeadlockException = new TestDbException("40P01: deadlock detected on relation idempotency_records");

        using var connection = new TestDbConnection(
            onExecuteNonQuery: _ => throw pgDeadlockException);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("pg-deadlock-key");

        // ACT:
        var act = async () => await PostgreSqlIdempotencyStore.TryAcquireCoreAsync(
            connection,
            transaction: null,
            tenantId,
            "/api/v1/payments",
            key,
            "fp-pg-deadlock",
            TimeSpan.FromMinutes(1),
            TimeSpan.FromDays(7));

        // ASSERTION:
        // Remediation verified: The deadlock exception is mapped to a retryable IdempotencyTransientException.
        var ex = await act.Should().ThrowAsync<IdempotencyTransientException>();
        ex.Which.InnerException.Should().BeSameAs(pgDeadlockException);
    }
}
