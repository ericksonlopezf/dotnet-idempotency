// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Idempotency.MySql.Tests;

/// <summary>
/// Regression tests verifying remediation of forensic audit findings in <see cref="MySqlIdempotencyStore"/>
/// (FND-SQL-001..005, FND-MYSQL-001).
/// </summary>
public sealed class ForensicAuditMySqlRegressionTests
{
    [Fact]
    public async Task SqlStatements_AvoidInsertIgnore_EnforceExpectedVersionStatusGuardAndZeroOrphanParams()
    {
        MySqlIdempotencyStore.StealLeaseSqlText.Should().Contain("concurrency_version = @ExpectedVersion");

        var executedCommands = new List<string>();
        using var conn = new TestDbConnection(onExecuteNonQuery: cmd =>
        {
            executedCommands.Add(cmd.CommandText);
            foreach (IDataParameter p in cmd.Parameters)
            {
                cmd.CommandText.Should().Contain(p.ParameterName, $"Bound parameter {p.ParameterName} must exist in MySQL SQL statement");
            }
            return 1;
        });

        await MySqlIdempotencyStore.TryAcquireCoreAsync(
            conn, null, Guid.NewGuid(), "orders", new IdempotencyKey("k-1"), "fp-1", TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));

        await MySqlIdempotencyStore.MarkCompletedCoreAsync(
            conn, null, Guid.NewGuid(), "orders", new IdempotencyKey("k-1"),
            Guid.NewGuid(), 1, 200, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty, TimeSpan.FromHours(1), default);

        await MySqlIdempotencyStore.CleanupExpiredRecordsCoreAsync(conn, null, DateTimeOffset.UtcNow, 50);

        executedCommands[0].Should().NotContain("INSERT IGNORE", "INSERT IGNORE silently masks data truncation and constraint errors");
        executedCommands[1].Should().Contain("status = 1");
        executedCommands[2].Should().Contain("status <> 1 OR lease_expires_at_utc < UTC_TIMESTAMP(6)");
    }

    [Fact]
    public async Task TryAcquireCoreAsync_WhenInsertThrowsNonDuplicateDbException_PropagatesInsteadOfSwallowing()
    {
        using var conn = new TestDbConnection(
            onExecuteNonQuery: _ => throw new NonDuplicateMySqlDbException("Table 'test.idempotency_records' doesn't exist"));

        var act = () => MySqlIdempotencyStore.TryAcquireCoreAsync(
            conn, null, Guid.NewGuid(), "orders", new IdempotencyKey("k-missing"), "fp-1", TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));

        await act.Should().ThrowAsync<NonDuplicateMySqlDbException>();
    }

    private sealed class NonDuplicateMySqlDbException(string message) : System.Data.Common.DbException(message);
}
