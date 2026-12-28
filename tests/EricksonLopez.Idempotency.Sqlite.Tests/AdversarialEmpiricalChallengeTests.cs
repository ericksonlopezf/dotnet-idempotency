// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EricksonLopez.Idempotency.Sqlite.Tests;

public sealed class AdversarialEmpiricalChallengeTests
{
    [Fact]
    public async Task Finding_TX_001_MarkFailedAsync_Mutates_Completed_Record_To_Failed()
    {
        // Setup SQLite with shared in-memory database and an open anchor connection
        var connectionString = $"Data Source=file:memdb_{Guid.NewGuid():N}?mode=memory&cache=shared";
        using var masterConnection = new SqliteConnection(connectionString);
        await masterConnection.OpenAsync();

        using (var setupCmd = masterConnection.CreateCommand())
        {
            setupCmd.CommandText = SqliteScripts.CreateTableScript;
            await setupCmd.ExecuteNonQueryAsync();
        }

        var store = new SqliteIdempotencyStore(connectionString);
        var tenantId = Guid.NewGuid();
        var scope = "payments";
        var key = new IdempotencyKey("pay_tx_001_challenge");
        var fp = "fp_initial";

        // Step 1: Worker acquires claim
        var claim = await store.TryAcquireAsync(tenantId, scope, key, fp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        var ownerToken = claim.OwnerToken!.Value;
        var concurrencyVersion = claim.ConcurrencyVersion!.Value;

        // Step 2: Business logic completes successfully, MarkCompletedAsync is called
        var headers = new Dictionary<string, string[]> { ["Content-Type"] = new[] { "application/json" } };
        var body = new byte[] { 1, 2, 3 };
        var completed = await store.MarkCompletedAsync(
            tenantId,
            scope,
            key,
            ownerToken,
            concurrencyVersion,
            statusCode: 200,
            headers: headers,
            responseBody: body,
            retentionDuration: TimeSpan.FromDays(7));
        completed.Should().BeTrue();

        // Verify state in DB is Completed (status = 2)
        byte statusInDb;
        using (var cmd = masterConnection.CreateCommand())
        {
            cmd.CommandText = "SELECT status FROM idempotency_records WHERE idempotency_key = @Key";
            cmd.Parameters.AddWithValue("@Key", key.Value);
            statusInDb = Convert.ToByte(await cmd.ExecuteScalarAsync());
        }
        statusInDb.Should().Be((byte)IdempotencyStatus.Completed);

        // Step 3: Simulate downstream failure or filter exception causing MarkFailedAsync to be invoked
        // with the original claim tokens (which were NOT invalidated by MarkCompletedAsync)
        var markFailedResult = await store.MarkFailedAsync(tenantId, scope, key, ownerToken, concurrencyVersion);

        // REMEDIATION ASSERTION:
        // In a correct state machine, MarkFailedAsync MUST return false and reject mutating Completed records.
        byte statusAfterFail;
        using (var cmd = masterConnection.CreateCommand())
        {
            cmd.CommandText = "SELECT status FROM idempotency_records WHERE idempotency_key = @Key";
            cmd.Parameters.AddWithValue("@Key", key.Value);
            statusAfterFail = Convert.ToByte(await cmd.ExecuteScalarAsync());
        }

        markFailedResult.Should().BeFalse("Remediation verified: MarkFailedSql protects Completed records with status=1 guard");
        statusAfterFail.Should().Be((byte)IdempotencyStatus.Completed, "Remediation verified: Completed record remains intact");

        // Step 4: Verify client retry receives CompletedReplay
        var retryClaim = await store.TryAcquireAsync(tenantId, scope, key, fp, TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));

        retryClaim.Status.Should().Be(ClaimResultStatus.CompletedReplay, "Remediation verified: client retry receives cached response");
        retryClaim.IsReplay.Should().BeTrue();
    }

    [Fact]
    public async Task Finding_DB_004_Sqlite_Standard_InMemory_Loses_State_Between_Calls()
    {
        // Standard in-memory SQLite connection string
        var connectionString = "Data Source=:memory:";
        var store = new SqliteIdempotencyStore(connectionString);

        // Create table in one connection
        await using (var conn = new SqliteConnection(connectionString))
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = SqliteScripts.CreateTableScript;
            await cmd.ExecuteNonQueryAsync();
        } // conn is closed and disposed here; in-memory database is instantly destroyed!

        var tenantId = Guid.NewGuid();
        var scope = "orders";
        var key = new IdempotencyKey("inmemory-ephemeral-key");

        // Now calling store.TryAcquireAsync opens a NEW SqliteConnection to :memory:
        // It connects to a completely empty in-memory database without any tables!
        var ex = await Assert.ThrowsAsync<SqliteException>(async () =>
        {
            await store.TryAcquireAsync(tenantId, scope, key, "fp", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        });

        // EMPIRICAL EVIDENCE:
        // SQLite Error 1: 'no such table: idempotency_records'
        ex.SqliteErrorCode.Should().Be(1);
        ex.Message.Should().Contain("no such table: idempotency_records");
    }

    [Fact]
    public async Task Finding_DB_004_Sqlite_Shared_InMemory_Without_Anchor_Loses_State_When_Pool_Empties_Or_Pooling_Disabled()
    {
        // When Pooling=False, closing the connection immediately destroys the shared in-memory database
        var dbName = Guid.NewGuid().ToString("N");
        var connectionString = $"Data Source=file:{dbName}?mode=memory&cache=shared;Pooling=False;";
        var store = new SqliteIdempotencyStore(connectionString);

        // Create table in one connection
        await using (var conn = new SqliteConnection(connectionString))
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = SqliteScripts.CreateTableScript;
            await cmd.ExecuteNonQueryAsync();
        } // When conn is closed and Pooling=False, SQLite physically destroys the shared in-memory database!

        var tenantId = Guid.NewGuid();
        var scope = "orders";
        var key = new IdempotencyKey("shared-inmemory-without-anchor");

        // Next connection finds no table because physical database was destroyed!
        var ex = await Assert.ThrowsAsync<SqliteException>(async () =>
        {
            await store.TryAcquireAsync(tenantId, scope, key, "fp", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        });

        ex.SqliteErrorCode.Should().Be(1);
        ex.Message.Should().Contain("no such table: idempotency_records");
    }
}
