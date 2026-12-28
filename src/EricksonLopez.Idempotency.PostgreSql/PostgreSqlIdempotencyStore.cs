// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace EricksonLopez.Idempotency.PostgreSql;

/// <summary>
/// Provides a PostgreSQL persistence store implementation for <see cref="IIdempotencyStore"/> and
/// <see cref="ITransactionalIdempotencyStore"/> using <see cref="NpgsqlDataSource"/> and pure ADO.NET.
/// </summary>
public sealed class PostgreSqlIdempotencyStore : ITransactionalIdempotencyStore
{
    private readonly Func<CancellationToken, ValueTask<DbConnection>> _autonomousConnectionFactory;
    private readonly TimeSpan _commandTimeout;
    private readonly PostgreSqlStorageOptions _options;
    private readonly IPostgreSqlSessionContext _sessionContext;
    private readonly IPostgreSqlSessionVariablesProvider? _sessionVariablesProvider;

    private const string InsertCommandSql = """
        INSERT INTO idempotency_records (
            id, tenant_id, scope, idempotency_key, fingerprint, status,
            owner_token, concurrency_version, created_at_utc, lease_expires_at_utc, retention_expires_at_utc
        )
        VALUES (
            @Id, @TenantId, @Scope, @Key, @Fingerprint, 1,
            @OwnerToken, 1,
            clock_timestamp(),
            clock_timestamp() + (@LeaseDurationMs * INTERVAL '1 millisecond'),
            clock_timestamp() + (@RetentionDurationSeconds * INTERVAL '1 second')
        )
        ON CONFLICT (tenant_id, scope, idempotency_key) DO NOTHING;
        """;

    private const string SelectExistingSql = """
        SELECT id AS Id,
               tenant_id AS TenantId,
               scope AS Scope,
               idempotency_key AS IdempotencyKey,
               fingerprint AS Fingerprint,
               status AS Status,
               owner_token AS OwnerToken,
               concurrency_version AS ConcurrencyVersion,
               response_status_code AS ResponseStatusCode,
               response_headers AS ResponseHeaders,
               response_body AS ResponseBody,
               created_at_utc AS CreatedAtUtc,
               lease_expires_at_utc AS LeaseExpiresAtUtc,
               completed_at_utc AS CompletedAtUtc,
               retention_expires_at_utc AS RetentionExpiresAtUtc,
               clock_timestamp() AS ServerUtcNow
        FROM idempotency_records
        WHERE tenant_id = @TenantId AND scope = @Scope AND idempotency_key = @Key;
        """;

    private const string StealLeaseSql = """
        UPDATE idempotency_records
        SET owner_token = @NewOwnerToken,
            concurrency_version = concurrency_version + 1,
            status = 1,
            fingerprint = @Fingerprint,
            response_status_code = NULL,
            response_headers = NULL,
            response_body = NULL,
            completed_at_utc = NULL,
            lease_expires_at_utc = clock_timestamp() + (@LeaseDurationMs * INTERVAL '1 millisecond'),
            retention_expires_at_utc = clock_timestamp() + (@RetentionDurationSeconds * INTERVAL '1 second'),
            created_at_utc = clock_timestamp()
        WHERE tenant_id = @TenantId
          AND scope = @Scope
          AND idempotency_key = @Key
          AND concurrency_version = @ExpectedVersion
          AND (
              (status = 1 AND lease_expires_at_utc < clock_timestamp())
              OR status = 3
              OR (status = 2 AND retention_expires_at_utc < clock_timestamp())
          )
        RETURNING concurrency_version;
        """;

    private const string MarkCompletedSql = """
        UPDATE idempotency_records
        SET status = 2,
            response_status_code = @StatusCode,
            response_headers = @Headers::jsonb,
            response_body = @ResponseBody,
            completed_at_utc = clock_timestamp(),
            retention_expires_at_utc = clock_timestamp() + (@RetentionDurationSeconds * INTERVAL '1 second')
        WHERE tenant_id = @TenantId
          AND scope = @Scope
          AND idempotency_key = @Key
          AND owner_token = @OwnerToken
          AND concurrency_version = @ConcurrencyVersion
          AND status = 1;
        """;

    private const string MarkFailedSql = """
        UPDATE idempotency_records
        SET status = 3,
            completed_at_utc = clock_timestamp()
        WHERE tenant_id = @TenantId
          AND scope = @Scope
          AND idempotency_key = @Key
          AND owner_token = @OwnerToken
          AND concurrency_version = @ConcurrencyVersion
          AND status = 1;
        """;

    internal const string StealLeaseSqlText = StealLeaseSql;
    internal const string MarkFailedSqlText = MarkFailedSql;

    private const string CleanupBatchSql = """
        DELETE FROM idempotency_records
        WHERE (tenant_id, scope, idempotency_key) IN (
            SELECT tenant_id, scope, idempotency_key
            FROM idempotency_records
            WHERE retention_expires_at_utc < clock_timestamp()
              AND (status <> 1 OR lease_expires_at_utc < clock_timestamp())
            LIMIT @BatchSize
        );
        """;

    /// <summary>
    /// Initializes a new instance of the <see cref="PostgreSqlIdempotencyStore"/> class with the specified data source and optional command timeout.
    /// </summary>
    /// <param name="dataSource">The PostgreSQL data source.</param>
    /// <param name="commandTimeout">The optional command timeout. Defaults to 10 seconds.</param>
    /// <exception cref="ArgumentNullException"><paramref name="dataSource"/> is <see langword="null"/>.</exception>
    public PostgreSqlIdempotencyStore(NpgsqlDataSource dataSource, TimeSpan? commandTimeout = null)
        : this(dataSource, new PostgreSqlStorageOptions { CommandTimeout = commandTimeout ?? TimeSpan.FromSeconds(10) }, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PostgreSqlIdempotencyStore"/> class from configured options.
    /// </summary>
    /// <param name="dataSource">The PostgreSQL data source.</param>
    /// <param name="options">The idempotency options.</param>
    /// <exception cref="ArgumentNullException"><paramref name="dataSource"/> is <see langword="null"/>.</exception>
    public PostgreSqlIdempotencyStore(NpgsqlDataSource dataSource, IdempotencyOptions? options)
        : this(dataSource, options?.CommandTimeout)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PostgreSqlIdempotencyStore"/> class with PostgreSQL options and optional session context.
    /// </summary>
    /// <param name="dataSource">The PostgreSQL data source.</param>
    /// <param name="storageOptions">The PostgreSQL storage options.</param>
    /// <param name="sessionContext">The optional PostgreSQL session context for RLS propagation.</param>
    /// <param name="sessionVariablesProvider">The optional provider resolving multi-plane and multi-company session variables.</param>
    /// <exception cref="ArgumentNullException"><paramref name="dataSource"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="storageOptions"/> fails fail-closed validation invariants.</exception>
    public PostgreSqlIdempotencyStore(
        NpgsqlDataSource dataSource,
        PostgreSqlStorageOptions? storageOptions,
        IPostgreSqlSessionContext? sessionContext = null,
        IPostgreSqlSessionVariablesProvider? sessionVariablesProvider = null)
        : this(
             CreateDataSourceConnectionFactory(dataSource),
            storageOptions,
            sessionContext,
            sessionVariablesProvider)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PostgreSqlIdempotencyStore"/> class with configured options accessor and optional session context.
    /// </summary>
    /// <param name="dataSource">The PostgreSQL data source.</param>
    /// <param name="optionsAccessor">The PostgreSQL storage options accessor.</param>
    /// <param name="sessionContext">The optional PostgreSQL session context for RLS propagation.</param>
    /// <param name="sessionVariablesProvider">The optional provider resolving multi-plane and multi-company session variables.</param>
    /// <exception cref="ArgumentNullException"><paramref name="dataSource"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The resolved <see cref="PostgreSqlStorageOptions"/> fails fail-closed validation invariants.</exception>
    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public PostgreSqlIdempotencyStore(
        NpgsqlDataSource dataSource,
        Microsoft.Extensions.Options.IOptions<PostgreSqlStorageOptions>? optionsAccessor,
        IPostgreSqlSessionContext? sessionContext = null,
        IPostgreSqlSessionVariablesProvider? sessionVariablesProvider = null)
        : this(dataSource, optionsAccessor?.Value, sessionContext, sessionVariablesProvider)
    {
    }

    private PostgreSqlIdempotencyStore(
        Func<CancellationToken, ValueTask<DbConnection>> autonomousConnectionFactory,
        PostgreSqlStorageOptions? storageOptions,
        IPostgreSqlSessionContext? sessionContext,
        IPostgreSqlSessionVariablesProvider? sessionVariablesProvider)
    {
        ArgumentNullException.ThrowIfNull(autonomousConnectionFactory);
        _autonomousConnectionFactory = autonomousConnectionFactory;
        _options = storageOptions ?? new PostgreSqlStorageOptions();
        _options.EnsureValid();
        _commandTimeout = _options.CommandTimeout > TimeSpan.Zero ? _options.CommandTimeout : TimeSpan.FromSeconds(10);
        _sessionContext = sessionContext ?? new PostgreSqlSessionContext(_options);
        _sessionVariablesProvider = sessionVariablesProvider;
    }

    internal static PostgreSqlIdempotencyStore CreateForTesting(
        Func<CancellationToken, ValueTask<DbConnection>> autonomousConnectionFactory,
        PostgreSqlStorageOptions? storageOptions = null,
        IPostgreSqlSessionContext? sessionContext = null,
        IPostgreSqlSessionVariablesProvider? sessionVariablesProvider = null) =>
        new(autonomousConnectionFactory, storageOptions, sessionContext, sessionVariablesProvider);

    private static Func<CancellationToken, ValueTask<DbConnection>> CreateDataSourceConnectionFactory(NpgsqlDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        return async ct => await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
    }

    private async Task<TResult> ExecuteInAutonomousTransactionAsync<TResult>(
        Guid tenantId,
        Func<DbConnection, DbTransaction, int, CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken)
    {
        _options.EnsureValid();
        var timeoutSeconds = Math.Max(1, (int)Math.Ceiling(_commandTimeout.TotalSeconds));

        await using DbConnection connection = await TransactionScopeHelper.OpenAutonomousConnectionAsync(
            _autonomousConnectionFactory,
            cancellationToken).ConfigureAwait(false);

        await using DbTransaction transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken).ConfigureAwait(false);

        if (_options.EnableSessionContextPropagation)
        {
            var variables = ResolveSessionVariables(tenantId);
            if (variables.HasAnyValue)
            {
                await _sessionContext.SetSessionVariablesAsync(
                    connection,
                    transaction,
                    variables,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        var result = await operation(connection, transaction, timeoutSeconds, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private PostgreSqlSessionVariables ResolveSessionVariables(Guid tenantId)
    {
        if (tenantId == Guid.Empty && _options.CleanupSessionVariables.HasAnyValue)
        {
            return _options.CleanupSessionVariables;
        }

        var resolved = _sessionVariablesProvider?.ResolveSessionVariables(tenantId)
            ?? _options.SessionVariablesResolver?.Invoke(tenantId)
            ?? default;

        if (string.IsNullOrWhiteSpace(resolved.TenantId) && tenantId != Guid.Empty)
        {
            resolved = resolved with { TenantId = tenantId.ToString("D") };
        }

        return resolved;
    }

    /// <inheritdoc />
    public Task<IdempotencyClaimResult> TryAcquireAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        string fingerprint,
        TimeSpan leaseDuration,
        TimeSpan retentionDuration,
        CancellationToken cancellationToken = default) =>
        ExecuteInAutonomousTransactionAsync(
            tenantId,
            (connection, transaction, timeoutSeconds, ct) => TryAcquireCoreAsync(
                connection, transaction, tenantId, scope, key, fingerprint, leaseDuration, retentionDuration, timeoutSeconds, ct),
            cancellationToken);

    /// <inheritdoc />
    public Task<IdempotencyClaimResult> TryAcquireAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        string fingerprint,
        TimeSpan leaseDuration,
        TimeSpan retentionDuration,
        IDbConnection connection,
        IDbTransaction? transaction,
        CancellationToken cancellationToken = default) =>
        TryAcquireCoreAsync(
            connection, transaction, tenantId, scope, key, fingerprint, leaseDuration, retentionDuration,
            Math.Max(1, (int)Math.Ceiling(_commandTimeout.TotalSeconds)), cancellationToken);

    internal static async Task<IdempotencyClaimResult> TryAcquireCoreAsync(
        IDbConnection connection,
        IDbTransaction? transaction,
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        string fingerprint,
        TimeSpan leaseDuration,
        TimeSpan retentionDuration,
        CancellationToken cancellationToken = default) =>
        await TryAcquireCoreAsync(
            connection, transaction, tenantId, scope, key, fingerprint, leaseDuration, retentionDuration,
            10, cancellationToken).ConfigureAwait(false);

    internal static async Task<IdempotencyClaimResult> TryAcquireCoreAsync(
        IDbConnection connection,
        IDbTransaction? transaction,
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        string fingerprint,
        TimeSpan leaseDuration,
        TimeSpan retentionDuration,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var ownerToken = Guid.NewGuid();
        var recordId = Guid.NewGuid();

        // 1. Try INSERT
        try
        {
            await using var insertCmd = CreateCommand(connection, transaction, InsertCommandSql, commandTimeoutSeconds);
            AddParameter(insertCmd, "@Id", DbType.Guid, recordId);
            AddParameter(insertCmd, "@TenantId", DbType.Guid, tenantId);
            AddParameter(insertCmd, "@Scope", DbType.String, scope);
            AddParameter(insertCmd, "@Key", DbType.String, key.Value);
            AddParameter(insertCmd, "@Fingerprint", DbType.String, fingerprint);
            AddParameter(insertCmd, "@OwnerToken", DbType.Guid, ownerToken);
            AddParameter(insertCmd, "@LeaseDurationMs", DbType.Int64, Math.Max(1L, (long)Math.Ceiling(leaseDuration.TotalMilliseconds)));
            AddParameter(insertCmd, "@RetentionDurationSeconds", DbType.Int64, Math.Max(1L, (long)Math.Ceiling(retentionDuration.TotalSeconds)));

            var rowsInserted = await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (rowsInserted > 0)
            {
                return new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, ownerToken, 1, null, null);
            }
        }
        catch (DbException ex) when (IsDeadlock(ex))
        {
            throw new IdempotencyTransientException("Transient concurrency conflict or deadlock encountered during acquire in PostgreSQL.", ex);
        }
        catch (PostgresException pgEx) when (pgEx.SqlState == "23505")
        {
            // Unique violation fallback
        }

        // 2. SELECT existing record
        string existingFingerprint;
        byte existingStatus;
        int existingConcurrencyVersion;
        int? existingResponseStatusCode = null;
        string? existingResponseHeaders = null;
        byte[]? existingResponseBody = null;
        DateTimeOffset existingLeaseExpiresAtUtc;
        DateTimeOffset existingRetentionExpiresAtUtc;
        DateTimeOffset effectiveNow = now;

        try
        {
            await using var selectCmd = CreateCommand(connection, transaction, SelectExistingSql, commandTimeoutSeconds);
            AddParameter(selectCmd, "@TenantId", DbType.Guid, tenantId);
            AddParameter(selectCmd, "@Scope", DbType.String, scope);
            AddParameter(selectCmd, "@Key", DbType.String, key.Value);

            await using var reader = await selectCmd.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return new IdempotencyClaimResult(ClaimResultStatus.InFlightConflict, null, null, null, null);
            }

            existingFingerprint = reader.GetString(reader.GetOrdinal("Fingerprint"));
            existingStatus = Convert.ToByte(reader.GetValue(reader.GetOrdinal("Status")), CultureInfo.InvariantCulture);
            existingConcurrencyVersion = Convert.ToInt32(reader.GetValue(reader.GetOrdinal("ConcurrencyVersion")), CultureInfo.InvariantCulture);

            var statusOrd = reader.GetOrdinal("ResponseStatusCode");
            if (!reader.IsDBNull(statusOrd)) existingResponseStatusCode = Convert.ToInt32(reader.GetValue(statusOrd), CultureInfo.InvariantCulture);

            var headersOrd = reader.GetOrdinal("ResponseHeaders");
            if (!reader.IsDBNull(headersOrd)) existingResponseHeaders = Convert.ToString(reader.GetValue(headersOrd), CultureInfo.InvariantCulture);

            var bodyOrd = reader.GetOrdinal("ResponseBody");
            if (!reader.IsDBNull(bodyOrd)) existingResponseBody = reader.GetValue(bodyOrd) as byte[];

            var leaseOrd = reader.GetOrdinal("LeaseExpiresAtUtc");
            existingLeaseExpiresAtUtc = ReadDateTimeOffset(reader.GetValue(leaseOrd));

            var retOrd = TryGetOrdinal(reader, "RetentionExpiresAtUtc");
            existingRetentionExpiresAtUtc = retOrd >= 0 && !reader.IsDBNull(retOrd)
                ? ReadDateTimeOffset(reader.GetValue(retOrd))
                : effectiveNow.AddDays(1);

            var serverNowOrd = TryGetOrdinal(reader, "ServerUtcNow");
            if (serverNowOrd >= 0 && !reader.IsDBNull(serverNowOrd))
            {
                effectiveNow = ReadDateTimeOffset(reader.GetValue(serverNowOrd));
            }
        }
        catch (DbException ex) when (IsDeadlock(ex))
        {
            throw new IdempotencyTransientException("Deadlock encountered during acquire in PostgreSQL.", ex);
        }

        // 3. State Machine Evaluation (Fixed Order for FINDING-SEC-007 & retention expiry)
        if (existingStatus == (byte)IdempotencyStatus.Completed && existingRetentionExpiresAtUtc >= effectiveNow)
        {
            if (!string.Equals(existingFingerprint, fingerprint, StringComparison.Ordinal))
            {
                return new IdempotencyClaimResult(ClaimResultStatus.FingerprintMismatch, null, null, null, existingFingerprint);
            }

            var headers = string.IsNullOrWhiteSpace(existingResponseHeaders)
                ? new Dictionary<string, string[]>()
                : JsonSerializer.Deserialize(existingResponseHeaders, IdempotencyJsonContext.Default.DictionaryStringStringArray)
                  ?? new Dictionary<string, string[]>();

            var cachedResponse = new CachedIdempotencyResponse(
                existingResponseStatusCode ?? 200,
                headers,
                existingResponseBody ?? ReadOnlyMemory<byte>.Empty);

            return new IdempotencyClaimResult(ClaimResultStatus.CompletedReplay, null, null, cachedResponse, existingFingerprint);
        }

        if (existingStatus == (byte)IdempotencyStatus.Processing && existingLeaseExpiresAtUtc >= effectiveNow)
        {
            if (!string.Equals(existingFingerprint, fingerprint, StringComparison.Ordinal))
            {
                return new IdempotencyClaimResult(ClaimResultStatus.FingerprintMismatch, null, null, null, existingFingerprint);
            }

            return new IdempotencyClaimResult(ClaimResultStatus.InFlightConflict, null, null, null, existingFingerprint);
        }

        // 4. Steal lease using RETURNING concurrency_version with optimistic version guard
        try
        {
            await using var stealCmd = CreateCommand(connection, transaction, StealLeaseSql, commandTimeoutSeconds);
            AddParameter(stealCmd, "@TenantId", DbType.Guid, tenantId);
            AddParameter(stealCmd, "@Scope", DbType.String, scope);
            AddParameter(stealCmd, "@Key", DbType.String, key.Value);
            AddParameter(stealCmd, "@ExpectedVersion", DbType.Int32, existingConcurrencyVersion);
            AddParameter(stealCmd, "@NewOwnerToken", DbType.Guid, ownerToken);
            AddParameter(stealCmd, "@Fingerprint", DbType.String, fingerprint);
            AddParameter(stealCmd, "@LeaseDurationMs", DbType.Int64, Math.Max(1L, (long)Math.Ceiling(leaseDuration.TotalMilliseconds)));
            AddParameter(stealCmd, "@RetentionDurationSeconds", DbType.Int64, Math.Max(1L, (long)Math.Ceiling(retentionDuration.TotalSeconds)));

            var scalarResult = await stealCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (scalarResult != null && scalarResult != DBNull.Value)
            {
                var updatedVersion = Convert.ToInt32(scalarResult, CultureInfo.InvariantCulture);
                return new IdempotencyClaimResult(ClaimResultStatus.AcquiredStale, ownerToken, updatedVersion, null, null);
            }
        }
        catch (DbException ex) when (IsDeadlock(ex))
        {
            throw new IdempotencyTransientException("Deadlock encountered during lease steal in PostgreSQL.", ex);
        }

        return new IdempotencyClaimResult(ClaimResultStatus.InFlightConflict, null, null, null, existingFingerprint);
    }

    /// <inheritdoc />
    public Task<bool> MarkCompletedAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        Guid ownerToken,
        int concurrencyVersion,
        int statusCode,
        IReadOnlyDictionary<string, string[]> headers,
        ReadOnlyMemory<byte> responseBody,
        TimeSpan retentionDuration,
        CancellationToken cancellationToken = default) =>
        ExecuteInAutonomousTransactionAsync(
            tenantId,
            (connection, transaction, timeoutSeconds, ct) => MarkCompletedCoreAsync(
                connection, transaction, tenantId, scope, key, ownerToken, concurrencyVersion,
                statusCode, headers, responseBody, retentionDuration, timeoutSeconds, ct),
            cancellationToken);

    /// <inheritdoc />
    public Task<bool> MarkCompletedAsync(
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
        CancellationToken cancellationToken = default) =>
        MarkCompletedCoreAsync(
            connection, transaction, tenantId, scope, key, ownerToken, concurrencyVersion,
            statusCode, headers, responseBody, retentionDuration, Math.Max(1, (int)Math.Ceiling(_commandTimeout.TotalSeconds)), cancellationToken);

    internal static async Task<bool> MarkCompletedCoreAsync(
        IDbConnection connection,
        IDbTransaction? transaction,
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        Guid ownerToken,
        int concurrencyVersion,
        int statusCode,
        IReadOnlyDictionary<string, string[]> headers,
        ReadOnlyMemory<byte> responseBody,
        TimeSpan retentionDuration,
        CancellationToken cancellationToken = default) =>
        await MarkCompletedCoreAsync(
            connection, transaction, tenantId, scope, key, ownerToken, concurrencyVersion,
            statusCode, headers, responseBody, retentionDuration, 10, cancellationToken).ConfigureAwait(false);

    internal static async Task<bool> MarkCompletedCoreAsync(
        IDbConnection connection,
        IDbTransaction? transaction,
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        Guid ownerToken,
        int concurrencyVersion,
        int statusCode,
        IReadOnlyDictionary<string, string[]> headers,
        ReadOnlyMemory<byte> responseBody,
        TimeSpan retentionDuration,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        var headersJson = JsonSerializer.Serialize(headers, IdempotencyJsonContext.Default.IReadOnlyDictionaryStringStringArray);
        var bodyBytes = responseBody.IsEmpty ? DBNull.Value : (object)responseBody.ToArray();

        try
        {
            await using var cmd = CreateCommand(connection, transaction, MarkCompletedSql, commandTimeoutSeconds);
            AddParameter(cmd, "@TenantId", DbType.Guid, tenantId);
            AddParameter(cmd, "@Scope", DbType.String, scope);
            AddParameter(cmd, "@Key", DbType.String, key.Value);
            AddParameter(cmd, "@OwnerToken", DbType.Guid, ownerToken);
            AddParameter(cmd, "@ConcurrencyVersion", DbType.Int32, concurrencyVersion);
            AddParameter(cmd, "@StatusCode", DbType.Int32, statusCode);
            AddParameter(cmd, "@Headers", DbType.String, headersJson);
            AddParameter(cmd, "@ResponseBody", DbType.Binary, bodyBytes);
            AddParameter(cmd, "@RetentionDurationSeconds", DbType.Int64, Math.Max(1L, (long)Math.Ceiling(retentionDuration.TotalSeconds)));

            var affected = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return affected > 0;
        }
        catch (DbException ex) when (IsDeadlock(ex))
        {
            throw new IdempotencyTransientException("Deadlock encountered during MarkCompleted in PostgreSQL.", ex);
        }
    }

    /// <inheritdoc />
    public Task<bool> MarkFailedAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        Guid ownerToken,
        int concurrencyVersion,
        CancellationToken cancellationToken = default) =>
        ExecuteInAutonomousTransactionAsync(
            tenantId,
            (connection, transaction, timeoutSeconds, ct) => MarkFailedCoreAsync(
                connection, transaction, tenantId, scope, key, ownerToken, concurrencyVersion, timeoutSeconds, ct),
            cancellationToken);

    /// <inheritdoc />
    public Task<bool> MarkFailedAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        Guid ownerToken,
        int concurrencyVersion,
        IDbConnection connection,
        IDbTransaction? transaction,
        CancellationToken cancellationToken = default) =>
        MarkFailedCoreAsync(connection, transaction, tenantId, scope, key, ownerToken, concurrencyVersion, Math.Max(1, (int)Math.Ceiling(_commandTimeout.TotalSeconds)), cancellationToken);

    internal static async Task<bool> MarkFailedCoreAsync(
        IDbConnection connection,
        IDbTransaction? transaction,
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        Guid ownerToken,
        int concurrencyVersion,
        CancellationToken cancellationToken = default) =>
        await MarkFailedCoreAsync(connection, transaction, tenantId, scope, key, ownerToken, concurrencyVersion, 10, cancellationToken).ConfigureAwait(false);

    internal static async Task<bool> MarkFailedCoreAsync(
        IDbConnection connection,
        IDbTransaction? transaction,
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        Guid ownerToken,
        int concurrencyVersion,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var cmd = CreateCommand(connection, transaction, MarkFailedSql, commandTimeoutSeconds);
            AddParameter(cmd, "@TenantId", DbType.Guid, tenantId);
            AddParameter(cmd, "@Scope", DbType.String, scope);
            AddParameter(cmd, "@Key", DbType.String, key.Value);
            AddParameter(cmd, "@OwnerToken", DbType.Guid, ownerToken);
            AddParameter(cmd, "@ConcurrencyVersion", DbType.Int32, concurrencyVersion);

            var affected = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return affected > 0;
        }
        catch (DbException ex) when (IsDeadlock(ex))
        {
            throw new IdempotencyTransientException("Deadlock encountered during MarkFailed in PostgreSQL.", ex);
        }
    }

    /// <inheritdoc />
    public Task<int> CleanupExpiredRecordsAsync(
        DateTimeOffset utcNow,
        int batchSize,
        CancellationToken cancellationToken = default) =>
        ExecuteInAutonomousTransactionAsync(
            Guid.Empty,
            (connection, transaction, timeoutSeconds, ct) => CleanupExpiredRecordsCoreAsync(
                connection, transaction, utcNow, batchSize, timeoutSeconds, ct),
            cancellationToken);

    internal static async Task<int> CleanupExpiredRecordsCoreAsync(
        IDbConnection connection,
        IDbTransaction? transaction,
        DateTimeOffset utcNow,
        int batchSize,
        CancellationToken cancellationToken = default) =>
        await CleanupExpiredRecordsCoreAsync(connection, transaction, utcNow, batchSize, 10, cancellationToken).ConfigureAwait(false);

    internal static async Task<int> CleanupExpiredRecordsCoreAsync(
        IDbConnection connection,
        IDbTransaction? transaction,
        DateTimeOffset utcNow,
        int batchSize,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken = default)
    {
        _ = utcNow;
        try
        {
            await using var cmd = CreateCommand(connection, transaction, CleanupBatchSql, commandTimeoutSeconds);
            AddParameter(cmd, "@BatchSize", DbType.Int32, batchSize);

            return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbException ex) when (IsDeadlock(ex))
        {
            throw new IdempotencyTransientException("Deadlock encountered during cleanup in PostgreSQL.", ex);
        }
    }

    internal static bool IsDeadlock(DbException ex)
    {
        if (ex is NpgsqlException npgEx && npgEx.SqlState is "40P01" or "40001") return true;
        if (ex.Message.Contains("40P01", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("40001", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("deadlock", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static int TryGetOrdinal(DbDataReader reader, string columnName)
    {
        for (var i = 0; i < reader.FieldCount; i++)
        {
            if (string.Equals(reader.GetName(i), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    private static DbCommand CreateCommand(IDbConnection connection, IDbTransaction? transaction, string sql, int timeoutSeconds)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.State != ConnectionState.Open)
        {
            throw new InvalidOperationException("The provided database connection must be in the Open state.");
        }

        if (transaction is not null)
        {
            if (transaction is not DbTransaction)
            {
                throw new InvalidOperationException("The provided transaction must be a valid ADO.NET DbTransaction.");
            }
            if (transaction is NpgsqlTransaction { Connection: null } ||
                (transaction.Connection is not null && !ReferenceEquals(transaction.Connection, connection)))
            {
                throw new InvalidOperationException("The provided transaction is either disposed/completed or does not belong to the provided connection.");
            }
        }

        var cmd = (DbCommand)connection.CreateCommand();
        cmd.Transaction = (DbTransaction?)transaction;
        cmd.CommandText = sql;
        cmd.CommandTimeout = timeoutSeconds;
        return cmd;
    }

    private static void AddParameter(DbCommand cmd, string name, DbType type, object? value)
    {
        var param = cmd.CreateParameter();
        param.ParameterName = name;
        param.DbType = type;
        param.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(param);
    }

    private static DateTimeOffset ReadDateTimeOffset(object val) => val switch
    {
        DateTimeOffset dto => dto,
        DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
        string s => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture),
        _ => DateTimeOffset.MinValue
    };
}
