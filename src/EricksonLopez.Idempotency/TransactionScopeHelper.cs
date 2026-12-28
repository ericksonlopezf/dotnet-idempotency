// Copyright © Erickson Lopez. MIT License.
using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Provides helper methods for suppressing ambient TransactionScope enrollment on autonomous database connections,
/// preventing MSDTC / distributed transaction escalation on Linux and macOS.
/// </summary>
internal static class TransactionScopeHelper
{
    /// <summary>
    /// Opens a database connection with ambient TransactionScope enrollment suppressed.
    /// </summary>
    /// <param name="connection">The database connection to open.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    public static async Task OpenAutonomousConnectionAsync(
        DbConnection connection,
        CancellationToken cancellationToken = default)
    {
        if (Transaction.Current is not null)
        {
            using (new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Opens a connection from a provider data source with ambient TransactionScope enrollment suppressed.
    /// </summary>
    /// <typeparam name="TConnection">The type of the connection.</typeparam>
    /// <param name="openConnectionFunc">A factory delegate that opens the connection asynchronously.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>The opened database connection.</returns>
    public static async Task<TConnection> OpenAutonomousConnectionAsync<TConnection>(
        Func<CancellationToken, Task<TConnection>> openConnectionFunc,
        CancellationToken cancellationToken = default)
        where TConnection : DbConnection
    {
        if (Transaction.Current is not null)
        {
            using (new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
            {
                return await openConnectionFunc(cancellationToken).ConfigureAwait(false);
            }
        }

        return await openConnectionFunc(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens a connection from a provider data source returning ValueTask with ambient TransactionScope enrollment suppressed.
    /// </summary>
    /// <typeparam name="TConnection">The type of the connection.</typeparam>
    /// <param name="openConnectionFunc">A factory delegate that opens the connection asynchronously.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>The opened database connection.</returns>
    public static async Task<TConnection> OpenAutonomousConnectionAsync<TConnection>(
        Func<CancellationToken, ValueTask<TConnection>> openConnectionFunc,
        CancellationToken cancellationToken = default)
        where TConnection : DbConnection
    {
        if (Transaction.Current is not null)
        {
            using (new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
            {
                return await openConnectionFunc(cancellationToken).ConfigureAwait(false);
            }
        }

        return await openConnectionFunc(cancellationToken).ConfigureAwait(false);
    }
}
