// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Npgsql;

namespace EricksonLopez.Idempotency.PostgreSql;

/// <summary>
/// Executes strictly transaction-local PostgreSQL <c>set_config(..., true)</c> statements to establish
/// Row Level Security (RLS) context variables without contaminating pooled connections.
/// </summary>
public sealed class PostgreSqlSessionContext : IPostgreSqlSessionContext
{
    private readonly PostgreSqlStorageOptions _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="PostgreSqlSessionContext"/> class with explicit options.
    /// </summary>
    /// <param name="options">The storage options.</param>
    /// <exception cref="InvalidOperationException"><paramref name="options"/> specifies <c>SessionContextIsLocal = false</c>.</exception>
    public PostgreSqlSessionContext(PostgreSqlStorageOptions? options = null)
    {
        _options = options ?? new PostgreSqlStorageOptions();
        _options.EnsureValid();
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PostgreSqlSessionContext"/> class from configured options.
    /// </summary>
    /// <param name="optionsAccessor">The options accessor.</param>
    /// <exception cref="InvalidOperationException">The resolved options fail fail-closed validation invariants.</exception>
    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public PostgreSqlSessionContext(IOptions<PostgreSqlStorageOptions> optionsAccessor)
        : this(optionsAccessor?.Value)
    {
    }

    /// <inheritdoc />
    public ValueTask SetSessionContextAsync(
        NpgsqlConnection connection,
        string tenantId,
        bool? isLocal = null,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var effectiveIsLocal = isLocal ?? _options.SessionContextIsLocal;
        if (!effectiveIsLocal)
        {
            throw new InvalidOperationException(
                "Session-scoped PostgreSQL GUC propagation (is_local = false) is strictly prohibited on pooled connections " +
                "to prevent cross-tenant RLS context contamination. Use transaction-local propagation (is_local = true) inside an active transaction.");
        }

        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return ValueTask.CompletedTask;
        }

        if (transaction is null)
        {
            throw new InvalidOperationException(
                "Transaction-local PostgreSQL GUC propagation (set_config with is_local = true) requires a non-null NpgsqlTransaction " +
                "so settings apply across all statements in the unit of work and reset deterministically upon transaction end.");
        }

        return SetSessionVariablesAsync(
            connection,
            transaction,
            new PostgreSqlSessionVariables(TenantId: tenantId),
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask SetSessionVariablesAsync(
        DbConnection connection,
        DbTransaction transaction,
        PostgreSqlSessionVariables variables,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        _options.EnsureValid();

        if (!variables.HasAnyValue)
        {
            return;
        }

        var entries = new List<(string Name, string Value)>(4);

        if (!string.IsNullOrWhiteSpace(variables.Plane))
        {
            entries.Add((_options.PlaneContextSettingName, variables.Plane));
        }

        if (!string.IsNullOrWhiteSpace(variables.TenantId))
        {
            entries.Add((_options.SessionContextSettingName, variables.TenantId));
        }

        if (!string.IsNullOrWhiteSpace(variables.CompanyId))
        {
            entries.Add((_options.CompanyContextSettingName, variables.CompanyId));
        }

        if (variables.AdditionalSettings is not null)
        {
            foreach (var kvp in variables.AdditionalSettings)
            {
                if (!string.IsNullOrWhiteSpace(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value))
                {
                    entries.Add((kvp.Key, kvp.Value));
                }
            }
        }

        if (entries.Count == 0)
        {
            return;
        }

        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        var sqlBuilder = new StringBuilder("SELECT ");
        for (int i = 0; i < entries.Count; i++)
        {
            if (i > 0)
            {
                sqlBuilder.Append(", ");
            }

            // Defense-in-depth: `true` is hardcoded directly into the SQL literal so `is_local = false` can NEVER be emitted.
            sqlBuilder.Append("set_config(@SettingName").Append(i).Append(", @SettingValue").Append(i).Append(", true)");
        }
        sqlBuilder.Append(';');

        await using DbCommand cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sqlBuilder.ToString();
        cmd.CommandTimeout = Math.Max(1, (int)Math.Ceiling(_options.CommandTimeout.TotalSeconds));

        for (int i = 0; i < entries.Count; i++)
        {
            AddStringParameter(cmd, $"@SettingName{i}", entries[i].Name);
            AddStringParameter(cmd, $"@SettingValue{i}", entries[i].Value);
        }

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddStringParameter(DbCommand cmd, string parameterName, string value)
    {
        var param = cmd.CreateParameter();
        param.ParameterName = parameterName;
        param.DbType = DbType.String;
        param.Value = value;
        cmd.Parameters.Add(param);
    }
}
