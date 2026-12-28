// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Idempotency.MariaDb.Tests;

/// <summary>
/// Regression tests verifying remediation of forensic audit findings in <see cref="MariaDbIdempotencyStore"/>
/// (FND-SQL-001..005, FND-MYSQL-001).
/// </summary>
public sealed class ForensicAuditMariaDbRegressionTests
{
    [Fact]
    public async Task SqlStatements_AvoidInsertIgnore_EnforceExpectedVersionStatusGuardAndZeroOrphanParams()
    {
        MariaDbIdempotencyStore.StealLeaseSqlText.Should().Contain("concurrency_version = @ExpectedVersion");

        var executedCommands = new List<string>();
        using var conn = new TestDbConnection(onExecuteNonQuery: cmd =>
        {
            executedCommands.Add(cmd.CommandText);
            foreach (IDataParameter p in cmd.Parameters)
            {
                cmd.CommandText.Should().Contain(p.ParameterName, $"Bound parameter {p.ParameterName} must exist in MariaDB SQL statement");
            }
            return 1;
        });

        await MariaDbIdempotencyStore.TryAcquireCoreAsync(
            conn, null, Guid.NewGuid(), "orders", new IdempotencyKey("k-1"), "fp-1", TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));

        await MariaDbIdempotencyStore.MarkCompletedCoreAsync(
            conn, null, Guid.NewGuid(), "orders", new IdempotencyKey("k-1"),
            Guid.NewGuid(), 1, 200, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty, TimeSpan.FromHours(1), default);

        await MariaDbIdempotencyStore.CleanupExpiredRecordsCoreAsync(conn, null, DateTimeOffset.UtcNow, 50);

        executedCommands[0].Should().NotContain("INSERT IGNORE");
        executedCommands[1].Should().Contain("status = 1");
        executedCommands[2].Should().Contain("status <> 1 OR lease_expires_at_utc < UTC_TIMESTAMP(6)");
    }

    [Fact]
    public async Task TryAcquireCoreAsync_BigEndianUuidBytes_HydratesRfc4122Correctly()
    {
        var expectedTenant = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var bigEndianBytes = new byte[16];
        expectedTenant.TryWriteBytes(bigEndianBytes, bigEndian: true, out _).Should().BeTrue();

        var row = new Dictionary<string, object?>
        {
            ["Id"] = bigEndianBytes,
            ["TenantId"] = bigEndianBytes,
            ["Scope"] = "orders",
            ["IdempotencyKey"] = "k-uuid",
            ["Fingerprint"] = "fp-uuid",
            ["Status"] = (byte)2,
            ["OwnerToken"] = bigEndianBytes,
            ["ConcurrencyVersion"] = 1,
            ["ResponseStatusCode"] = 200,
            ["ResponseHeaders"] = "{}",
            ["ResponseBody"] = Array.Empty<byte>(),
            ["CreatedAtUtc"] = DateTime.UtcNow,
            ["LeaseExpiresAtUtc"] = DateTime.UtcNow.AddMinutes(5),
            ["CompletedAtUtc"] = DateTime.UtcNow,
            ["RetentionExpiresAtUtc"] = DateTime.UtcNow.AddHours(1)
        };

        using var reader = new TestDbDataReader([row]);
        (await reader.ReadAsync(default)).Should().BeTrue();

        var getGuidMethod = typeof(MariaDbIdempotencyStore).GetMethod(
            "GetGuid",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        getGuidMethod.Should().NotBeNull();

        var observedTenant = (Guid)getGuidMethod!.Invoke(null, [reader, reader.GetOrdinal("TenantId")])!;
        observedTenant.Should().Be(expectedTenant, "MariaDB native UUID 16-byte binary follows RFC 4122 big-endian byte order");
    }
}
