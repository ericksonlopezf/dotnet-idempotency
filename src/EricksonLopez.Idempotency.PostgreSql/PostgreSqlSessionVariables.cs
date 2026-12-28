// Copyright © Erickson Lopez. MIT License.
using System.Collections.Generic;

namespace EricksonLopez.Idempotency.PostgreSql;

/// <summary>
/// Represents the transaction-scoped PostgreSQL session configuration variables (GUCs)
/// propagated before executing idempotency store operations under Row Level Security (RLS).
/// </summary>
/// <param name="TenantId">The optional tenant identifier value (<c>app.current_tenant_id</c>).</param>
/// <param name="CompanyId">The optional company identifier value (<c>app.current_company_id</c>).</param>
/// <param name="Plane">The optional execution plane identifier (<c>app.current_plane</c>, e.g., <c>TENANT</c> or <c>CONTROL</c>).</param>
/// <param name="AdditionalSettings">Optional additional custom PostgreSQL GUC variable name/value pairs to set transaction-locally.</param>
public readonly record struct PostgreSqlSessionVariables(
    string? TenantId = null,
    string? CompanyId = null,
    string? Plane = null,
    IReadOnlyDictionary<string, string?>? AdditionalSettings = null)
{
    /// <summary>
    /// Gets a value indicating whether at least one non-whitespace session variable is populated.
    /// </summary>
    public bool HasAnyValue
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(TenantId) ||
                !string.IsNullOrWhiteSpace(CompanyId) ||
                !string.IsNullOrWhiteSpace(Plane))
            {
                return true;
            }

            if (AdditionalSettings is not null)
            {
                foreach (var kvp in AdditionalSettings)
                {
                    if (!string.IsNullOrWhiteSpace(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }
}
