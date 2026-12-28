// Copyright © Erickson Lopez. MIT License.
using System;
using System.Diagnostics.Contracts;
using System.Text.Json.Serialization;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Encapsulates the execution context of the currently executing idempotent request.
/// </summary>
/// <remarks>
/// An instance is populated by the idempotency infrastructure before invoking the handler
/// and is accessible via <see cref="IIdempotencyContextAccessor"/> during execution.
/// This record is immutable; all properties are init-only.
/// </remarks>
public sealed record IdempotencyContext
{
    /// <summary>
    /// Initializes a new instance of the <see cref="IdempotencyContext"/> record with default values.
    /// </summary>
    public IdempotencyContext()
    {
    }

    /// <summary>
    /// Gets the tenant identifier that partitions idempotency records for the current operation.
    /// </summary>
    public Guid TenantId { get; init; } = Guid.Empty;

    /// <summary>
    /// Gets the unique idempotency key identifying the current operation.
    /// </summary>
    public IdempotencyKey? Key { get; init; }

    /// <summary>
    /// Gets the functional scope or logical partition that isolates this operation's idempotency records.
    /// </summary>
    public string Scope { get; init; } = "default";

    /// <summary>
    /// Gets the ownership token issued when this instance successfully acquired the idempotency lease.
    /// </summary>
    /// <remarks><see langword="null"/> when the current execution is a replay of a cached response.</remarks>
    public Guid? OwnerToken { get; init; }

    /// <summary>
    /// Gets the fencing token version number issued with the ownership lease to detect zombie workers.
    /// </summary>
    /// <remarks><see langword="null"/> when the current execution is a replay of a cached response.</remarks>
    public int? ConcurrencyVersion { get; init; }

    /// <summary>
    /// Gets a value indicating whether the handler is being invoked as part of a cached response replay.
    /// </summary>
    public bool IsReplay { get; init; }

    /// <summary>
    /// Gets the active database connection associated with this operation, if any.
    /// </summary>
    [JsonIgnore]
    public System.Data.IDbConnection? Connection { get; init; }

    /// <summary>
    /// Gets the active database transaction associated with this operation, if any.
    /// </summary>
    [JsonIgnore]
    public System.Data.IDbTransaction? Transaction { get; init; }

    /// <summary>
    /// Gets the transactional context coordinating commit and rollback, if any.
    /// </summary>
    [JsonIgnore]
    public ITransactionContext? TransactionContext { get; init; }

    /// <summary>
    /// Returns a new <see cref="IdempotencyContext"/> with the specified connection and transaction.
    /// </summary>
    /// <param name="connection">The database connection participating in the operation.</param>
    /// <param name="transaction">The optional database transaction associated with the connection.</param>
    /// <returns>A new <see cref="IdempotencyContext"/> with the updated connection and transaction.</returns>
    [Pure]
    public IdempotencyContext WithTransaction(System.Data.IDbConnection connection, System.Data.IDbTransaction? transaction = null) =>
        this with { Connection = connection, Transaction = transaction };

    /// <summary>
    /// Returns a new <see cref="IdempotencyContext"/> with the specified transaction context.
    /// </summary>
    /// <param name="transactionContext">The transactional context coordinating database interactions.</param>
    /// <returns>A new <see cref="IdempotencyContext"/> with the updated transaction context.</returns>
    [Pure]
    public IdempotencyContext WithTransaction(ITransactionContext transactionContext) =>
        this with
        {
            TransactionContext = transactionContext,
            Connection = transactionContext?.Connection,
            Transaction = transactionContext?.Transaction
        };

    /// <summary>
    /// Creates a new <see cref="IdempotencyContext"/> representing an actively acquired idempotency lease.
    /// </summary>
    /// <param name="tenantId">The tenant identifier that partitions idempotency records.</param>
    /// <param name="scope">The functional scope or logical partition.</param>
    /// <param name="key">The unique idempotency key identifying the operation.</param>
    /// <param name="ownerToken">The ownership token issued for this lease.</param>
    /// <param name="concurrencyVersion">The concurrency version token issued with the lease.</param>
    /// <returns>An immutable <see cref="IdempotencyContext"/> configured for an acquired operation.</returns>
    public static IdempotencyContext CreateAcquired(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        Guid? ownerToken = null,
        int? concurrencyVersion = null) =>
        new()
        {
            TenantId = tenantId,
            Scope = scope,
            Key = key,
            OwnerToken = ownerToken,
            ConcurrencyVersion = concurrencyVersion,
            IsReplay = false
        };

    /// <summary>
    /// Creates a new <see cref="IdempotencyContext"/> representing an actively acquired idempotency lease with non-nullable tokens.
    /// </summary>
    /// <param name="tenantId">The tenant identifier that partitions idempotency records.</param>
    /// <param name="scope">The functional scope or logical partition.</param>
    /// <param name="key">The unique idempotency key identifying the operation.</param>
    /// <param name="ownerToken">The ownership token issued for this lease.</param>
    /// <param name="concurrencyVersion">The concurrency version token issued with the lease.</param>
    /// <returns>An immutable <see cref="IdempotencyContext"/> configured for an acquired operation.</returns>
    public static IdempotencyContext CreateAcquired(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        Guid ownerToken,
        int concurrencyVersion) =>
        CreateAcquired(tenantId, scope, key, (Guid?)ownerToken, (int?)concurrencyVersion);

    /// <summary>
    /// Creates a new <see cref="IdempotencyContext"/> representing a replayed cached execution.
    /// </summary>
    /// <param name="tenantId">The tenant identifier that partitions idempotency records.</param>
    /// <param name="scope">The functional scope or logical partition.</param>
    /// <param name="key">The unique idempotency key identifying the operation.</param>
    /// <returns>An immutable <see cref="IdempotencyContext"/> configured for a replayed operation.</returns>
    public static IdempotencyContext CreateReplayed(
        Guid tenantId,
        string scope,
        IdempotencyKey key) =>
        new()
        {
            TenantId = tenantId,
            Scope = scope,
            Key = key,
            OwnerToken = null,
            ConcurrencyVersion = null,
            IsReplay = true
        };

    /// <summary>
    /// Creates a new <see cref="IdempotencyContext"/> representing a replayed cached execution.
    /// </summary>
    /// <param name="tenantId">The tenant identifier that partitions idempotency records.</param>
    /// <param name="scope">The functional scope or logical partition.</param>
    /// <param name="key">The unique idempotency key identifying the operation.</param>
    /// <returns>An immutable <see cref="IdempotencyContext"/> configured for a replayed operation.</returns>
    public static IdempotencyContext CreateReplay(
        Guid tenantId,
        string scope,
        IdempotencyKey key) =>
        CreateReplayed(tenantId, scope, key);
}
