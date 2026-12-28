// Copyright © Erickson Lopez. MIT License.
using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Mediator;
using EricksonLopez.Idempotency.Testing;
using EricksonLopez.Mediator;
using Xunit;

namespace EricksonLopez.Idempotency.Mediator.Tests;

/// <summary>
/// Empirical Challenger 2 Verification Suite for Milestone 2:
/// - Mission Item 4: Scope Hashing (assert that generic mediator commands exceeding 64 characters
///   such as GenericCommand<TypeA, TypeB> are normalized deterministically via ScopeHasher.Normalize
///   to a 64-char lowercase hex SHA-256 string and execute without ArgumentOutOfRangeException).
/// </summary>
public sealed class Challenger2M2MediatorScopeTests
{
    // Define types with names sufficiently long to guarantee exceeding 64 characters
    public sealed class TypeAAccountHolderVerificationServicePayload { }
    public sealed class TypeBCorporateTreasuryFundSettlementDescriptor { }

    public sealed record GenericCommand<TParamA, TParamB>(
        IdempotencyKey IdempotencyKey,
        string OrderId,
        decimal Amount) : IIdempotentRequest
    {
        public Guid TenantId => Guid.Parse("22222222-2222-2222-2222-222222222222");
    }

    public sealed record GenericCommandResult(string Status, string TransactionId);

    private readonly struct TestNext<T> : INext<T>
    {
        private readonly Func<ValueTask<T>> _func;
        public TestNext(Func<ValueTask<T>> func) => _func = func;
        public ValueTask<T> InvokeAsync() => _func();
    }

    private sealed class ScopeTrackingStore : IIdempotencyStore
    {
        private readonly InMemoryIdempotencyStore _inner = new();
        public string? LastRecordedScope { get; private set; }

        public async Task<IdempotencyClaimResult> TryAcquireAsync(
            Guid tenantId,
            string scope,
            IdempotencyKey key,
            string fingerprint,
            TimeSpan leaseDuration,
            TimeSpan retentionDuration,
            CancellationToken cancellationToken = default)
        {
            LastRecordedScope = scope;
            // Verify that the scope passed to the store adheres to the 64-character limit
            if (scope.Length > 64)
            {
                throw new ArgumentOutOfRangeException(nameof(scope), $"Database store contract violation: scope '{scope}' length {scope.Length} exceeds 64 characters!");
            }

            return await _inner.TryAcquireAsync(tenantId, scope, key, fingerprint, leaseDuration, retentionDuration, cancellationToken).ConfigureAwait(false);
        }

        public Task<bool> MarkCompletedAsync(
            Guid tenantId,
            string scope,
            IdempotencyKey key,
            Guid ownerToken,
            int concurrencyVersion,
            int statusCode,
            System.Collections.Generic.IReadOnlyDictionary<string, string[]> headers,
            ReadOnlyMemory<byte> responseBody,
            TimeSpan retentionDuration,
            CancellationToken cancellationToken = default)
        {
            if (scope.Length > 64)
            {
                throw new ArgumentOutOfRangeException(nameof(scope), $"Database store contract violation on completion: scope '{scope}' length {scope.Length} exceeds 64 characters!");
            }
            return _inner.MarkCompletedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, statusCode, headers, responseBody, retentionDuration, cancellationToken);
        }

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) =>
            _inner.MarkFailedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, cancellationToken);

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
            _inner.CleanupExpiredRecordsAsync(utcNow, batchSize, cancellationToken);
    }

    [Fact]
    public async Task ScopeHashing_GenericMediatorCommand_Exceeding64Chars_NormalizedViaSha256_ExecutesWithoutException()
    {
        // ARRANGE
        var store = new ScopeTrackingStore();
        var serializer = new SystemTextJsonIdempotencySerializer();
        var policy = new DefaultIdempotencyPolicy(new IdempotencyOptions());

        var engine = new IdempotencyEngine(
            store,
            policy,
            serializer,
            new AsyncLocalIdempotencyContextAccessor(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IdempotencyEngine>.Instance);

        var behavior = new IdempotencyPipelineBehavior<
            GenericCommand<TypeAAccountHolderVerificationServicePayload, TypeBCorporateTreasuryFundSettlementDescriptor>,
            GenericCommandResult>(engine, serializer);

        var rawTypeName = typeof(GenericCommand<TypeAAccountHolderVerificationServicePayload, TypeBCorporateTreasuryFundSettlementDescriptor>).FullName!;

        // Confirm type name exceeds 64 characters
        rawTypeName.Length.Should().BeGreaterThan(64, "Generic command full name must exceed 64 characters to test the boundary condition");

        // Verify that rawTypeName would throw ArgumentOutOfRangeException if constructed directly
        var actDirect = () => new IdempotencyScope(rawTypeName);
        actDirect.Should().Throw<ArgumentOutOfRangeException>()
            .WithMessage("*cannot exceed 64 characters*");

        // Compute expected deterministic SHA-256 64-char lowercase hex
        Span<byte> expectedHash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(rawTypeName), expectedHash);
        var expectedHex = Convert.ToHexStringLower(expectedHash);
        expectedHex.Length.Should().Be(64);

        // Normalize via ScopeHasher
        var normalized = ScopeHasher.Normalize(rawTypeName);
        normalized.Should().Be(expectedHex);

        var key = new IdempotencyKey("k-generic-cmd-order-01");
        var command = new GenericCommand<TypeAAccountHolderVerificationServicePayload, TypeBCorporateTreasuryFundSettlementDescriptor>(
            key, "ORD-9988", 1250.50m);

        var executionCount = 0;
        var next = new TestNext<GenericCommandResult>(() =>
        {
            executionCount++;
            return ValueTask.FromResult(new GenericCommandResult("COMMITTED", "TXN-777"));
        });

        // ACT: Execute the generic mediator command through IdempotencyPipelineBehavior
        var result1 = await behavior.Handle(command, next, CancellationToken.None);

        // ASSERT
        // 1. Must execute successfully without ArgumentOutOfRangeException
        result1.Should().NotBeNull();
        result1.Status.Should().Be("COMMITTED");
        result1.TransactionId.Should().Be("TXN-777");
        executionCount.Should().Be(1);

        // 2. Store must have received the 64-character lowercase hex hash
        store.LastRecordedScope.Should().Be(expectedHex);
        store.LastRecordedScope!.Length.Should().Be(64);

        // ACT: Replay the generic mediator command with the same idempotency key
        var result2 = await behavior.Handle(command, next, CancellationToken.None);

        // ASSERT REPLAY:
        // 3. Execution count remains 1 (replayed from store)
        executionCount.Should().Be(1, "Second invocation must be served from cache without re-executing handler");
        result2.Should().BeEquivalentTo(result1);
    }

    [Fact]
    public void ScopeHasher_Boundary_UnderAndOver64Characters_BehaviorIsStrictlyCompliant()
    {
        // 1. Under 64 chars: preserved exactly as-is
        var shortScope = "Orders.CreateOrder";
        ScopeHasher.Normalize(shortScope).Should().Be(shortScope);

        // 2. Exactly 64 chars: preserved exactly as-is
        var exact64Scope = new string('s', 64);
        ScopeHasher.Normalize(exact64Scope).Should().Be(exact64Scope);

        // 3. 65 chars (1 byte over): hashed to 64 hex characters
        var over64Scope = new string('s', 65);
        var normalized65 = ScopeHasher.Normalize(over64Scope);
        normalized65.Length.Should().Be(64);
        normalized65.Should().MatchRegex("^[0-9a-f]{64}$");
        normalized65.Should().NotBe(over64Scope);

        // 4. Extreme length: 50,000 characters
        var extremeScope = new string('x', 50000);
        var extremeNormalized = ScopeHasher.Normalize(extremeScope);
        extremeNormalized.Length.Should().Be(64);
        extremeNormalized.Should().MatchRegex("^[0-9a-f]{64}$");

        // 5. IdempotencyScope.CreateNormalized works for extreme length
        var scopeObj = IdempotencyScope.CreateNormalized(extremeScope);
        scopeObj.Value.Should().Be(extremeNormalized);
        scopeObj.Value.Length.Should().Be(64);

        // 6. Null or whitespace throws ArgumentException
        var actNull = () => ScopeHasher.Normalize(null!);
        actNull.Should().Throw<ArgumentException>();

        var actWhitespace = () => ScopeHasher.Normalize("   ");
        actWhitespace.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void ScopeHasher_CollisionResistance_DistinctGenericParametersProduceDistinctHashes()
    {
        var typeNameA = "MyCompany.Enterprise.ProcessPaymentCommand<AlphaToken, BetaAccount>";
        var typeNameB = "MyCompany.Enterprise.ProcessPaymentCommand<AlphaToken, GammaAccount>";

        var hashA = ScopeHasher.Normalize(typeNameA);
        var hashB = ScopeHasher.Normalize(typeNameB);

        hashA.Length.Should().Be(64);
        hashB.Length.Should().Be(64);
        hashA.Should().NotBe(hashB, "Distinct generic command types must produce distinct SHA-256 scope hashes");
    }
}
