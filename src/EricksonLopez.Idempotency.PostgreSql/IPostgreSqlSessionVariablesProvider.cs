// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Idempotency.PostgreSql;

/// <summary>
/// Defines a service provider interface (SPI) for resolving ambient multi-plane, tenant, and company
/// PostgreSQL session variables when opening autonomous idempotency persistence transactions.
/// </summary>
public interface IPostgreSqlSessionVariablesProvider
{
    /// <summary>
    /// Resolves the transaction-local PostgreSQL session variables for the current execution context.
    /// </summary>
    /// <param name="tenantId">The tenant identifier passed to the idempotency store operation.</param>
    /// <returns>The resolved <see cref="PostgreSqlSessionVariables"/> to propagate via <c>set_config(..., true)</c>.</returns>
    PostgreSqlSessionVariables ResolveSessionVariables(Guid tenantId);
}
