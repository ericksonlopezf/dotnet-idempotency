// Copyright © Erickson Lopez. MIT License.
using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace EricksonLopez.Idempotency.PostgreSql;

/// <summary>
/// Defines the contract for propagating transaction-local PostgreSQL session context variables
/// (such as RLS plane, tenant, and company identifiers) onto active database transactions.
/// </summary>
public interface IPostgreSqlSessionContext
{
    /// <summary>
    /// Sets the PostgreSQL transaction-local configuration variable for the specified tenant identifier.
    /// </summary>
    /// <param name="connection">The open PostgreSQL connection.</param>
    /// <param name="tenantId">The tenant identifier value to set.</param>
    /// <param name="isLocal">
    /// Optional flag indicating whether the setting is local to the transaction.
    /// Must be <see langword="true"/> or <see langword="null"/>; passing <see langword="false"/> fails closed with <see cref="InvalidOperationException"/>.
    /// </param>
    /// <param name="transaction">The active PostgreSQL transaction to bind the <c>set_config(..., true)</c> command to.</param>
    /// <param name="cancellationToken">A token that can be used to cancel the asynchronous operation.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous (or synchronously completed) operation.</returns>
    ValueTask SetSessionContextAsync(
        NpgsqlConnection connection,
        string tenantId,
        bool? isLocal = null,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Propagates multiple transaction-local PostgreSQL GUC variables (<c>app.current_plane</c>,
    /// <c>app.current_tenant_id</c>, <c>app.current_company_id</c>, and any additional variables)
    /// inside the active <paramref name="transaction"/> using <c>set_config(..., true)</c>.
    /// </summary>
    /// <param name="connection">The open database connection.</param>
    /// <param name="transaction">The active database transaction whose completion resets all local GUCs.</param>
    /// <param name="variables">The resolved session variables to apply.</param>
    /// <param name="cancellationToken">A token that can be used to cancel the asynchronous operation.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous (or synchronously completed) operation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="connection"/> or <paramref name="transaction"/> is <see langword="null"/>.</exception>
    ValueTask SetSessionVariablesAsync(
        DbConnection connection,
        DbTransaction transaction,
        PostgreSqlSessionVariables variables,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);

        if (!variables.HasAnyValue)
        {
            return ValueTask.CompletedTask;
        }

        if (connection is NpgsqlConnection npgConn && transaction is NpgsqlTransaction npgTx)
        {
            return SetSessionContextAsync(
                npgConn,
                variables.TenantId ?? string.Empty,
                isLocal: true,
                transaction: npgTx,
                cancellationToken: cancellationToken);
        }

        return ValueTask.CompletedTask;
    }
}
