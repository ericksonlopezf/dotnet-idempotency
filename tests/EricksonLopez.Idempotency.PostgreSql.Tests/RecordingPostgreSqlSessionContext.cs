// Copyright © Erickson Lopez. MIT License.
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace EricksonLopez.Idempotency.PostgreSql.Tests;

public sealed class RecordingPostgreSqlSessionContext : IPostgreSqlSessionContext
{
    public List<(string TenantId, bool? IsLocal, NpgsqlTransaction? Transaction)> Invocations { get; } = new();

    public List<(PostgreSqlSessionVariables Variables, DbTransaction Transaction)> VariableInvocations { get; } = new();

    public ValueTask SetSessionContextAsync(
        NpgsqlConnection connection,
        string tenantId,
        bool? isLocal = null,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        Invocations.Add((tenantId, isLocal, transaction));
        return ValueTask.CompletedTask;
    }

    public ValueTask SetSessionVariablesAsync(
        DbConnection connection,
        DbTransaction transaction,
        PostgreSqlSessionVariables variables,
        CancellationToken cancellationToken = default)
    {
        VariableInvocations.Add((variables, transaction));
        return ValueTask.CompletedTask;
    }
}
