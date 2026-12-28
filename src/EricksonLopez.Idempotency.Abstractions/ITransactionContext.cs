// Copyright © Erickson Lopez. MIT License.
using System.Data;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Defines a contract that encapsulates an active database connection and transaction, coordinating atomic commit and rollback operations.
/// </summary>
public interface ITransactionContext
{
    /// <summary>
    /// Gets the active database connection.
    /// </summary>
    IDbConnection Connection { get; }

    /// <summary>
    /// Gets the active database transaction, or <see langword="null"/> if uncommitted on connection.
    /// </summary>
    IDbTransaction? Transaction { get; }

    /// <summary>
    /// Asynchronously commits the database transaction.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous commit operation.</returns>
    Task CommitAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Asynchronously rolls back the database transaction.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous rollback operation.</returns>
    Task RollbackAsync(CancellationToken cancellationToken = default);
}
