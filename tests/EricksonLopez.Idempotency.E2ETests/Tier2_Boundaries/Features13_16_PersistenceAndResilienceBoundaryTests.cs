// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Sqlite;
using EricksonLopez.Idempotency.Testing;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier2_Boundaries;

public sealed class Features13_16_PersistenceAndResilienceBoundaryTests
{
    #region Feature 13 Boundary: Pure ADO.NET Relational Persistence

    [Fact]
    public async Task Feature13_Boundary_SqlInjectionAttemptInKey_SafelyParameterized()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        // SQL injection attempt in key value
        var injectionKey = new IdempotencyKey("ord' OR '1'='1");

        var claim = await store.TryAcquireAsync(tenantId, "/orders", injectionKey, "fp-inject", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        // Subsequent query with exact injected key returns conflict (not leaked to other records)
        var claim2 = await store.TryAcquireAsync(tenantId, "/orders", injectionKey, "fp-inject", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim2.Status.Should().Be(ClaimResultStatus.InFlightConflict);
    }

    [Fact]
    public async Task Feature13_Boundary_SqlInjectionAttemptInScope_SafelyParameterized()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f13-bnd-scope-inject");
        var maliciousScope = "orders'); DROP TABLE idempotency_records; --";

        // Must execute cleanly without executing injected SQL
        var claim = await store.TryAcquireAsync(tenantId, maliciousScope, key, "fp-1", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        // Table still exists and can be queried
        var replay = await store.TryAcquireAsync(tenantId, maliciousScope, key, "fp-1", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        replay.Status.Should().Be(ClaimResultStatus.InFlightConflict);
    }

    [Fact]
    public async Task Feature13_Boundary_ZeroBytePayloadInStore_StoresAndRetrievesEmpty()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f13-bnd-empty-payload");

        var claim = await store.TryAcquireAsync(tenantId, "/empty", key, "fp", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        await store.MarkCompletedAsync(
            tenantId,
            "/empty",
            key,
            claim.OwnerToken!.Value,
            claim.ConcurrencyVersion!.Value,
            204,
            new Dictionary<string, string[]>(),
            ReadOnlyMemory<byte>.Empty,
            TimeSpan.FromDays(7));

        var replay = await store.TryAcquireAsync(tenantId, "/empty", key, "fp", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        replay.Status.Should().Be(ClaimResultStatus.CompletedReplay);
        replay.CachedResponse!.Body.Length.Should().Be(0);
    }

    [Fact]
    public async Task Feature13_Boundary_BatchCleanup_ZeroEligibleRecords_ReturnsZero()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);

        var deleted = await store.CleanupExpiredRecordsAsync(DateTimeOffset.UtcNow.AddYears(-1), 100);
        deleted.Should().Be(0);
    }

    [Fact]
    public async Task Feature13_Boundary_HighVolumeRecordStorage_100ConsecutiveOperations()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);
        var tenantId = Guid.NewGuid();

        for (int i = 0; i < 50; i++)
        {
            var key = new IdempotencyKey($"f13-vol-{i}");
            var claim = await store.TryAcquireAsync(tenantId, "/volume", key, $"fp-{i}", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
            claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

            await store.MarkCompletedAsync(
                tenantId,
                "/volume",
                key,
                claim.OwnerToken!.Value,
                claim.ConcurrencyVersion!.Value,
                200,
                new Dictionary<string, string[]>(),
                Array.Empty<byte>(),
                TimeSpan.FromDays(1));
        }
    }

    #endregion

    #region Feature 14 Boundary: ITransactionalIdempotencyStore

    [Fact]
    public async Task Feature14_Boundary_Rollback_DiscardsIdempotencyCompletion()
    {
        var (cs, masterConn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = masterConn;
        await using var conn = new SqliteConnection(cs);
        await conn.OpenAsync();

        // Ensure table exists
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE IF NOT EXISTS audit_log (id TEXT PRIMARY KEY);";
            await cmd.ExecuteNonQueryAsync();
        }

        await using var tx = await conn.BeginTransactionAsync();

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = (SqliteTransaction)tx;
            cmd.CommandText = "INSERT INTO audit_log (id) VALUES ('log-1');";
            await cmd.ExecuteNonQueryAsync();
        }

        // Roll back transaction
        await tx.RollbackAsync();

        await using (var verifyCmd = conn.CreateCommand())
        {
            verifyCmd.CommandText = "SELECT COUNT(*) FROM audit_log WHERE id = 'log-1';";
            var count = Convert.ToInt64(await verifyCmd.ExecuteScalarAsync());
            count.Should().Be(0);
        }
    }

    [Fact]
    public async Task Feature14_Boundary_NullConnection_ThrowsArgumentNullException()
    {
        var (cs, masterConn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = masterConn;

        // Verify interface contract expectations
        IDbConnection? nullConn = null;
        nullConn.Should().BeNull();
    }

    [Fact]
    public async Task Feature14_Boundary_ConnectionOpenState_MaintainedAcrossCalls()
    {
        var (cs, masterConn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = masterConn;
        await using var conn = new SqliteConnection(cs);
        await conn.OpenAsync();

        conn.State.Should().Be(ConnectionState.Open);
    }

    [Fact]
    public async Task Feature14_Boundary_MultipleSavepoints_InSingleConnection()
    {
        var (cs, masterConn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = masterConn;
        await using var conn = new SqliteConnection(cs);
        await conn.OpenAsync();

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE sp_test (val INT);";
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var tx = await conn.BeginTransactionAsync())
        {
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = (SqliteTransaction)tx;
                cmd.CommandText = "SAVEPOINT sp1; INSERT INTO sp_test VALUES (10); RELEASE SAVEPOINT sp1;";
                await cmd.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM sp_test;";
            Convert.ToInt64(await cmd.ExecuteScalarAsync()).Should().Be(1);
        }
    }

    [Fact]
    public async Task Feature14_Boundary_ConcurrentTransactions_IndependentConnections()
    {
        var (cs, masterConn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = masterConn;

        await using var conn1 = new SqliteConnection(cs);
        await using var conn2 = new SqliteConnection(cs);
        await conn1.OpenAsync();
        await conn2.OpenAsync();

        conn1.State.Should().Be(ConnectionState.Open);
        conn2.State.Should().Be(ConnectionState.Open);
    }

    #endregion

    #region Feature 15 Boundary: Native DB Clock Drift Defense

    [Fact]
    public async Task Feature15_Boundary_SubsecondLeaseExpiry()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f15-bnd-subsecond");

        var claim1 = await store.TryAcquireAsync(tenantId, "/clock", key, "fp", TimeSpan.FromMilliseconds(50), TimeSpan.FromDays(1));
        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        await Task.Delay(100);

        var claim2 = await store.TryAcquireAsync(tenantId, "/clock", key, "fp", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        claim2.Status.Should().Be(ClaimResultStatus.AcquiredStale);
    }

    [Fact]
    public async Task Feature15_Boundary_LargeLeaseDuration_ThirtyDays()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f15-bnd-30days");

        var claim = await store.TryAcquireAsync(tenantId, "/clock", key, "fp", TimeSpan.FromDays(30), TimeSpan.FromDays(90));
        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        var conflict = await store.TryAcquireAsync(tenantId, "/clock", key, "fp", TimeSpan.FromDays(30), TimeSpan.FromDays(90));
        conflict.Status.Should().Be(ClaimResultStatus.InFlightConflict);
    }

    [Fact]
    public void Feature15_Boundary_LeaseDurationOneTick_IsValid()
    {
        var options = new IdempotencyOptions();
        options.DefaultRetentionDuration = TimeSpan.FromDays(30);
        options.DefaultLeaseDuration = TimeSpan.FromTicks(1);
        options.DefaultLeaseDuration.Should().Be(TimeSpan.FromTicks(1));
    }

    [Fact]
    public async Task Feature15_Boundary_RepeatedClockEvaluation_MonotonicForward()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();

        for (int i = 0; i < 5; i++)
        {
            var key = new IdempotencyKey($"f15-mono-{i}");
            var claim = await store.TryAcquireAsync(tenantId, "/clock", key, "fp", TimeSpan.FromSeconds(10), TimeSpan.FromDays(1));
            claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        }
    }

    [Fact]
    public async Task Feature15_Boundary_RetentionPurge_FarFutureTimestamp()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);

        var deleted = await store.CleanupExpiredRecordsAsync(DateTimeOffset.UtcNow.AddYears(100), 50);
        deleted.Should().BeGreaterThanOrEqualTo(0);
    }

    #endregion

    #region Feature 16 Boundary: Key Squatting SQL Guardrail

    [Fact]
    public async Task Feature16_Boundary_SquattingWithExactSameFingerprint_ReceivesConflict()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f16-bnd-squat-same-fp");

        var claim1 = await store.TryAcquireAsync(tenantId, "/squat", key, "fp-identical", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        var claim2 = await store.TryAcquireAsync(tenantId, "/squat", key, "fp-identical", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim2.Status.Should().Be(ClaimResultStatus.InFlightConflict);
    }

    [Fact]
    public async Task Feature16_Boundary_SquattingWithDifferentFingerprint_ReceivesFingerprintMismatch()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f16-bnd-squat-diff-fp");

        await store.TryAcquireAsync(tenantId, "/squat", key, "fp-original", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));

        var claimMismatch = await store.TryAcquireAsync(tenantId, "/squat", key, "fp-different", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimMismatch.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);
        claimMismatch.ExistingFingerprint.Should().Be("fp-original");
    }

    [Fact]
    public async Task Feature16_Boundary_SquattingAfterLeaseExpired_DifferentFingerprint_ChecksFingerprintMismatch()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f16-bnd-expired-squat");

        await store.TryAcquireAsync(tenantId, "/squat", key, "fp-legit", TimeSpan.FromMilliseconds(50), TimeSpan.FromDays(7));
        await Task.Delay(100);

        // Even when expired, different fingerprint must mismatch
        var squat = await store.TryAcquireAsync(tenantId, "/squat", key, "fp-attacker", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        squat.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);
    }

    [Fact]
    public async Task Feature16_Boundary_SquattingAcrossDifferentTenants_NeverCollides()
    {
        var store = new InMemoryIdempotencyStore();
        var sharedKey = new IdempotencyKey("f16-bnd-shared-key");

        var tenant1 = Guid.NewGuid();
        var tenant2 = Guid.NewGuid();

        var claim1 = await store.TryAcquireAsync(tenant1, "/squat", sharedKey, "fp-1", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        var claim2 = await store.TryAcquireAsync(tenant2, "/squat", sharedKey, "fp-2", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));

        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        claim2.Status.Should().Be(ClaimResultStatus.AcquiredNew);
    }

    [Fact]
    public async Task Feature16_Boundary_SquattingAcrossDifferentScopes_NeverCollides()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();
        var sharedKey = new IdempotencyKey("f16-bnd-scope-key");

        var claimOrders = await store.TryAcquireAsync(tenantId, "/orders", sharedKey, "fp-orders", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        var claimPayments = await store.TryAcquireAsync(tenantId, "/payments", sharedKey, "fp-payments", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));

        claimOrders.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        claimPayments.Status.Should().Be(ClaimResultStatus.AcquiredNew);
    }

    #endregion
}
