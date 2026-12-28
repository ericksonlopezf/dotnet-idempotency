// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EricksonLopez.Idempotency.Sqlite.Tests;

/// <summary>
/// Empirical regression tests against real SQLite verifying remediation of forensic audit findings
/// (FND-SQL-001..005, FND-SQLITE-001).
/// </summary>
public sealed class ForensicAuditSqliteRegressionTests
{
    [Fact]
    public void StealLeaseSql_StaleLeaseReacquire_EnforcesExpectedVersionPreventingAbaRace()
    {
        SqliteIdempotencyStore.StealLeaseSqlText.Should().Contain("concurrency_version = @ExpectedVersion");
    }

    [Fact]
    public async Task MarkCompletedAsync_WhenRecordIsFailed_ReturnsFalseInsteadOfResurrectingFailedRecord()
    {
        var (cs, master) = await CreateDbAsync();
        using var _ = master;
        var store = new SqliteIdempotencyStore(cs);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-fail-to-complete");

        var claim = await store.TryAcquireAsync(tenantId, "orders", key, "fp-1", TimeSpan.FromMinutes(2), TimeSpan.FromDays(1));
        (await store.MarkFailedAsync(tenantId, "orders", key, claim.OwnerToken!.Value, claim.ConcurrencyVersion!.Value)).Should().BeTrue();

        var resurrected = await store.MarkCompletedAsync(
            tenantId,
            "orders",
            key,
            claim.OwnerToken.Value,
            claim.ConcurrencyVersion.Value,
            200,
            new Dictionary<string, string[]>(),
            new byte[] { 1 },
            TimeSpan.FromDays(1));

        resurrected.Should().BeFalse("TR-06 / INV-01: A Failed record must never transition directly to Completed without re-acquisition");
    }

    [Fact]
    public async Task TryAcquireAsync_WhenCompletedRecordRetentionExpiredBeforeCleanup_ReacquiresStale()
    {
        var (cs, master) = await CreateDbAsync();
        using var _ = master;
        var store = new SqliteIdempotencyStore(cs);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-completed-expired");

        var claim1 = await store.TryAcquireAsync(tenantId, "orders", key, "fp-old", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        await store.MarkCompletedAsync(
            tenantId,
            "orders",
            key,
            claim1.OwnerToken!.Value,
            claim1.ConcurrencyVersion!.Value,
            201,
            new Dictionary<string, string[]>(),
            new byte[] { 9, 9 },
            retentionDuration: TimeSpan.FromSeconds(-5));

        var claim2 = await store.TryAcquireAsync(tenantId, "orders", key, "fp-new", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        claim2.Status.Should().Be(ClaimResultStatus.AcquiredStale, "Expired Completed records must be re-acquirable even before periodic cleanup executes");
        claim2.ConcurrencyVersion.Should().Be(2);
    }

    [Fact]
    public async Task CleanupExpiredRecordsAsync_WithNonZeroUtcOffsetAndActiveLease_NormalizesOffsetAndProtectsActiveProcessing()
    {
        var (cs, master) = await CreateDbAsync();
        using var _ = master;
        var store = new SqliteIdempotencyStore(cs);
        var tenantId = Guid.NewGuid();

        // 1. Completed record expired 5 minutes ago in UTC
        var expiredKey = new IdempotencyKey("k-exp-utc");
        var c1 = await store.TryAcquireAsync(tenantId, "orders", expiredKey, "fp-1", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        await store.MarkCompletedAsync(
            tenantId,
            "orders",
            expiredKey,
            c1.OwnerToken!.Value,
            c1.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            ReadOnlyMemory<byte>.Empty,
            retentionDuration: TimeSpan.FromMinutes(-5));

        // 2. Completed record expiring 30 minutes IN THE FUTURE in UTC (would look expired if +02:00 local digits were compared raw!)
        var futureKey = new IdempotencyKey("k-future-utc");
        var c2 = await store.TryAcquireAsync(tenantId, "orders", futureKey, "fp-2", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30));
        await store.MarkCompletedAsync(
            tenantId,
            "orders",
            futureKey,
            c2.OwnerToken!.Value,
            c2.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            ReadOnlyMemory<byte>.Empty,
            retentionDuration: TimeSpan.FromMinutes(30));

        // 3. Active Processing record whose lease is STILL VALID (+10 min) even though retention_expires_at_utc is in the past (-1 min)
        var activeInFlightKey = new IdempotencyKey("k-active-inflight");
        await store.TryAcquireAsync(tenantId, "orders", activeInFlightKey, "fp-3", TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(-1));

        // Pass current instant expressed in +02:00 offset
        var nowWithPositiveOffset = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(2));
        var deleted = await store.CleanupExpiredRecordsAsync(nowWithPositiveOffset, batchSize: 50);

        deleted.Should().Be(1, "Only the genuinely expired Completed record should be purged; future UTC and active Processing leases must survive");

        var futureReplay = await store.TryAcquireAsync(tenantId, "orders", futureKey, "fp-2", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        futureReplay.Status.Should().Be(ClaimResultStatus.CompletedReplay);

        var activeConflict = await store.TryAcquireAsync(tenantId, "orders", activeInFlightKey, "fp-3", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        activeConflict.Status.Should().Be(ClaimResultStatus.InFlightConflict);
    }

    [Fact]
    public async Task TryAcquireAsync_WhenNonUniqueConstraintFails_ThrowsInsteadOfReturningFakeInFlightConflict()
    {
        var (cs, master) = await CreateDbAsync();
        using var _ = master;
        using (var cmd = master.CreateCommand())
        {
            cmd.CommandText = "CREATE TRIGGER trg_notnull_abort BEFORE INSERT ON idempotency_records BEGIN SELECT RAISE(ABORT, 'NOT NULL constraint failed: idempotency_records.fingerprint'); END;";
            await cmd.ExecuteNonQueryAsync();
        }

        var store = new SqliteIdempotencyStore(cs);
        var act = () => store.TryAcquireAsync(Guid.NewGuid(), "orders", new IdempotencyKey("k-err"), "fp-1", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));

        await act.Should().ThrowAsync<SqliteException>();
    }

    private static async Task<(string ConnectionString, SqliteConnection Master)> CreateDbAsync()
    {
        var cs = $"Data Source=file:forensic_sqlite_{Guid.NewGuid():N}?mode=memory&cache=shared";
        var master = new SqliteConnection(cs);
        await master.OpenAsync();
        using var cmd = master.CreateCommand();
        cmd.CommandText = SqliteScripts.CreateTableScript;
        await cmd.ExecuteNonQueryAsync();
        return (cs, master);
    }
}
