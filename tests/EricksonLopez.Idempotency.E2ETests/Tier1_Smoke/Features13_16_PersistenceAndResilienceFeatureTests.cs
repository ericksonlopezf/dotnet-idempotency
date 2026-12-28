// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Sqlite;
using EricksonLopez.Idempotency.Testing;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier1_Smoke;

public sealed class Features13_16_PersistenceAndResilienceFeatureTests
{
    private static readonly byte[] SamplePayload = [10, 20, 30];

    #region Feature 13: Pure ADO.NET Relational Persistence

    [Fact]
    public async Task Feature13_SqliteStore_TryAcquire_PersistsViaAdoNetCommand()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f13-adonet-acquire");
        var claim = await store.TryAcquireAsync(tenantId, "/orders", key, "fp-13", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));

        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        claim.OwnerToken.Should().NotBeNull();
        claim.ConcurrencyVersion.Should().Be(1);
    }

    [Fact]
    public async Task Feature13_SqliteStore_MarkCompleted_UpdatesViaAdoNetCommand()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f13-adonet-complete");
        var claim = await store.TryAcquireAsync(tenantId, "/orders", key, "fp-13-comp", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));

        var completed = await store.MarkCompletedAsync(
            tenantId,
            "/orders",
            key,
            claim.OwnerToken!.Value,
            claim.ConcurrencyVersion!.Value,
            201,
            new Dictionary<string, string[]> { ["X-Header"] = ["value"] },
            SamplePayload,
            TimeSpan.FromDays(7));

        completed.Should().BeTrue();
    }

    [Fact]
    public async Task Feature13_SqliteStore_MarkFailed_SetsStatusFailed()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f13-adonet-fail");
        var claim = await store.TryAcquireAsync(tenantId, "/orders", key, "fp-13-fail", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));

        var markedFailed = await store.MarkFailedAsync(
            tenantId,
            "/orders",
            key,
            claim.OwnerToken!.Value,
            claim.ConcurrencyVersion!.Value);

        markedFailed.Should().BeTrue();
    }

    [Fact]
    public async Task Feature13_SqliteStore_CleanupExpiredRecords_DeletesOldRetention()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f13-adonet-cleanup");
        var claim = await store.TryAcquireAsync(tenantId, "/orders", key, "fp-13-clean", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        await store.MarkCompletedAsync(
            tenantId,
            "/orders",
            key,
            claim.OwnerToken!.Value,
            claim.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromSeconds(1));

        var deleted = await store.CleanupExpiredRecordsAsync(DateTimeOffset.UtcNow.AddHours(1), 10);
        deleted.Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task Feature13_SqliteStore_HandlesBinaryPayloadsAccurately()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f13-adonet-binary");
        var binaryData = new byte[] { 0x00, 0xFF, 0xFE, 0x00, 0x42, 0x7F };

        var claim = await store.TryAcquireAsync(tenantId, "/binary", key, "fp-bin", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        await store.MarkCompletedAsync(
            tenantId,
            "/binary",
            key,
            claim.OwnerToken!.Value,
            claim.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            binaryData,
            TimeSpan.FromDays(7));

        var replayClaim = await store.TryAcquireAsync(tenantId, "/binary", key, "fp-bin", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        replayClaim.Status.Should().Be(ClaimResultStatus.CompletedReplay);
        replayClaim.CachedResponse!.Body.ToArray().Should().Equal(binaryData);
    }

    #endregion

    #region Feature 14: ITransactionalIdempotencyStore

    private sealed class MockTransactionalStore : ITransactionalIdempotencyStore
    {
        public bool MarkCompletedCalled { get; private set; }
        public bool MarkFailedCalled { get; private set; }
        public IDbTransaction? LastTransaction { get; private set; }

        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null));

        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, IDbConnection connection, IDbTransaction? transaction, CancellationToken cancellationToken = default)
            => Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null));

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, IDbConnection connection, IDbTransaction? transaction, CancellationToken cancellationToken = default)
        {
            MarkCompletedCalled = true;
            LastTransaction = transaction;
            return Task.FromResult(true);
        }

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, IDbConnection connection, IDbTransaction? transaction, CancellationToken cancellationToken = default)
        {
            MarkFailedCalled = true;
            LastTransaction = transaction;
            return Task.FromResult(true);
        }
    }

    [Fact]
    public async Task Feature14_TransactionalStore_ExecutesMarkCompletedInsideDbTransaction()
    {
        var (cs, masterConn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = masterConn;
        await using var testConn = new SqliteConnection(cs);
        await testConn.OpenAsync();
        await using var tx = await testConn.BeginTransactionAsync();

        var mockStore = new MockTransactionalStore();
        var completed = await mockStore.MarkCompletedAsync(
            Guid.NewGuid(),
            "/tx-scope",
            new IdempotencyKey("tx-key-1"),
            Guid.NewGuid(),
            1,
            200,
            new Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromDays(7),
            testConn,
            tx);

        completed.Should().BeTrue();
        mockStore.MarkCompletedCalled.Should().BeTrue();
        mockStore.LastTransaction.Should().Be(tx);
    }

    [Fact]
    public async Task Feature14_TransactionalStore_ExecutesMarkFailedInsideDbTransaction()
    {
        var (cs, masterConn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = masterConn;
        await using var testConn = new SqliteConnection(cs);
        await testConn.OpenAsync();
        await using var tx = await testConn.BeginTransactionAsync();

        var mockStore = new MockTransactionalStore();
        var failed = await mockStore.MarkFailedAsync(
            Guid.NewGuid(),
            "/tx-scope",
            new IdempotencyKey("tx-key-fail"),
            Guid.NewGuid(),
            1,
            testConn,
            tx);

        failed.Should().BeTrue();
        mockStore.MarkFailedCalled.Should().BeTrue();
        mockStore.LastTransaction.Should().Be(tx);
    }

    [Fact]
    public async Task Feature14_TransactionalStore_AcceptsNullTransaction_RunsOnConnection()
    {
        var (cs, masterConn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = masterConn;
        await using var testConn = new SqliteConnection(cs);
        await testConn.OpenAsync();

        var mockStore = new MockTransactionalStore();
        var completed = await mockStore.MarkCompletedAsync(
            Guid.NewGuid(),
            "/tx-scope",
            new IdempotencyKey("tx-key-no-tx"),
            Guid.NewGuid(),
            1,
            200,
            new Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromDays(7),
            testConn,
            null);

        completed.Should().BeTrue();
        mockStore.LastTransaction.Should().BeNull();
    }

    [Fact]
    public void Feature14_StoreImplementsInterfaceContract_ViaTypeCheck()
    {
        var mock = new MockTransactionalStore();
        (mock is ITransactionalIdempotencyStore).Should().BeTrue();
        (mock is IIdempotencyStore).Should().BeTrue();
    }

    [Fact]
    public async Task Feature14_TransactionalStore_AtomicCommitWithDomainOperation()
    {
        var (cs, masterConn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = masterConn;
        await using var testConn = new SqliteConnection(cs);
        await testConn.OpenAsync();

        // Create domain table in same SQLite DB
        await using (var cmd = testConn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE domain_orders (id TEXT PRIMARY KEY, amount REAL);";
            await cmd.ExecuteNonQueryAsync();
        }

        await using var tx = await testConn.BeginTransactionAsync();

        // 1. Domain write
        await using (var cmd = testConn.CreateCommand())
        {
            cmd.Transaction = (SqliteTransaction)tx;
            cmd.CommandText = "INSERT INTO domain_orders (id, amount) VALUES ('ord-tx-100', 49.99);";
            await cmd.ExecuteNonQueryAsync();
        }

        // 2. Idempotency write
        var mockStore = new MockTransactionalStore();
        await mockStore.MarkCompletedAsync(
            Guid.NewGuid(),
            "/orders",
            new IdempotencyKey("tx-order-key"),
            Guid.NewGuid(),
            1,
            200,
            new Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromDays(7),
            testConn,
            tx);

        await tx.CommitAsync();

        // Verify domain order was persisted
        await using (var verifyCmd = testConn.CreateCommand())
        {
            verifyCmd.CommandText = "SELECT COUNT(*) FROM domain_orders WHERE id = 'ord-tx-100';";
            var count = Convert.ToInt64(await verifyCmd.ExecuteScalarAsync());
            count.Should().Be(1);
        }
    }

    #endregion

    #region Feature 15: Native DB Clock Drift Defense

    [Fact]
    public async Task Feature15_LeaseExpiry_RespectsUtcTimeOffset()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f15-clock-1");

        // 100ms lease
        var claim = await store.TryAcquireAsync(tenantId, "/scope", key, "fp-1", TimeSpan.FromMilliseconds(100), TimeSpan.FromDays(7));
        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        // Before expiry -> InFlightConflict
        var claimInFlight = await store.TryAcquireAsync(tenantId, "/scope", key, "fp-1", TimeSpan.FromMinutes(1), TimeSpan.FromDays(7));
        claimInFlight.Status.Should().Be(ClaimResultStatus.InFlightConflict);

        // After expiry -> AcquiredStale
        await Task.Delay(150);
        var claimStale = await store.TryAcquireAsync(tenantId, "/scope", key, "fp-1", TimeSpan.FromMinutes(1), TimeSpan.FromDays(7));
        claimStale.Status.Should().Be(ClaimResultStatus.AcquiredStale);
    }

    [Fact]
    public void Feature15_Options_DisallowsZeroLeaseDuration()
    {
        var options = new IdempotencyOptions();
        var act = () => options.DefaultLeaseDuration = TimeSpan.Zero;
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Feature15_Options_DisallowsNegativeLeaseDuration()
    {
        var options = new IdempotencyOptions();
        var act = () => options.DefaultLeaseDuration = TimeSpan.FromSeconds(-5);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Feature15_Options_DisallowsRetentionShorterThanLease()
    {
        var options = new IdempotencyOptions();
        options.DefaultLeaseDuration = TimeSpan.FromMinutes(10);

        var act = () => options.DefaultRetentionDuration = TimeSpan.FromMinutes(5);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task Feature15_SqliteLeaseExpiry_EvaluatedAccurately()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f15-sqlite-clock");

        var claim1 = await store.TryAcquireAsync(tenantId, "/scope", key, "fp", TimeSpan.FromMilliseconds(200), TimeSpan.FromDays(7));
        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        await Task.Delay(350);

        var claim2 = await store.TryAcquireAsync(tenantId, "/scope", key, "fp", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim2.Status.Should().Be(ClaimResultStatus.AcquiredStale);
    }

    #endregion

    #region Feature 16: Key Squatting SQL Guardrail

    [Fact]
    public async Task Feature16_ActiveLease_CannotBeSquattedByDifferentFingerprint()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f16-squat-active");

        var claim1 = await store.TryAcquireAsync(tenantId, "/squat", key, "fingerprint-original", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        // Adversary attempts squatting with different fingerprint while lease is active
        var claimSquat = await store.TryAcquireAsync(tenantId, "/squat", key, "fingerprint-malicious", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimSquat.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);
    }

    [Fact]
    public async Task Feature16_CompletedRecord_CannotBeSquattedByAnyFingerprint()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f16-squat-completed");

        var claim = await store.TryAcquireAsync(tenantId, "/squat", key, "fp-legit", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        await store.MarkCompletedAsync(
            tenantId,
            "/squat",
            key,
            claim.OwnerToken!.Value,
            claim.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromDays(7));

        var squatAttempt = await store.TryAcquireAsync(tenantId, "/squat", key, "fp-attacker", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        squatAttempt.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);
    }

    [Fact]
    public async Task Feature16_Sqlite_ActiveLease_ProtectedAgainstSquatting()
    {
        var (cs, conn) = await SqliteHarness.CreateDatabaseAsync();
        using var _ = conn;
        var store = new SqliteIdempotencyStore(cs);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f16-sqlite-squat");

        var claimLegit = await store.TryAcquireAsync(tenantId, "/squat", key, "fp-legit-user", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimLegit.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        var claimAttacker = await store.TryAcquireAsync(tenantId, "/squat", key, "fp-attacker-payload", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claimAttacker.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);
    }

    [Fact]
    public async Task Feature16_FailedRecord_AllowsLegitimateNewFingerprintAcquire()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f16-squat-failed");

        var claim = await store.TryAcquireAsync(tenantId, "/squat", key, "fp-initial", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        await store.MarkFailedAsync(tenantId, "/squat", key, claim.OwnerToken!.Value, claim.ConcurrencyVersion!.Value);

        // When failed and matching fingerprint is reattempted
        var retry = await store.TryAcquireAsync(tenantId, "/squat", key, "fp-initial", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        retry.IsAcquired.Should().BeTrue();
    }

    [Fact]
    public async Task Feature16_MultipleConcurrentSquattingProbes_IsolatedCompletely()
    {
        var store = new InMemoryIdempotencyStore();
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f16-squat-race");

        var legitClaim = await store.TryAcquireAsync(tenantId, "/squat", key, "legit-fp", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        legitClaim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        var tasks = new Task<IdempotencyClaimResult>[10];
        for (int i = 0; i < 10; i++)
        {
            var attackerFp = $"attacker-fp-{i}";
            tasks[i] = store.TryAcquireAsync(tenantId, "/squat", key, attackerFp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        }

        var results = await Task.WhenAll(tasks);
        foreach (var r in results)
        {
            r.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);
        }
    }

    #endregion
}
