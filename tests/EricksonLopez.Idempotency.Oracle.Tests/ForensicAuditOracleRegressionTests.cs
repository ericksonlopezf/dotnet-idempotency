// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Idempotency.Oracle.Tests;

/// <summary>
/// Regression tests verifying remediation of forensic audit findings in <see cref="OracleIdempotencyStore"/>
/// (FND-ORA-001, FND-SQL-001..005).
/// </summary>
public sealed class ForensicAuditOracleRegressionTests
{
    [Fact]
    public async Task AllFiveOracleDmlCommands_BindZeroOrphanParameters_EliminatingOra01036()
    {
        var existingRow = new Dictionary<string, object?>
        {
            ["Id"] = Guid.NewGuid().ToByteArray(),
            ["TenantId"] = Guid.NewGuid().ToByteArray(),
            ["Scope"] = "orders",
            ["IdempotencyKey"] = "k-ora",
            ["Fingerprint"] = "fp-ora",
            ["Status"] = (byte)3,
            ["OwnerToken"] = Guid.NewGuid().ToByteArray(),
            ["ConcurrencyVersion"] = 1,
            ["ResponseStatusCode"] = DBNull.Value,
            ["ResponseHeaders"] = DBNull.Value,
            ["ResponseBody"] = DBNull.Value,
            ["CreatedAtUtc"] = DateTimeOffset.UtcNow.AddMinutes(-2),
            ["LeaseExpiresAtUtc"] = DateTimeOffset.UtcNow.AddMinutes(-1),
            ["CompletedAtUtc"] = DBNull.Value,
            ["RetentionExpiresAtUtc"] = DateTimeOffset.UtcNow.AddHours(1)
        };

        var verifiedCommands = 0;
        using var conn = new TestDbConnection(
            onExecuteNonQuery: cmd =>
            {
                verifiedCommands++;
                cmd.CommandText.Should().NotContain("SYS_EXTRACT_UTC", "SYS_EXTRACT_UTC strips TIME ZONE metadata in Oracle");
                foreach (IDataParameter p in cmd.Parameters)
                {
                    cmd.CommandText.Should().Contain($":{p.ParameterName}",
                        $"Oracle ODP.NET throws ORA-01036 if parameter :{p.ParameterName} is bound without appearing in SQL:\n{cmd.CommandText}");
                }
                return cmd.CommandText.Contains("INSERT", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            },
            onExecuteReader: cmd =>
            {
                verifiedCommands++;
                foreach (IDataParameter p in cmd.Parameters)
                {
                    cmd.CommandText.Should().Contain($":{p.ParameterName}");
                }
                return new TestDbDataReader([existingRow]);
            });

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-ora");

        // Exercises INSERT, SELECT, and StealLease UPDATE
        var claim = await OracleIdempotencyStore.TryAcquireCoreAsync(
            conn, null, tenantId, "orders", key, "fp-ora", TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));
        claim.Status.Should().Be(ClaimResultStatus.AcquiredStale);

        // Exercises MarkCompleted UPDATE
        await OracleIdempotencyStore.MarkCompletedCoreAsync(
            conn, null, tenantId, "orders", key, claim.OwnerToken!.Value, 2, 200,
            new Dictionary<string, string[]>(), new byte[40_000], TimeSpan.FromHours(1), default);

        // Exercises MarkFailed UPDATE
        await OracleIdempotencyStore.MarkFailedCoreAsync(
            conn, null, tenantId, "orders", key, claim.OwnerToken.Value, 2, default);

        // Exercises Cleanup DELETE
        await OracleIdempotencyStore.CleanupExpiredRecordsCoreAsync(conn, null, DateTimeOffset.UtcNow, 100);

        verifiedCommands.Should().Be(6);
    }

    [Fact]
    public void CreateTableScript_OracleSchema_UsesCharSemanticsAndIndexes()
    {
        OracleScripts.CreateTableScript.Should().Contain("VARCHAR2(64 CHAR)");
        OracleScripts.CreateTableScript.Should().Contain("VARCHAR2(128 CHAR)");
        OracleScripts.CreateTableScript.Should().Contain("ix_idemp_rec_retention");
        OracleScripts.CreateTableScript.Should().Contain("ix_idemp_rec_stale_proc");
        OracleIdempotencyStore.StealLeaseSqlText.Should().Contain("concurrency_version = :ExpectedVersion");
    }

    [Fact]
    public async Task TryAcquireCoreAsync_WhenInsertThrowsOra01036OrOra00942_PropagatesInsteadOfReturningFakeConflict()
    {
        using var conn = new TestDbConnection(
            onExecuteNonQuery: _ => throw new TestDbException("ORA-00942: table or view does not exist"));

        var act = () => OracleIdempotencyStore.TryAcquireCoreAsync(
            conn, null, Guid.NewGuid(), "orders", new IdempotencyKey("k-ora-missing"), "fp-1", TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));

        await act.Should().ThrowAsync<TestDbException>();
    }
}
