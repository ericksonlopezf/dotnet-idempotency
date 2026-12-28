// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Extends <see cref="IIdempotencyStore"/> with the ability to participate in an existing database transaction,
/// enabling atomic coordination with domain operations in the Outbox and CQRS transactional patterns.
/// </summary>
/// <remarks>
/// <para>
/// Implementing stores that use relational databases (PostgreSQL, SQL Server, MySql, MariaDB, Oracle, SQLite)
/// implement this interface to allow the caller to share an existing open <see cref="IDbConnection"/> and
/// optional <see cref="IDbTransaction"/> with the idempotency store operations.
/// </para>
/// <para>
/// When <c>connection</c> and <c>transaction</c> are provided, the store uses them directly
/// without opening a new connection. This ensures that the idempotency record mutation participates in the
/// same ACID database transaction as the caller's domain operation.
/// </para>
/// <para>
/// Passing a <see langword="null"/> or closed <c>connection</c> throws an exception (fail-closed) rather than
/// silently degrading to an autonomous connection.
/// </para>
/// <para>
/// See <c>docs/transaction-integration.md</c> and <c>docs/adr/adr-011-transactional-store-participation.md</c>
/// for the architectural rationale and usage patterns.
/// </para>
/// </remarks>
/// <example>
/// <code lang="csharp">
/// // Outbox + Idempotency atomic pattern
/// await using var conn = await dataSource.OpenConnectionAsync(ct);
/// await using var tx = await conn.BeginTransactionAsync(ct);
///
/// // 1. Domain operation
/// await domainRepository.SaveAsync(order, conn, tx, ct);
///
/// // 2. Outbox message
/// await outboxWriter.WriteAsync(orderPlacedEvent, conn, tx, ct);
///
/// // 3. Mark idempotency as completed — same transaction, verifying fencing token!
/// var completed = await txStore.MarkCompletedAsync(
///     tenantId, scope, key, ownerToken, version,
///     statusCode, headers, body, retention, conn, tx, ct);
/// if (!completed)
/// {
///     await tx.RollbackAsync(ct);
///     throw new IdempotencyLeaseExpiredException(key.Value);
/// }
///
/// await tx.CommitAsync(ct);
/// </code>
/// </example>
public interface ITransactionalIdempotencyStore : IIdempotencyStore
{
    /// <summary>
    /// Atomically marks an in-flight idempotency record as completed within the provided database transaction,
    /// storing the produced response payload.
    /// </summary>
    /// <param name="tenantId">The unique identifier of the tenant.</param>
    /// <param name="scope">The functional scope of the operation.</param>
    /// <param name="key">The idempotency key.</param>
    /// <param name="ownerToken">The ownership token issued during key acquisition.</param>
    /// <param name="concurrencyVersion">The concurrency version issued during key acquisition.</param>
    /// <param name="statusCode">The HTTP or logical status code to cache.</param>
    /// <param name="headers">The response headers to cache.</param>
    /// <param name="responseBody">The serialized response body bytes to cache.</param>
    /// <param name="retentionDuration">The retention duration for the completed record.</param>
    /// <param name="connection">
    /// An existing open <see cref="IDbConnection"/> to use. Must not be <see langword="null"/>.
    /// The store will use this connection without opening a new one.
    /// </param>
    /// <param name="transaction">
    /// An optional active <see cref="IDbTransaction"/> the operation should participate in.
    /// If <see langword="null"/>, the operation runs without a transaction but still uses the provided connection.
    /// </param>
    /// <param name="cancellationToken">A token that can be used to cancel the asynchronous operation.</param>
    /// <returns>
    /// A task representing the asynchronous operation. The task result contains <see langword="true"/> if the record was
    /// successfully updated; otherwise, <see langword="false"/> (fencing token mismatch or owner mismatch).
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="connection"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="connection"/> is not open, or <paramref name="transaction"/> is invalid or does not belong to <paramref name="connection"/>.</exception>
    Task<bool> MarkCompletedAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        Guid ownerToken,
        int concurrencyVersion,
        int statusCode,
        IReadOnlyDictionary<string, string[]> headers,
        ReadOnlyMemory<byte> responseBody,
        TimeSpan retentionDuration,
        IDbConnection connection,
        IDbTransaction? transaction,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically marks an in-flight idempotency record as failed within the provided database transaction,
    /// enabling subsequent retries depending on policy.
    /// </summary>
    /// <param name="tenantId">The unique identifier of the tenant.</param>
    /// <param name="scope">The functional scope of the operation.</param>
    /// <param name="key">The idempotency key.</param>
    /// <param name="ownerToken">The ownership token issued during key acquisition.</param>
    /// <param name="concurrencyVersion">The concurrency version issued during key acquisition.</param>
    /// <param name="connection">
    /// An existing open <see cref="IDbConnection"/> to use. Must not be <see langword="null"/>.
    /// </param>
    /// <param name="transaction">
    /// An optional active <see cref="IDbTransaction"/> the operation should participate in.
    /// If <see langword="null"/>, the operation runs without a transaction but still uses the provided connection.
    /// </param>
    /// <param name="cancellationToken">A token that can be used to cancel the asynchronous operation.</param>
    /// <returns>
    /// A task representing the asynchronous operation. The task result contains <see langword="true"/> if the record
    /// was successfully marked as failed; otherwise, <see langword="false"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="connection"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="connection"/> is not open, or <paramref name="transaction"/> is invalid or does not belong to <paramref name="connection"/>.</exception>
    Task<bool> MarkFailedAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        Guid ownerToken,
        int concurrencyVersion,
        IDbConnection connection,
        IDbTransaction? transaction,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Attempts to acquire exclusive execution ownership for an idempotency key within the specified database transaction.
    /// </summary>
    /// <param name="tenantId">The unique identifier of the tenant.</param>
    /// <param name="scope">The functional scope or partition of the operation.</param>
    /// <param name="key">The unique idempotency key.</param>
    /// <param name="fingerprint">The cryptographic fingerprint representing the canonical request.</param>
    /// <param name="leaseDuration">The duration for which the ownership lease remains valid before considering it stale.</param>
    /// <param name="retentionDuration">The retention period for retaining completed records.</param>
    /// <param name="connection">An existing open database connection to use.</param>
    /// <param name="transaction">An optional active database transaction to participate in.</param>
    /// <param name="cancellationToken">A token that can be used to cancel the asynchronous operation.</param>
    /// <returns>
    /// A task representing the asynchronous operation. The task result contains the <see cref="IdempotencyClaimResult"/>
    /// indicating whether ownership was acquired, if a cached response is available for replay, or if a conflict occurred.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="connection"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="connection"/> is not open, or <paramref name="transaction"/> is invalid or does not belong to <paramref name="connection"/>.</exception>
    Task<IdempotencyClaimResult> TryAcquireAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        string fingerprint,
        TimeSpan leaseDuration,
        TimeSpan retentionDuration,
        IDbConnection connection,
        IDbTransaction? transaction,
        CancellationToken cancellationToken = default);
}
