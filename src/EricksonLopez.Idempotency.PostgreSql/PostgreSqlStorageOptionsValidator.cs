// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace EricksonLopez.Idempotency.PostgreSql;

/// <summary>
/// Enforces fail-closed validation invariants on <see cref="PostgreSqlStorageOptions"/> at host startup.
/// </summary>
public sealed class PostgreSqlStorageOptionsValidator : IValidateOptions<PostgreSqlStorageOptions>
{
    /// <summary>
    /// Validates the specified <see cref="PostgreSqlStorageOptions"/> instance against transaction-local GUC,
    /// non-empty setting name, and positive command timeout invariants.
    /// </summary>
    /// <param name="name">The name of the options instance being validated.</param>
    /// <param name="options">The <see cref="PostgreSqlStorageOptions"/> instance to validate.</param>
    /// <returns>
    /// <see cref="ValidateOptionsResult.Success"/> if all invariants hold; otherwise, a failed
    /// <see cref="ValidateOptionsResult"/> containing all detected configuration errors.
    /// </returns>
    public ValidateOptionsResult Validate(string? name, PostgreSqlStorageOptions options)
    {
        if (options is null)
        {
            return ValidateOptionsResult.Fail("PostgreSqlStorageOptions instance cannot be null.");
        }

        var failures = new List<string>();

        if (!options.SessionContextIsLocal)
        {
            failures.Add(
                "Session-scoped PostgreSQL GUC propagation (SessionContextIsLocal = false) is strictly prohibited on pooled connections " +
                "to prevent cross-tenant Row Level Security (RLS) context contamination. SessionContextIsLocal must be true.");
        }

        if (options.EnableSessionContextPropagation)
        {
            if (string.IsNullOrWhiteSpace(options.SessionContextSettingName))
            {
                failures.Add("SessionContextSettingName cannot be null, empty, or whitespace.");
            }

            if (string.IsNullOrWhiteSpace(options.CompanyContextSettingName))
            {
                failures.Add("CompanyContextSettingName cannot be null, empty, or whitespace.");
            }

            if (string.IsNullOrWhiteSpace(options.PlaneContextSettingName))
            {
                failures.Add("PlaneContextSettingName cannot be null, empty, or whitespace.");
            }
        }

        if (options.CommandTimeout <= TimeSpan.Zero)
        {
            failures.Add($"CommandTimeout must be strictly positive (greater than TimeSpan.Zero). Value: {options.CommandTimeout}.");
        }

        return failures.Count > 0
            ? ValidateOptionsResult.Fail(failures)
            : ValidateOptionsResult.Success;
    }
}
