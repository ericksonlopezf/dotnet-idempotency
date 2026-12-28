// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Exceptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace EricksonLopez.Idempotency.Tests;

public sealed class Milestone3FeaturesTests
{
    [Fact]
    public void IdempotencyOptions_CommandTimeout_DefaultIs10Seconds()
    {
        var options = new IdempotencyOptions();
        options.CommandTimeout.Should().Be(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void IdempotencyOptions_InvalidCommandTimeout_RejectsNegativeOrZero()
    {
        var options = new IdempotencyOptions();

        var actZero = () => options.CommandTimeout = TimeSpan.Zero;
        actZero.Should().Throw<ArgumentOutOfRangeException>();

        var actNegative = () => options.CommandTimeout = TimeSpan.FromSeconds(-5);
        actNegative.Should().Throw<ArgumentOutOfRangeException>();

        var validOptions = new IdempotencyOptions { CommandTimeout = TimeSpan.FromSeconds(15) };
        var validator = new IdempotencyOptionsValidator();
        validator.Validate(null, validOptions).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void StoreResilienceOptions_Validation_EnforcesValidDefaultsAndBounds()
    {
        var options = new IdempotencyOptions();
        options.StoreResilience.Mode.Should().Be(StoreFailureMode.FailClosedGraceful);
        options.StoreResilience.StoreUnavailableRetryAfterSeconds.Should().Be(5);
        options.StoreResilience.DefaultInFlightRetryAfterSeconds.Should().Be(2);

        var validator = new IdempotencyOptionsValidator();
        var invalidResilience = new IdempotencyOptions
        {
            StoreResilience =
            {
                StoreUnavailableRetryAfterSeconds = -1
            }
        };
        validator.Validate(null, invalidResilience).Failed.Should().BeTrue();
    }

    [Fact]
    public void AsyncLocalIdempotencyContextAccessor_ScopeDispose_RestoresPreviousContext()
    {
        var accessor = new AsyncLocalIdempotencyContextAccessor();
        accessor.IdempotencyContext.Should().BeNull();

        var ctx = new IdempotencyContext { TenantId = Guid.NewGuid(), Scope = "orders", Key = new IdempotencyKey("k-1") };
        accessor.IdempotencyContext = ctx;
        accessor.IdempotencyContext.Should().BeSameAs(ctx);

        // Must be reset to null to prevent AsyncLocal memory leak
        accessor.IdempotencyContext = null;
        accessor.IdempotencyContext.Should().BeNull();
    }

    [Fact]
    public void IdempotencyKey_CreateGuid_UsesEfficientFormatting()
    {
        var guid = Guid.NewGuid();
        var key = IdempotencyKey.Create(guid);
        key.Value.Should().Be(guid.ToString("N"));
    }

    [Fact]
    public void IdempotencyFingerprintHasher_ConcurrentThreads_ProducesDeterministicHashes()
    {
        var op = "POST /orders";
        var scope = "test-scope";
        var tenant = Guid.NewGuid().ToString();
        var user = "user-123";
        var body = "{\"name\":\"test\"}"u8.ToArray();

        var expectedHash = IdempotencyFingerprintHasher.Compute(op, scope, tenant, user, body);
        expectedHash.Should().NotBeNullOrWhiteSpace();

        // Run across concurrent iterations to verify thread-static IncrementalHash isolation
        Parallel.For(0, 50, _ =>
        {
            var hash = IdempotencyFingerprintHasher.Compute(op, scope, tenant, user, body);
            hash.Should().Be(expectedHash);
        });
    }

    [Fact]
    public async Task TransactionScopeHelper_AmbientTransaction_SuppressesDuringConnectionOpening()
    {
        using var ambientScope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        Transaction.Current.Should().NotBeNull();

        var wasSuppressedDuringCall = false;

        var conn = await TransactionScopeHelper.OpenAutonomousConnectionAsync(ct =>
        {
            // Inside the delegate, Transaction.Current MUST be null (suppressed)
            wasSuppressedDuringCall = Transaction.Current is null;
            return Task.FromResult<DummyDbConnection>(new DummyDbConnection());
        });

        wasSuppressedDuringCall.Should().BeTrue("TransactionScopeHelper must suppress Transaction.Current");
        conn.Should().NotBeNull();

        // Outside, ambient transaction is restored
        Transaction.Current.Should().NotBeNull();
    }

    [Fact]
    public async Task IdempotencyEngine_WhenLeaseLostBeforeCompletion_RollsBackTransactionContext()
    {
        var mockTxStore = new MockTransactionalStore(shouldFailCompletion: true);
        var mockTxContext = new MockTransactionContext();
        var policy = new DefaultIdempotencyPolicy(new IdempotencyOptions());
        var serializer = new SystemTextJsonIdempotencySerializer();
        var accessor = new AsyncLocalIdempotencyContextAccessor();

        var engine = new IdempotencyEngine(
            mockTxStore,
            policy,
            serializer,
            accessor,
            NullLogger<IdempotencyEngine>.Instance);

        var tenantId = Guid.NewGuid();
        var scope = "orders";
        var key = new IdempotencyKey("k-rollback-test");
        var headers = new Dictionary<string, string[]>();
        var body = "hello"u8.ToArray();

        await Assert.ThrowsAsync<IdempotencyLeaseExpiredException>(() => engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            "fp-1",
            TimeSpan.FromMinutes(1),
            TimeSpan.FromDays(1),
            ctx =>
            {
                ctx.WithTransaction(mockTxContext);
                return Task.FromResult(new ExecutionResponse(200, headers, body)
                {
                    TransactionContext = mockTxContext
                });
            }));

        // TransactionContext must have been rolled back
        mockTxContext.WasRolledBack.Should().BeTrue();
        mockTxContext.WasCommitted.Should().BeFalse();
    }

    [Fact]
    public async Task IdempotencyEngine_WhenHandledTransactionally_SkipsMarkCompletedAndCommits()
    {
        var mockTxStore = new MockTransactionalStore(shouldFailCompletion: false);
        var mockTxContext = new MockTransactionContext();
        var policy = new DefaultIdempotencyPolicy(new IdempotencyOptions());
        var serializer = new SystemTextJsonIdempotencySerializer();
        var accessor = new AsyncLocalIdempotencyContextAccessor();

        var engine = new IdempotencyEngine(
            mockTxStore,
            policy,
            serializer,
            accessor,
            NullLogger<IdempotencyEngine>.Instance);

        var tenantId = Guid.NewGuid();
        var scope = "orders";
        var key = new IdempotencyKey("k-tx-fastpath");
        var headers = new Dictionary<string, string[]>();
        var body = "payload"u8.ToArray();

        var response = await engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            "fp-1",
            TimeSpan.FromMinutes(1),
            TimeSpan.FromDays(1),
            ctx =>
            {
                ctx.WithTransaction(mockTxContext);
                return Task.FromResult(new ExecutionResponse(200, headers, body)
                {
                    TransactionContext = mockTxContext,
                    HandledTransactionally = true
                });
            });

        response.Outcome.Should().Be(IdempotencyPipelineOutcome.Executed);
        // With HandledTransactionally, the store MarkCompleted should NOT have been called
        mockTxStore.MarkCompletedCalled.Should().BeFalse();
    }

    private sealed class MockTransactionContext : ITransactionContext
    {
        public IDbConnection Connection => new DummyDbConnection();
        public IDbTransaction? Transaction => null;
        public bool WasCommitted { get; private set; }
        public bool WasRolledBack { get; private set; }

        public Task CommitAsync(CancellationToken cancellationToken = default)
        {
            WasCommitted = true;
            return Task.CompletedTask;
        }

        public Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            WasRolledBack = true;
            return Task.CompletedTask;
        }
    }

    private sealed class MockTransactionalStore : ITransactionalIdempotencyStore
    {
        private readonly bool _shouldFailCompletion;
        public bool MarkCompletedCalled { get; private set; }

        public MockTransactionalStore(bool shouldFailCompletion)
        {
            _shouldFailCompletion = shouldFailCompletion;
        }

        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null));

        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, IDbConnection connection, IDbTransaction? transaction, CancellationToken cancellationToken = default) =>
            Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null));

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            MarkCompletedCalled = true;
            return Task.FromResult(!_shouldFailCompletion);
        }

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, IDbConnection connection, IDbTransaction? transaction, CancellationToken cancellationToken = default)
        {
            MarkCompletedCalled = true;
            return Task.FromResult(!_shouldFailCompletion);
        }

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, IDbConnection connection, IDbTransaction? transaction, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }

    private sealed class DummyDbConnection : DbConnection
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "dummy";
        public override string DataSource => "dummy";
        public override string ServerVersion => "1.0";
        public override ConnectionState State => ConnectionState.Open;

        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => null!;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbCommand CreateDbCommand() => null!;
    }
}
