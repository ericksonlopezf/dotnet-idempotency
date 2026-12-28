// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Transactions;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EricksonLopez.Idempotency.Sqlite.Tests;

public sealed class ChallengerM3SqliteAmbientTransactionTests
{
    private static async Task<(string ConnectionString, SqliteConnection MasterConnection, SqliteIdempotencyStore Store)> CreateTestContextAsync()
    {
        var connectionString = $"Data Source=file:memdb_challenger_tx_{Guid.NewGuid():N}?mode=memory&cache=shared";
        var masterConnection = new SqliteConnection(connectionString);
        await masterConnection.OpenAsync();

        using var setupCmd = masterConnection.CreateCommand();
        setupCmd.CommandText = SqliteScripts.CreateTableScript;
        await setupCmd.ExecuteNonQueryAsync();

        var store = new SqliteIdempotencyStore(connectionString);
        return (connectionString, masterConnection, store);
    }

    [Fact]
    public async Task Challenge1_AmbientTransactionScope_AutonomousStoreOperations_SurviveOuterTransactionRollback()
    {
        var (_, masterConn, store) = await CreateTestContextAsync();
        using var _ = masterConn;

        var tenantId = Guid.NewGuid();
        var scope = "orders";
        var key = new IdempotencyKey("k-autonomous-rollback-survival");
        var fingerprint = "fp-auto-1";

        // ACT: Run store operations inside an ambient TransactionScope that is deliberately ABORTED / ROLLED BACK
        using (var ambientScope = new TransactionScope(TransactionScopeOption.Required, TransactionScopeAsyncFlowOption.Enabled))
        {
            Transaction.Current.Should().NotBeNull("Ambient transaction must be active");

            // 1. TryAcquireAsync must run autonomously without enrolling in ambientScope
            var claim = await store.TryAcquireAsync(tenantId, scope, key, fingerprint, TimeSpan.FromMinutes(5), TimeSpan.FromDays(7));
            claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

            // 2. MarkCompletedAsync must also run autonomously
            var headers = new Dictionary<string, string[]> { ["Content-Type"] = new[] { "application/json" } };
            var completed = await store.MarkCompletedAsync(
                tenantId,
                scope,
                key,
                claim.OwnerToken!.Value,
                claim.ConcurrencyVersion!.Value,
                statusCode: 200,
                headers: headers,
                responseBody: "{\"persisted\":true}"u8.ToArray(),
                retentionDuration: TimeSpan.FromDays(7));
            completed.Should().BeTrue();

            // Deliberately DO NOT call ambientScope.Complete() -> simulates business exception or transaction abort!
        }

        // Outside ambient scope: transaction has aborted.
        Transaction.Current.Should().BeNull();

        // ASSERTION: Verify that the idempotency record in SQLite SURVIVED outer transaction rollback!
        using var verifyCmd = masterConn.CreateCommand();
        verifyCmd.CommandText = "SELECT status, response_status_code FROM idempotency_records WHERE idempotency_key = @Key";
        verifyCmd.Parameters.AddWithValue("@Key", key.Value);

        using var reader = await verifyCmd.ExecuteReaderAsync();
        var recordFound = await reader.ReadAsync();
        recordFound.Should().BeTrue("Autonomous idempotency record must NOT be rolled back by outer ambient TransactionScope abort");
        reader.GetInt32(0).Should().Be((int)IdempotencyStatus.Completed);
        reader.GetInt32(1).Should().Be(200);
    }

    [Fact]
    public async Task Challenge2_AmbientTransactionScope_NoPlatformNotSupportedException_OrMsdtcEscalation()
    {
        var (_, masterConn, store) = await CreateTestContextAsync();
        using var _ = masterConn;

        var tenantId = Guid.NewGuid();
        var scope = "invoicing";
        var key = new IdempotencyKey("k-msdtc-test");

        using var ambientScope = new TransactionScope(TransactionScopeOption.Required, TransactionScopeAsyncFlowOption.Enabled);
        Transaction.Current.Should().NotBeNull();

        // Sequential autonomous operations on the store inside the same ambient scope
        // Without TransactionScopeOption.Suppress, multiple connection opens in the same scope trigger MSDTC / PlatformNotSupportedException
        var claim = await store.TryAcquireAsync(tenantId, scope, key, "fp-test", TimeSpan.FromMinutes(2), TimeSpan.FromDays(1));
        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        var failed = await store.MarkFailedAsync(tenantId, scope, key, claim.OwnerToken!.Value, claim.ConcurrencyVersion!.Value);
        failed.Should().BeTrue();

        var purged = await store.CleanupExpiredRecordsAsync(DateTimeOffset.UtcNow.AddDays(10), 100);
        purged.Should().BeGreaterThanOrEqualTo(0);

        ambientScope.Complete();
    }

    [Fact]
    public async Task Challenge3_ConcurrentAmbientTransactionScopes_UnderHeavyStress()
    {
        const int concurrentTasks = 20;

        var tasks = Enumerable.Range(0, concurrentTasks).Select(async i =>
        {
            var (_, masterConn, store) = await CreateTestContextAsync();
            using var _ = masterConn;

            var tenantId = Guid.NewGuid();
            var scope = $"stress-scope-{i}";
            var key = new IdempotencyKey($"stress-key-{i}");
            var shouldRollback = (i % 2 == 0);

            using (var ambientScope = new TransactionScope(TransactionScopeOption.Required, TransactionScopeAsyncFlowOption.Enabled))
            {
                var claim = await store.TryAcquireAsync(tenantId, scope, key, $"fp-{i}", TimeSpan.FromMinutes(5), TimeSpan.FromDays(7));
                claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

                var completed = await store.MarkCompletedAsync(
                    tenantId,
                    scope,
                    key,
                    claim.OwnerToken!.Value,
                    claim.ConcurrencyVersion!.Value,
                    statusCode: 200,
                    headers: new Dictionary<string, string[]>(),
                    responseBody: "{\"status\":\"ok\"}"u8.ToArray(),
                    retentionDuration: TimeSpan.FromDays(7));

                completed.Should().BeTrue();

                if (!shouldRollback)
                {
                    ambientScope.Complete();
                }
            }

            // Verify immediate visibility of autonomous record
            using var queryCmd = masterConn.CreateCommand();
            queryCmd.CommandText = "SELECT status FROM idempotency_records WHERE idempotency_key = @Key";
            queryCmd.Parameters.AddWithValue("@Key", key.Value);
            var status = Convert.ToInt32(await queryCmd.ExecuteScalarAsync());
            status.Should().Be((int)IdempotencyStatus.Completed);
        });

        await Task.WhenAll(tasks);
    }
}
