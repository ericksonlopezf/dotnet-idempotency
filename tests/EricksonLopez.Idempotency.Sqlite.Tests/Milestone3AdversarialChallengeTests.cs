// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EricksonLopez.Idempotency.Sqlite.Tests;

/// <summary>
/// Empirical challenge test suite for Milestone 3:
/// - SQLite transactional operations (ITransactionalIdempotencyStore) and shared transactions.
/// - Key squatting protection (FINDING-SEC-007) across in-flight, completed, expired, and failed records.
/// - Native UTC clock evaluation and ISO-8601 lexicographical consistency under clock drift.
/// - High-concurrency race condition and fencing token stress tests.
/// </summary>
public sealed class Milestone3AdversarialChallengeTests
{
    private static async Task<(string ConnectionString, SqliteConnection MasterConnection)> CreateTestDatabaseAsync()
    {
        var connectionString = $"Data Source=file:memdb_m3_{Guid.NewGuid():N}?mode=memory&cache=shared";
        var masterConnection = new SqliteConnection(connectionString);
        await masterConnection.OpenAsync();

        using var cmd = masterConnection.CreateCommand();
        cmd.CommandText = SqliteScripts.CreateTableScript;
        await cmd.ExecuteNonQueryAsync();

        return (connectionString, masterConnection);
    }

    #region 1. SQLite Transactional Operations & Shared Transaction (ITransactionalIdempotencyStore)

    [Fact]
    public async Task Transaction_TryAcquireAsync_WithSharedTransaction_Rollback_CompletelyDiscardsRecord()
    {
        var (cs, masterConn) = await CreateTestDatabaseAsync();
        using var _ = masterConn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("tx-rollback-acquire");
        var scope = "orders";
        var fingerprint = "fp-tx-acquire";

        await using var conn = new SqliteConnection(cs);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        // 1. Acquire lease participating in the shared transaction
        var claim = await store.TryAcquireAsync(
            tenantId, scope, key, fingerprint,
            TimeSpan.FromMinutes(5), TimeSpan.FromDays(1),
            conn, tx);

        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        claim.IsAcquired.Should().BeTrue();

        // 2. Roll back the transaction
        await tx.RollbackAsync();

        // 3. Empirically verify the record does NOT exist in the database
        using (var checkCmd = masterConn.CreateCommand())
        {
            checkCmd.CommandText = "SELECT COUNT(*) FROM idempotency_records WHERE idempotency_key = @Key";
            checkCmd.Parameters.AddWithValue("@Key", key.Value);
            var count = Convert.ToInt64(await checkCmd.ExecuteScalarAsync());
            count.Should().Be(0, "Rollback must completely discard the uncommitted idempotency acquire");
        }

        // 4. A new worker can acquire the key afresh as AcquiredNew with version 1
        var freshClaim = await store.TryAcquireAsync(
            tenantId, scope, key, fingerprint,
            TimeSpan.FromMinutes(5), TimeSpan.FromDays(1));

        freshClaim.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        freshClaim.ConcurrencyVersion.Should().Be(1);
    }

    [Fact]
    public async Task Transaction_MarkCompletedAsync_WithSharedTransaction_Rollback_RevertsToProcessing()
    {
        var (cs, masterConn) = await CreateTestDatabaseAsync();
        using var _ = masterConn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("tx-rollback-complete");
        var scope = "payments";
        var fingerprint = "fp-tx-complete";

        // Step 1: Acquire lease cleanly outside transaction
        var claim = await store.TryAcquireAsync(
            tenantId, scope, key, fingerprint,
            TimeSpan.FromMinutes(5), TimeSpan.FromDays(1));
        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        // Step 2: Open business transaction and attempt MarkCompletedAsync
        await using var conn = new SqliteConnection(cs);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var completed = await store.MarkCompletedAsync(
            tenantId, scope, key, claim.OwnerToken!.Value, claim.ConcurrencyVersion!.Value,
            statusCode: 200,
            headers: new Dictionary<string, string[]> { ["Content-Type"] = ["application/json"] },
            responseBody: new byte[] { 42 },
            retentionDuration: TimeSpan.FromDays(7),
            connection: conn,
            transaction: tx);

        completed.Should().BeTrue();

        // Step 3: Simulate business logic failure triggering rollback
        await tx.RollbackAsync();

        // Step 4: Empirically verify database record reverted to Processing (status = 1)
        using (var checkCmd = masterConn.CreateCommand())
        {
            checkCmd.CommandText = "SELECT status, response_status_code FROM idempotency_records WHERE idempotency_key = @Key";
            checkCmd.Parameters.AddWithValue("@Key", key.Value);
            using var reader = await checkCmd.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();

            var status = Convert.ToInt32(reader.GetValue(0));
            status.Should().Be(1, "Rolled-back MarkCompletedAsync must revert status to Processing");
            reader.IsDBNull(1).Should().BeTrue("Response status code must remain NULL after rollback");
        }

        // Step 5: Subsequent claim receives InFlightConflict, NOT CompletedReplay
        var retry = await store.TryAcquireAsync(tenantId, scope, key, fingerprint, TimeSpan.FromMinutes(5), TimeSpan.FromDays(1));
        retry.Status.Should().Be(ClaimResultStatus.InFlightConflict);
        retry.IsReplay.Should().BeFalse();
    }

    [Fact]
    public async Task Transaction_MarkCompletedAsync_WithSharedTransaction_Commit_PersistsAtomicDomainAndIdempotency()
    {
        var (cs, masterConn) = await CreateTestDatabaseAsync();
        using var _ = masterConn;
        var store = new SqliteIdempotencyStore(cs);

        // Create domain table in same SQLite schema
        using (var setupCmd = masterConn.CreateCommand())
        {
            setupCmd.CommandText = "CREATE TABLE domain_ledger (id TEXT PRIMARY KEY, amount REAL);";
            await setupCmd.ExecuteNonQueryAsync();
        }

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("tx-atomic-ledger");
        var scope = "ledger";
        var fingerprint = "fp-ledger";

        var claim = await store.TryAcquireAsync(tenantId, scope, key, fingerprint, TimeSpan.FromMinutes(5), TimeSpan.FromDays(1));
        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        // Atomic transaction: write domain ledger entry + mark idempotency completed
        await using (var conn = new SqliteConnection(cs))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();

            // 1. Domain write
            using (var domainCmd = conn.CreateCommand())
            {
                domainCmd.Transaction = (SqliteTransaction)tx;
                domainCmd.CommandText = "INSERT INTO domain_ledger (id, amount) VALUES ('txn-101', 999.50);";
                await domainCmd.ExecuteNonQueryAsync();
            }

            // 2. Idempotency completion within the same transaction
            var completed = await store.MarkCompletedAsync(
                tenantId, scope, key, claim.OwnerToken!.Value, claim.ConcurrencyVersion!.Value,
                statusCode: 200,
                headers: new Dictionary<string, string[]>(),
                responseBody: new byte[] { 1, 2, 3 },
                retentionDuration: TimeSpan.FromDays(7),
                connection: conn,
                transaction: tx);
            completed.Should().BeTrue();

            await tx.CommitAsync();
        }

        // Verify domain entry committed
        using (var checkCmd = masterConn.CreateCommand())
        {
            checkCmd.CommandText = "SELECT amount FROM domain_ledger WHERE id = 'txn-101'";
            var amount = Convert.ToDouble(await checkCmd.ExecuteScalarAsync());
            amount.Should().Be(999.50);
        }

        // Verify idempotency record is completed and replayable
        var replay = await store.TryAcquireAsync(tenantId, scope, key, fingerprint, TimeSpan.FromMinutes(5), TimeSpan.FromDays(1));
        replay.Status.Should().Be(ClaimResultStatus.CompletedReplay);
        replay.IsReplay.Should().BeTrue();
    }

    [Fact]
    public async Task Transaction_MarkFailedAsync_WithSharedTransaction_Rollback_RevertsToProcessing()
    {
        var (cs, masterConn) = await CreateTestDatabaseAsync();
        using var _ = masterConn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("tx-rollback-fail");
        var scope = "orders";
        var claim = await store.TryAcquireAsync(tenantId, scope, key, "fp-1", TimeSpan.FromMinutes(5), TimeSpan.FromDays(1));
        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        await using var conn = new SqliteConnection(cs);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var markedFailed = await store.MarkFailedAsync(
            tenantId, scope, key, claim.OwnerToken!.Value, claim.ConcurrencyVersion!.Value,
            connection: conn,
            transaction: tx);
        markedFailed.Should().BeTrue();

        // Roll back the failure mark
        await tx.RollbackAsync();

        // Verify in DB that status is STILL Processing (1)
        using (var checkCmd = masterConn.CreateCommand())
        {
            checkCmd.CommandText = "SELECT status FROM idempotency_records WHERE idempotency_key = @Key";
            checkCmd.Parameters.AddWithValue("@Key", key.Value);
            var status = Convert.ToInt32(await checkCmd.ExecuteScalarAsync());
            status.Should().Be(1, "Rolled-back MarkFailedAsync must not leave status as Failed");
        }
    }

    [Fact]
    public async Task Transaction_FencingViolation_WhenStolenWhileInTransaction_RejectsCompletion()
    {
        var (cs, masterConn) = await CreateTestDatabaseAsync();
        using var _ = masterConn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("tx-fencing-stolen");
        var scope = "orders";

        // Worker 1 acquires lease with short duration (50ms)
        var claim1 = await store.TryAcquireAsync(tenantId, scope, key, "fp-orig", TimeSpan.FromMilliseconds(50), TimeSpan.FromDays(1));
        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        // Worker 1 pauses, lease expires...
        await Task.Delay(100);

        // Worker 2 steals the expired lease, incrementing version to 2 and setting new owner
        var claim2 = await store.TryAcquireAsync(tenantId, scope, key, "fp-orig", TimeSpan.FromMinutes(5), TimeSpan.FromDays(1));
        claim2.Status.Should().Be(ClaimResultStatus.AcquiredStale);
        claim2.ConcurrencyVersion.Should().Be(2);

        // Worker 1 now opens a transaction and attempts MarkCompletedAsync inside its transaction with stale token (version 1)
        await using var conn = new SqliteConnection(cs);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var completed = await store.MarkCompletedAsync(
            tenantId, scope, key, claim1.OwnerToken!.Value, claim1.ConcurrencyVersion!.Value,
            statusCode: 200,
            headers: new Dictionary<string, string[]>(),
            responseBody: ReadOnlyMemory<byte>.Empty,
            retentionDuration: TimeSpan.FromDays(1),
            connection: conn,
            transaction: tx);

        // FENCING TOKEN DEFENSE: Must return false!
        completed.Should().BeFalse("Stale concurrency version must be rejected by MarkCompletedSql guard");
        await tx.RollbackAsync();
    }

    [Fact]
    public async Task Transaction_WithNullTransaction_ExecutesAutonomouslyOnConnection()
    {
        var (cs, masterConn) = await CreateTestDatabaseAsync();
        using var _ = masterConn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("tx-null-tx-param");
        var scope = "orders";

        await using var conn = new SqliteConnection(cs);
        await conn.OpenAsync();

        // Pass open connection with null transaction
        var claim = await store.TryAcquireAsync(tenantId, scope, key, "fp-1", TimeSpan.FromMinutes(5), TimeSpan.FromDays(1), conn, null);
        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        var completed = await store.MarkCompletedAsync(
            tenantId, scope, key, claim.OwnerToken!.Value, claim.ConcurrencyVersion!.Value,
            200, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty, TimeSpan.FromDays(1),
            conn, null);
        completed.Should().BeTrue();
    }

    #endregion

    #region 2. Key Squatting Protection (FINDING-SEC-007)

    [Fact]
    public async Task KeySquatting_ActiveInFlightLease_RejectsMismatchedFingerprint()
    {
        var (cs, masterConn) = await CreateTestDatabaseAsync();
        using var _ = masterConn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("squat-active-lease");
        var scope = "orders";

        // Legitimate client acquires lease (active for 10 minutes)
        var claimLegit = await store.TryAcquireAsync(tenantId, scope, key, "fp-legitimate", TimeSpan.FromMinutes(10), TimeSpan.FromDays(1));
        claimLegit.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        // Attacker attempts to hijack or probe the active key with a mismatched fingerprint
        var claimAttacker = await store.TryAcquireAsync(tenantId, scope, key, "fp-attacker", TimeSpan.FromMinutes(10), TimeSpan.FromDays(1));

        // Invariant: Must return FingerprintMismatch and disclose the existing fingerprint
        claimAttacker.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);
        claimAttacker.ExistingFingerprint.Should().Be("fp-legitimate");
        claimAttacker.IsAcquired.Should().BeFalse();
    }

    [Fact]
    public async Task KeySquatting_CompletedRecord_RejectsMismatchedFingerprint()
    {
        var (cs, masterConn) = await CreateTestDatabaseAsync();
        using var _ = masterConn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("squat-completed-record");
        var scope = "orders";

        var claim = await store.TryAcquireAsync(tenantId, scope, key, "fp-legit", TimeSpan.FromMinutes(5), TimeSpan.FromDays(1));
        await store.MarkCompletedAsync(
            tenantId, scope, key, claim.OwnerToken!.Value, claim.ConcurrencyVersion!.Value,
            200, new Dictionary<string, string[]>(), new byte[] { 1, 2, 3 }, TimeSpan.FromDays(7));

        // Attacker attempts request with mismatched fingerprint against completed record
        var squatAttempt = await store.TryAcquireAsync(tenantId, scope, key, "fp-malicious", TimeSpan.FromMinutes(5), TimeSpan.FromDays(1));

        // Invariant: Completed records MUST reject mismatched fingerprints
        squatAttempt.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);
        squatAttempt.ExistingFingerprint.Should().Be("fp-legit");
    }

    [Fact]
    public async Task KeySquatting_ExpiredLease_AllowsStealWithNewFingerprint_AndUpdatesStoredFingerprint()
    {
        var (cs, masterConn) = await CreateTestDatabaseAsync();
        using var _ = masterConn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("squat-expired-steal");
        var scope = "checkout";

        // Attacker pre-seeds key with 50ms lease and attacker fingerprint
        var claimAttacker = await store.TryAcquireAsync(tenantId, scope, key, "fp-attacker-preseed", TimeSpan.FromMilliseconds(50), TimeSpan.FromDays(1));
        claimAttacker.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        // Wait for attacker lease to expire
        await Task.Delay(150);

        // Legitimate user arrives with real payload and NEW legitimate fingerprint
        var claimLegit = await store.TryAcquireAsync(tenantId, scope, key, "fp-legit-user", TimeSpan.FromMinutes(5), TimeSpan.FromDays(1));

        // REMEDIATION VERIFICATION (FINDING-SEC-007):
        // Expired lease MUST NOT return FingerprintMismatch!
        // Legitimate user MUST successfully steal the expired lease.
        claimLegit.Status.Should().Be(ClaimResultStatus.AcquiredStale, "Expired lease with new fingerprint must be stealable");
        claimLegit.IsAcquired.Should().BeTrue();
        claimLegit.ConcurrencyVersion.Should().Be(2, "Fencing version must increment on steal");

        // Verify in DB that fingerprint was updated to the legitimate user's fingerprint
        using (var checkCmd = masterConn.CreateCommand())
        {
            checkCmd.CommandText = "SELECT fingerprint, status, concurrency_version FROM idempotency_records WHERE idempotency_key = @Key";
            checkCmd.Parameters.AddWithValue("@Key", key.Value);
            using var reader = await checkCmd.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();

            var storedFp = reader.GetString(0);
            var status = Convert.ToInt32(reader.GetValue(1));
            var version = Convert.ToInt32(reader.GetValue(2));

            storedFp.Should().Be("fp-legit-user", "Stored fingerprint must be updated to the new owner's fingerprint");
            status.Should().Be(1, "Status must be Processing");
            version.Should().Be(2, "Concurrency version must be 2");
        }

        // Legitimate user completes processing
        var completed = await store.MarkCompletedAsync(
            tenantId, scope, key, claimLegit.OwnerToken!.Value, claimLegit.ConcurrencyVersion!.Value,
            200, new Dictionary<string, string[]>(), new byte[] { 99 }, TimeSpan.FromDays(7));
        completed.Should().BeTrue();

        // Replay with legitimate fingerprint succeeds
        var replay = await store.TryAcquireAsync(tenantId, scope, key, "fp-legit-user", TimeSpan.FromMinutes(5), TimeSpan.FromDays(1));
        replay.Status.Should().Be(ClaimResultStatus.CompletedReplay);

        // Attacker trying with old pre-seeded fingerprint now receives FingerprintMismatch!
        var attackerReplay = await store.TryAcquireAsync(tenantId, scope, key, "fp-attacker-preseed", TimeSpan.FromMinutes(5), TimeSpan.FromDays(1));
        attackerReplay.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);
    }

    [Fact]
    public async Task KeySquatting_FailedRecord_AllowsReacquireWithNewFingerprint_AndUpdatesStoredFingerprint()
    {
        var (cs, masterConn) = await CreateTestDatabaseAsync();
        using var _ = masterConn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("squat-failed-retry");
        var scope = "checkout";

        // Step 1: Initial request fails
        var claimInitial = await store.TryAcquireAsync(tenantId, scope, key, "fp-failed-attempt", TimeSpan.FromMinutes(5), TimeSpan.FromDays(1));
        claimInitial.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        var markedFailed = await store.MarkFailedAsync(tenantId, scope, key, claimInitial.OwnerToken!.Value, claimInitial.ConcurrencyVersion!.Value);
        markedFailed.Should().BeTrue();

        // Step 2: Client retries after fixing input (generating a DIFFERENT fingerprint)
        var retryClaim = await store.TryAcquireAsync(tenantId, scope, key, "fp-corrected-input", TimeSpan.FromMinutes(5), TimeSpan.FromDays(1));

        // REMEDIATION VERIFICATION (FINDING-SEC-007):
        // Failed records MUST NOT block retries with new fingerprints!
        retryClaim.Status.Should().Be(ClaimResultStatus.AcquiredStale, "Failed record must permit reacquisition with a new fingerprint");
        retryClaim.IsAcquired.Should().BeTrue();
        retryClaim.ConcurrencyVersion.Should().Be(2);

        // Step 3: Verify DB record has updated fingerprint
        using (var checkCmd = masterConn.CreateCommand())
        {
            checkCmd.CommandText = "SELECT fingerprint, status FROM idempotency_records WHERE idempotency_key = @Key";
            checkCmd.Parameters.AddWithValue("@Key", key.Value);
            using var reader = await checkCmd.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();

            reader.GetString(0).Should().Be("fp-corrected-input");
            Convert.ToInt32(reader.GetValue(1)).Should().Be(1);
        }
    }

    #endregion

    #region 3. Native UTC Clock & Monotonic ISO-8601 Consistency Under Skew

    [Fact]
    public async Task ClockDrift_Iso8601LexicographicalSorting_IsStrictlyMonotonicAcrossBoundaries()
    {
        var (cs, masterConn) = await CreateTestDatabaseAsync();
        using var _ = masterConn;

        // Test boundary timestamps across millisecond, leap day, year transitions
        var testTimestamps = new[]
        {
            "2026-11-07T05:00:00.0000000+00:00",
            "2026-11-07T05:00:00.0000001+00:00",
            "2026-11-07T05:00:00.9999999+00:00",
            "2026-12-31T23:59:59.9999999+00:00",
            "2027-01-01T00:00:00.0000000+00:00",
            "2028-02-29T23:59:59.0000000+00:00",
            "2028-03-01T00:00:00.0000000+00:00"
        };

        for (int i = 0; i < testTimestamps.Length - 1; i++)
        {
            var t1 = testTimestamps[i];
            var t2 = testTimestamps[i + 1];

            // Verify in SQLite engine directly that t1 < t2 lexicographically
            using var cmd = masterConn.CreateCommand();
            cmd.CommandText = "SELECT @T1 < @T2";
            cmd.Parameters.AddWithValue("@T1", t1);
            cmd.Parameters.AddWithValue("@T2", t2);
            var isLess = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            isLess.Should().Be(1, $"SQLite ISO-8601 string comparison must hold: '{t1}' < '{t2}'");
        }
    }

    [Fact]
    public async Task ClockDrift_UnexpiredLease_CannotBeStolenBySimulatedNormalNode()
    {
        var (cs, masterConn) = await CreateTestDatabaseAsync();
        using var _ = masterConn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("clock-unexpired-theft");
        var scope = "orders";

        // Worker A acquires lease for 1 hour
        var claimA = await store.TryAcquireAsync(tenantId, scope, key, "fp-A", TimeSpan.FromHours(1), TimeSpan.FromDays(1));
        claimA.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        // Worker B attempts to steal lease immediately
        var claimB = await store.TryAcquireAsync(tenantId, scope, key, "fp-A", TimeSpan.FromHours(1), TimeSpan.FromDays(1));

        // Database guard (lease_expires_at_utc < @Now) prevents theft!
        claimB.Status.Should().Be(ClaimResultStatus.InFlightConflict);
        claimB.IsAcquired.Should().BeFalse();
    }

    #endregion

    #region 4. High-Concurrency Adversarial Stress Testing

    [Fact]
    public async Task Concurrency_20SimultaneousAcquiresOnSameKey_ExactlyOneWinsAcquiredNew()
    {
        var (cs, masterConn) = await CreateTestDatabaseAsync();
        using var _ = masterConn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("stress-concurrent-acquire");
        var scope = "orders";
        var fingerprint = "fp-concurrent";

        const int concurrency = 20;
        var tasks = new Task<IdempotencyClaimResult>[concurrency];

        // Launch 20 concurrent tasks all competing for the exact same key
        for (int i = 0; i < concurrency; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                return await store.TryAcquireAsync(
                    tenantId, scope, key, fingerprint,
                    TimeSpan.FromMinutes(5), TimeSpan.FromDays(1));
            });
        }

        var results = await Task.WhenAll(tasks);

        var acquiredCount = results.Count(r => r.Status == ClaimResultStatus.AcquiredNew);
        var conflictCount = results.Count(r => r.Status == ClaimResultStatus.InFlightConflict);

        acquiredCount.Should().Be(1, "Exactly one concurrent worker must win exclusive ownership (AcquiredNew)");
        conflictCount.Should().Be(concurrency - 1, "All losing concurrent workers must receive InFlightConflict");
    }

    [Fact]
    public async Task Concurrency_20SimultaneousStealsOnExpiredLease_ExactlyOneWinsAcquiredStale()
    {
        var (cs, masterConn) = await CreateTestDatabaseAsync();
        using var _ = masterConn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("stress-concurrent-steal");
        var scope = "orders";
        var fingerprint = "fp-concurrent-steal";

        // Seed expired lease (50ms duration)
        var initialClaim = await store.TryAcquireAsync(tenantId, scope, key, fingerprint, TimeSpan.FromMilliseconds(50), TimeSpan.FromDays(1));
        initialClaim.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        await Task.Delay(100);

        const int concurrency = 20;
        var tasks = new Task<IdempotencyClaimResult>[concurrency];

        // 20 workers race to steal the expired lease simultaneously
        for (int i = 0; i < concurrency; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                return await store.TryAcquireAsync(
                    tenantId, scope, key, fingerprint,
                    TimeSpan.FromMinutes(5), TimeSpan.FromDays(1));
            });
        }

        var results = await Task.WhenAll(tasks);

        var stolenCount = results.Count(r => r.Status == ClaimResultStatus.AcquiredStale);
        var conflictCount = results.Count(r => r.Status == ClaimResultStatus.InFlightConflict);

        stolenCount.Should().Be(1, "Exactly one worker must win the lease steal race (AcquiredStale)");
        conflictCount.Should().Be(concurrency - 1, "All losing workers must receive InFlightConflict");

        // Verify version in DB is exactly 2 (concurrency_version = concurrency_version + 1 evaluated once)
        using (var cmd = masterConn.CreateCommand())
        {
            cmd.CommandText = "SELECT concurrency_version FROM idempotency_records WHERE idempotency_key = @Key";
            cmd.Parameters.AddWithValue("@Key", key.Value);
            var version = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            version.Should().Be(2, "Concurrency version must be incremented exactly once from 1 to 2");
        }
    }

    [Fact]
    public async Task Concurrency_20SimultaneousMarkCompletedCalls_OnlyLegitimateTokenSucceeds()
    {
        var (cs, masterConn) = await CreateTestDatabaseAsync();
        using var _ = masterConn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("stress-concurrent-complete");
        var scope = "orders";
        var claim = await store.TryAcquireAsync(tenantId, scope, key, "fp-1", TimeSpan.FromMinutes(5), TimeSpan.FromDays(1));
        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        const int concurrency = 20;
        var tasks = new Task<bool>[concurrency];

        // 1 legitimate task with correct owner token + 19 forged tasks
        for (int i = 0; i < concurrency; i++)
        {
            var isLegit = (i == 7);
            var token = isLegit ? claim.OwnerToken!.Value : Guid.NewGuid();
            var version = isLegit ? claim.ConcurrencyVersion!.Value : 99;

            tasks[i] = Task.Run(async () =>
            {
                return await store.MarkCompletedAsync(
                    tenantId, scope, key, token, version,
                    200, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty, TimeSpan.FromDays(1));
            });
        }

        var results = await Task.WhenAll(tasks);

        results.Count(r => r == true).Should().Be(1, "Only the legitimate owner token and version must succeed");
        results.Count(r => r == false).Should().Be(concurrency - 1, "All forged or mismatched completion attempts must return false");
    }

    [Fact]
    public async Task Concurrency_WhenTableIsLockedByExclusiveTransaction_ThrowsIdempotencyTransientException()
    {
        var (cs, masterConn) = await CreateTestDatabaseAsync();
        using var _ = masterConn;

        // Configure store with a 1-second timeout (remediates FINDING-CHALLENGER-M3-001 so it times out deterministically in < 2 seconds)
        var store = new SqliteIdempotencyStore(cs, TimeSpan.FromSeconds(1));

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("locked-table-key");
        var scope = "orders";
        var fingerprint = "fp-locked";

        // Connection 1 holds an exclusive transaction and has uncommitted writes to idempotency_records
        await using var lockingConn = new SqliteConnection(cs);
        await lockingConn.OpenAsync();
        await using var tx = await lockingConn.BeginTransactionAsync();

        using (var lockCmd = lockingConn.CreateCommand())
        {
            lockCmd.Transaction = (SqliteTransaction)tx;
            lockCmd.CommandText = "INSERT INTO idempotency_records (id, tenant_id, scope, idempotency_key, fingerprint, status, owner_token, concurrency_version, created_at_utc, lease_expires_at_utc, retention_expires_at_utc) VALUES ('lock-row', '00000000-0000-0000-0000-000000000000', 'orders', 'pre-locked-key', 'fp', 1, '00000000-0000-0000-0000-000000000000', 1, '2026-01-01', '2026-01-01', '2026-01-01')";
            await lockCmd.ExecuteNonQueryAsync();
        }

        // Connection 2 (via store.TryAcquireAsync) attempts to acquire a lease while the table is locked by an exclusive transaction
        var act = async () => await store.TryAcquireAsync(
            tenantId, scope, key, fingerprint,
            TimeSpan.FromMinutes(5), TimeSpan.FromDays(1));

        var ex = await act.Should().ThrowAsync<IdempotencyTransientException>();
        ex.Which.InnerException.Should().BeOfType<SqliteException>();

        // Cleanly rollback transaction
        await tx.RollbackAsync();
    }

    #endregion
}
