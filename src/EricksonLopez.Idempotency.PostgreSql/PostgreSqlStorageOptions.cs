// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Idempotency.PostgreSql;

/// <summary>
/// Configuration options specific to the PostgreSQL idempotency persistence store.
/// </summary>
public sealed class PostgreSqlStorageOptions
{
    /// <summary>
    /// Gets or sets a value indicating whether PostgreSQL session context (such as RLS plane, tenant, and company GUCs)
    /// is automatically propagated inside an explicit transaction when opening autonomous database connections.
    /// </summary>
    /// <value>
    /// <see langword="true"/> to propagate session variables automatically; otherwise, <see langword="false"/>. The default value is <see langword="true"/>.
    /// </value>
    public bool EnableSessionContextPropagation { get; set; } = true;

    /// <summary>
    /// Gets or sets the PostgreSQL GUC configuration variable name used to propagate the tenant identifier.
    /// </summary>
    /// <value>
    /// A non-whitespace GUC variable name when <see cref="EnableSessionContextPropagation"/> is <see langword="true"/>. The default value is <c>"app.current_tenant_id"</c>.
    /// </value>
    public string SessionContextSettingName { get; set; } = "app.current_tenant_id";

    /// <summary>
    /// Gets or sets the PostgreSQL GUC configuration variable name used to propagate the company identifier.
    /// </summary>
    /// <value>
    /// A non-whitespace GUC variable name when <see cref="EnableSessionContextPropagation"/> is <see langword="true"/>. The default value is <c>"app.current_company_id"</c>.
    /// </value>
    public string CompanyContextSettingName { get; set; } = "app.current_company_id";

    /// <summary>
    /// Gets or sets the PostgreSQL GUC configuration variable name used to propagate the security or execution plane.
    /// </summary>
    /// <value>
    /// A non-whitespace GUC variable name when <see cref="EnableSessionContextPropagation"/> is <see langword="true"/>. The default value is <c>"app.current_plane"</c>.
    /// </value>
    public string PlaneContextSettingName { get; set; } = "app.current_plane";

    /// <summary>
    /// Gets or sets a value indicating whether the session configuration is local to the transaction (<c>is_local = true</c>).
    /// </summary>
    /// <value>
    /// Must remain <see langword="true"/>; setting <see langword="false"/> fails closed during validation and initialization. The default value is <see langword="true"/>.
    /// </value>
    /// <remarks>
    /// Setting this property to <see langword="false"/> is strictly prohibited on pooled connections to prevent
    /// cross-tenant Row Level Security (RLS) pool contamination.
    /// </remarks>
    public bool SessionContextIsLocal { get; set; } = true;

    /// <summary>
    /// Gets or sets an optional delegate used to resolve multi-plane and multi-company session variables
    /// (<c>app.current_plane</c>, <c>app.current_tenant_id</c>, <c>app.current_company_id</c>) per autonomous operation.
    /// </summary>
    /// <value>
    /// A resolver delegate accepting a tenant <see cref="Guid"/>, or <see langword="null"/>. The default value is <see langword="null"/>.
    /// </value>
    public Func<Guid, PostgreSqlSessionVariables>? SessionVariablesResolver { get; set; }

    /// <summary>
    /// Gets or sets optional administrative PostgreSQL session variables propagated during
    /// <see cref="PostgreSqlIdempotencyStore.CleanupExpiredRecordsAsync"/> when RLS policies require
    /// an administrative plane or bypass context to purge expired rows across tenants.
    /// </summary>
    /// <value>
    /// A <see cref="PostgreSqlSessionVariables"/> struct specifying cleanup session variables. The default value is <see langword="default"/>.
    /// </value>
    public PostgreSqlSessionVariables CleanupSessionVariables { get; set; }

    /// <summary>
    /// Gets or sets the database command timeout for PostgreSQL storage operations.
    /// </summary>
    /// <value>
    /// A <see cref="TimeSpan"/> strictly greater than <see cref="TimeSpan.Zero"/>. The default value is <c>10</c> seconds.
    /// </value>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Validates fail-closed security invariants on the configured PostgreSQL storage options.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <see cref="SessionContextIsLocal"/> is <see langword="false"/>, or a required GUC variable name is empty when <see cref="EnableSessionContextPropagation"/> is <see langword="true"/>.
    /// </exception>
    public void EnsureValid()
    {
        if (!SessionContextIsLocal)
        {
            throw new InvalidOperationException(
                "Session-scoped PostgreSQL GUC propagation (SessionContextIsLocal = false) is strictly prohibited on pooled connections " +
                "to prevent cross-tenant Row Level Security (RLS) context contamination. SessionContextIsLocal must be true.");
        }

        if (EnableSessionContextPropagation)
        {
            if (string.IsNullOrWhiteSpace(SessionContextSettingName))
            {
                throw new InvalidOperationException("SessionContextSettingName cannot be null, empty, or whitespace when EnableSessionContextPropagation is true.");
            }

            if (string.IsNullOrWhiteSpace(CompanyContextSettingName))
            {
                throw new InvalidOperationException("CompanyContextSettingName cannot be null, empty, or whitespace when EnableSessionContextPropagation is true.");
            }

            if (string.IsNullOrWhiteSpace(PlaneContextSettingName))
            {
                throw new InvalidOperationException("PlaneContextSettingName cannot be null, empty, or whitespace when EnableSessionContextPropagation is true.");
            }
        }
    }
}
