// Copyright © Erickson Lopez. MIT License.
using System;
using System.Data;
using System.Threading.Tasks;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Idempotency.SqlServer.Tests;

/// <summary>
/// Regression tests verifying remediation of forensic audit findings in <see cref="SqlServerIdempotencyStore"/>
/// (FND-MSSQL-001, FND-SQL-001..005).
/// </summary>
public sealed class ForensicAuditSqlServerRegressionTests
{
    [Fact]
    public void IdempotencyTransientException_TypeHierarchy_InheritsFromAbstractionsTransientException()
    {
        typeof(EricksonLopez.Idempotency.Exceptions.IdempotencyTransientException)
            .IsAssignableFrom(typeof(EricksonLopez.Idempotency.SqlServer.IdempotencyTransientException))
            .Should().BeTrue("SqlServer.IdempotencyTransientException must inherit from Abstractions.Exceptions.IdempotencyTransientException");
    }

    [Fact]
    public async Task CreateTableScript_EnforcesBinaryCollation_AndSqlContainsExpectedVersionAndStatusGuards()
    {
        SqlServerScripts.CreateTableScript.Should().Contain("COLLATE Latin1_General_100_BIN2");
        SqlServerIdempotencyStore.StealLeaseSqlText.Should().Contain("concurrency_version = @ExpectedVersion");

        string? markCompletedSql = null;
        using var conn = new TestDbConnection(onExecuteNonQuery: cmd =>
        {
            markCompletedSql = cmd.CommandText;
            return 1;
        });

        await SqlServerIdempotencyStore.MarkCompletedCoreAsync(
            conn, null, Guid.NewGuid(), "orders", new IdempotencyKey("k-1"),
            Guid.NewGuid(), 1, 200, new System.Collections.Generic.Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty, TimeSpan.FromHours(1));

        markCompletedSql.Should().Contain("status = 1");
    }

    [Fact]
    public async Task TryAcquireCoreAsync_WhenInsertThrowsNonUniqueDbException_PropagatesInsteadOfSwallowing()
    {
        using var conn = new TestDbConnection(
            onExecuteNonQuery: _ => throw new TestDbException("Invalid object name 'idempotency_records'."));

        var act = () => SqlServerIdempotencyStore.TryAcquireCoreAsync(
            conn,
            null,
            Guid.NewGuid(),
            "orders",
            new IdempotencyKey("k-missing-table"),
            "fp-1",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(1));

        await act.Should().ThrowAsync<TestDbException>();
    }

    [Fact]
    public async Task TryAcquireCoreAsync_With30DayLease_BindsZeroOrphanParametersAndAvoidsIntMillisecondOverflow()
    {
        using var conn = new TestDbConnection(
            onExecuteNonQuery: cmd =>
            {
                foreach (IDataParameter p in cmd.Parameters)
                {
                    cmd.CommandText.Should().Contain(p.ParameterName, $"Bound parameter {p.ParameterName} must exist in SQL Server statement");
                }
                return 1;
            });

        var result = await SqlServerIdempotencyStore.TryAcquireCoreAsync(
            conn,
            null,
            Guid.NewGuid(),
            "orders",
            new IdempotencyKey("k-long-lease"),
            "fp-1",
            leaseDuration: TimeSpan.FromDays(30),
            retentionDuration: TimeSpan.FromDays(60));

        result.Status.Should().Be(ClaimResultStatus.AcquiredNew);
    }
}
