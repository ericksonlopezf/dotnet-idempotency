// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Idempotency.PostgreSql.Tests;

/// <summary>
/// Regression tests verifying remediation of forensic audit findings in <see cref="PostgreSqlIdempotencyStore"/>
/// (FND-SQL-001..005).
/// </summary>
public sealed class ForensicAuditPostgreSqlRegressionTests
{
    [Fact]
    public async Task SqlStatements_PostgreSqlStore_ContainExpectedGuardsAndSafeCleanup()
    {
        PostgreSqlIdempotencyStore.StealLeaseSqlText.Should().Contain("concurrency_version = @ExpectedVersion");

        var executedSql = new List<string>();
        using var conn = new TestDbConnection(onExecuteNonQuery: cmd =>
        {
            executedSql.Add(cmd.CommandText);
            return 1;
        });

        await PostgreSqlIdempotencyStore.MarkCompletedCoreAsync(
            conn, null, Guid.NewGuid(), "orders", new IdempotencyKey("k-1"),
            Guid.NewGuid(), 1, 200, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty, TimeSpan.FromHours(1));

        await PostgreSqlIdempotencyStore.CleanupExpiredRecordsCoreAsync(conn, null, DateTimeOffset.UtcNow, 100);

        executedSql[0].Should().Contain("status = 1");
        executedSql[1].Should().Contain("status <> 1 OR lease_expires_at_utc < clock_timestamp()");
    }

    [Fact]
    public async Task TryAcquireCoreAsync_WhenInsertThrowsNonTransientDbException_PropagatesInsteadOfSwallowing()
    {
        using var conn = new TestDbConnection(
            onExecuteNonQuery: _ => throw new NonTransientPgDbException("42501: new row violates row-level security policy"));

        var act = () => PostgreSqlIdempotencyStore.TryAcquireCoreAsync(
            conn,
            null,
            Guid.NewGuid(),
            "orders",
            new IdempotencyKey("k-rls-denied"),
            "fp-1",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(1));

        await act.Should().ThrowAsync<NonTransientPgDbException>();
    }

    [Fact]
    public async Task TryAcquireCoreAsync_BindsZeroOrphanParameters_AndUsesServerUtcNowForClockSkewImmunity()
    {
        var serverNow = DateTimeOffset.UtcNow.AddMinutes(-10); // Server clock is 10 min behind client clock!
        var expiredOnServerRow = new Dictionary<string, object?>
        {
            ["Id"] = Guid.NewGuid(),
            ["TenantId"] = Guid.NewGuid(),
            ["Scope"] = "orders",
            ["IdempotencyKey"] = "k-skew",
            ["Fingerprint"] = "fp-skew",
            ["Status"] = (byte)1,
            ["OwnerToken"] = Guid.NewGuid(),
            ["ConcurrencyVersion"] = 3,
            ["ResponseStatusCode"] = DBNull.Value,
            ["ResponseHeaders"] = DBNull.Value,
            ["ResponseBody"] = DBNull.Value,
            ["CreatedAtUtc"] = serverNow.AddMinutes(-5),
            ["LeaseExpiresAtUtc"] = serverNow.AddMinutes(2), // Active on server (+2m relative to serverNow), even though < client DateTimeOffset.UtcNow!
            ["CompletedAtUtc"] = DBNull.Value,
            ["RetentionExpiresAtUtc"] = serverNow.AddHours(1),
            ["ServerUtcNow"] = serverNow
        };

        using var conn = new TestDbConnection(
            onExecuteNonQuery: cmd =>
            {
                foreach (IDataParameter p in cmd.Parameters)
                {
                    cmd.CommandText.Should().Contain(p.ParameterName, $"Bound parameter {p.ParameterName} must exist in PostgreSQL SQL statement");
                }
                return 0;
            },
            onExecuteReader: _ => new TestDbDataReader([expiredOnServerRow]),
            onExecuteScalar: _ => 4);

        var result = await PostgreSqlIdempotencyStore.TryAcquireCoreAsync(
            conn,
            null,
            Guid.NewGuid(),
            "orders",
            new IdempotencyKey("k-skew"),
            "fp-skew",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(1));

        result.Status.Should().Be(ClaimResultStatus.InFlightConflict, "ServerUtcNow must be authoritative over skewed client DateTimeOffset.UtcNow");
    }

    private sealed class NonTransientPgDbException(string message) : System.Data.Common.DbException(message);
}
