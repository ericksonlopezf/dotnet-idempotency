// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Idempotency.Exceptions;
using MySqlConnector;

namespace EricksonLopez.Idempotency.MariaDb;

/// <summary>
/// Provides a MariaDB persistence store implementation for <see cref="IIdempotencyStore"/> and
/// <see cref="ITransactionalIdempotencyStore"/> using <see cref="MySqlDataSource"/> and pure ADO.NET.
/// </summary>
public sealed class MariaDbIdempotencyStore : ITransactionalIdempotencyStore
{
    private readonly MySqlDataSource _dataSource;
    private readonly TimeSpan _commandTimeout;

    private const string InsertCommandSql = """
        INSERT INTO idempotency_records (
            id, tenant_id, scope, idempotency_key, fingerprint, status,
            owner_token, concurrency_version, created_at_utc, lease_expires_at_utc, retention_expires_at_utc
        )
        VALUES (
            @Id, @TenantId, @Scope, @Key, @Fingerprint, 1,
            @OwnerToken, 1, UTC_TIMESTAMP(6),
            DATE_ADD(UTC_TIMESTAMP(6), INTERVAL @LeaseDurationMicroseconds MICROSECOND),
            DATE_ADD(UTC_TIMESTAMP(6), INTERVAL @RetentionDurationSeconds SECOND)
        );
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
               UTC_TIMESTAMP(6) AS ServerUtcNow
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
            lease_expires_at_utc = DATE_ADD(UTC_TIMESTAMP(6), INTERVAL @LeaseDurationMicroseconds MICROSECOND),
            retention_expires_at_utc = DATE_ADD(UTC_TIMESTAMP(6), INTERVAL @RetentionDurationSeconds SECOND),
            created_at_utc = UTC_TIMESTAMP(6)
        WHERE tenant_id = @TenantId
          AND scope = @Scope
          AND idempotency_key = @Key
          AND concurrency_version = @ExpectedVersion
          AND (
              (status = 1 AND lease_expires_at_utc < UTC_TIMESTAMP(6))
              OR status = 3
              OR (status = 2 AND retention_expires_at_utc < UTC_TIMESTAMP(6))
          );
        """;

    private const string MarkCompletedSql = """
        UPDATE idempotency_records
        SET status = 2,
            response_status_code = @StatusCode,
            response_headers = @Headers,
            response_body = @ResponseBody,
            completed_at_utc = UTC_TIMESTAMP(6),
            retention_expires_at_utc = DATE_ADD(UTC_TIMESTAMP(6), INTERVAL @RetentionDurationSeconds SECOND)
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
            completed_at_utc = UTC_TIMESTAMP(6)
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
        WHERE retention_expires_at_utc < UTC_TIMESTAMP(6)
          AND (status <> 1 OR lease_expires_at_utc < UTC_TIMESTAMP(6))
        LIMIT @BatchSize;
        """;

    /// <summary>
    /// Initializes a new instance of the <see cref="MariaDbIdempotencyStore"/> class with the specified MySQL or MariaDB data source and optional command timeout.
    /// </summary>
    /// <param name="dataSource">The configured MySQL/MariaDB data source.</param>
    /// <param name="commandTimeout">Optional command timeout for database commands. Defaults to 10 seconds.</param>
    /// <exception cref="ArgumentNullException"><paramref name="dataSource"/> is <see langword="null"/>.</exception>
    public MariaDbIdempotencyStore(MySqlDataSource dataSource, TimeSpan? commandTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        _dataSource = dataSource;
        _commandTimeout = commandTimeout ?? TimeSpan.FromSeconds(10);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MariaDbIdempotencyStore"/> class with the specified data source and options.
    /// </summary>
    /// <param name="dataSource">The configured MySQL/MariaDB data source.</param>
    /// <param name="options">The idempotency options.</param>
    /// <exception cref="ArgumentNullException"><paramref name="dataSource"/> is <see langword="null"/>.</exception>
    public MariaDbIdempotencyStore(MySqlDataSource dataSource, IdempotencyOptions? options)
        : this(dataSource, options?.CommandTimeout)
    {
    }

    /// <inheritdoc />
    public async Task<IdempotencyClaimResult> TryAcquireAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        string fingerprint,
        TimeSpan leaseDuration,
        TimeSpan retentionDuration,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await TransactionScopeHelper.OpenAutonomousConnectionAsync(
            ct => _dataSource.OpenConnectionAsync(ct), cancellationToken).ConfigureAwait(false);
        return await TryAcquireCoreAsync(
            connection, null, tenantId, scope, key, fingerprint, leaseDuration, retentionDuration,
            Math.Max(1, (int)Math.Ceiling(_commandTimeout.TotalSeconds)), cancellationToken).ConfigureAwait(false);
    }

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
            AddParameter(insertCmd, "@LeaseDurationMicroseconds", DbType.Int64, Math.Max(1000L, (long)(leaseDuration.TotalMilliseconds * 1000)));
            AddParameter(insertCmd, "@RetentionDurationSeconds", DbType.Int64, Math.Max(1L, (long)Math.Ceiling(retentionDuration.TotalSeconds)));

            var rowsInserted = await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (rowsInserted > 0)
            {
                return new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, ownerToken, 1, null, null);
            }
        }
        catch (MySqlException ex) when (IsTransient(ex))
        {
            throw new IdempotencyTransientException("Transient error acquiring MariaDB idempotency lease.", ex);
        }
        catch (DbException ex) when (IsUniqueConstraintViolation(ex))
        {
            // Duplicate entry (1062): fall through to SELECT existing
        }

        // 2. Select existing record
        MariaDbRecordDto? existing;
        try
        {
            await using var selectCmd = CreateCommand(connection, transaction, SelectExistingSql, commandTimeoutSeconds);
            AddParameter(selectCmd, "@TenantId", DbType.Guid, tenantId);
            AddParameter(selectCmd, "@Scope", DbType.String, scope);
            AddParameter(selectCmd, "@Key", DbType.String, key.Value);

            await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            existing = await ReadRecordAsync(reader, cancellationToken).ConfigureAwait(false);
        }
        catch (MySqlException ex) when (IsTransient(ex))
        {
            throw new IdempotencyTransientException("Transient error querying existing MariaDB record.", ex);
        }

        if (existing is null)
        {
            return new IdempotencyClaimResult(ClaimResultStatus.InFlightConflict, null, null, null, null);
        }

        var effectiveNowUtc = existing.ServerUtcNow ?? now.UtcDateTime;

        // 3. Unexpired Completed record evaluation (guardrail: fingerprint mismatch on completed)
        if (existing.Status == (byte)IdempotencyStatus.Completed && existing.RetentionExpiresAtUtc >= effectiveNowUtc)
        {
            if (!string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                return new IdempotencyClaimResult(ClaimResultStatus.FingerprintMismatch, null, null, null, existing.Fingerprint);
            }

            var headers = string.IsNullOrWhiteSpace(existing.ResponseHeaders)
                ? new Dictionary<string, string[]>()
                : JsonSerializer.Deserialize(existing.ResponseHeaders, IdempotencyJsonContext.Default.DictionaryStringStringArray)
                  ?? new Dictionary<string, string[]>();

            var cachedResponse = new CachedIdempotencyResponse(
                existing.ResponseStatusCode ?? 200,
                headers,
                existing.ResponseBody ?? ReadOnlyMemory<byte>.Empty);

            return new IdempotencyClaimResult(ClaimResultStatus.CompletedReplay, null, null, cachedResponse, existing.Fingerprint);
        }

        // 4. In-flight processing lease check
        if (existing.Status == (byte)IdempotencyStatus.Processing && existing.LeaseExpiresAtUtc >= effectiveNowUtc)
        {
            if (!string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                return new IdempotencyClaimResult(ClaimResultStatus.FingerprintMismatch, null, null, null, existing.Fingerprint);
            }

            return new IdempotencyClaimResult(ClaimResultStatus.InFlightConflict, null, null, null, existing.Fingerprint);
        }

        // 5. Expired, failed, or retention-expired lease stealing (optimistic concurrency version fence)
        try
        {
            await using var stealCmd = CreateCommand(connection, transaction, StealLeaseSql, commandTimeoutSeconds);
            AddParameter(stealCmd, "@TenantId", DbType.Guid, tenantId);
            AddParameter(stealCmd, "@Scope", DbType.String, scope);
            AddParameter(stealCmd, "@Key", DbType.String, key.Value);
            AddParameter(stealCmd, "@ExpectedVersion", DbType.Int32, existing.ConcurrencyVersion);
            AddParameter(stealCmd, "@NewOwnerToken", DbType.Guid, ownerToken);
            AddParameter(stealCmd, "@Fingerprint", DbType.String, fingerprint);
            AddParameter(stealCmd, "@LeaseDurationMicroseconds", DbType.Int64, Math.Max(1000L, (long)(leaseDuration.TotalMilliseconds * 1000)));
            AddParameter(stealCmd, "@RetentionDurationSeconds", DbType.Int64, Math.Max(1L, (long)Math.Ceiling(retentionDuration.TotalSeconds)));

            var updatedRows = await stealCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (updatedRows > 0)
            {
                return new IdempotencyClaimResult(ClaimResultStatus.AcquiredStale, ownerToken, existing.ConcurrencyVersion + 1, null, null);
            }
        }
        catch (MySqlException ex) when (IsTransient(ex))
        {
            throw new IdempotencyTransientException("Transient error stealing MariaDB idempotency lease.", ex);
        }

        return new IdempotencyClaimResult(ClaimResultStatus.InFlightConflict, null, null, null, existing.Fingerprint);
    }

    /// <inheritdoc />
    public async Task<bool> MarkCompletedAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        Guid ownerToken,
        int concurrencyVersion,
        int statusCode,
        IReadOnlyDictionary<string, string[]> headers,
        ReadOnlyMemory<byte> responseBody,
        TimeSpan retentionDuration,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await TransactionScopeHelper.OpenAutonomousConnectionAsync(
            ct => _dataSource.OpenConnectionAsync(ct), cancellationToken).ConfigureAwait(false);
        return await MarkCompletedCoreAsync(
            connection, null, tenantId, scope, key, ownerToken, concurrencyVersion, statusCode, headers, responseBody, retentionDuration,
            Math.Max(1, (int)Math.Ceiling(_commandTimeout.TotalSeconds)), cancellationToken).ConfigureAwait(false);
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
        CancellationToken cancellationToken) =>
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
        catch (MySqlException ex) when (IsTransient(ex))
        {
            throw new IdempotencyTransientException("Transient error marking MariaDB record completed.", ex);
        }
    }

    /// <inheritdoc />
    public async Task<bool> MarkFailedAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        Guid ownerToken,
        int concurrencyVersion,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await TransactionScopeHelper.OpenAutonomousConnectionAsync(
            ct => _dataSource.OpenConnectionAsync(ct), cancellationToken).ConfigureAwait(false);
        return await MarkFailedCoreAsync(
            connection, null, tenantId, scope, key, ownerToken, concurrencyVersion,
            Math.Max(1, (int)Math.Ceiling(_commandTimeout.TotalSeconds)), cancellationToken).ConfigureAwait(false);
    }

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
        CancellationToken cancellationToken) =>
        await MarkFailedCoreAsync(
            connection, transaction, tenantId, scope, key, ownerToken, concurrencyVersion,
            10, cancellationToken).ConfigureAwait(false);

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
        catch (MySqlException ex) when (IsTransient(ex))
        {
            throw new IdempotencyTransientException("Transient error marking MariaDB record failed.", ex);
        }
    }

    /// <inheritdoc />
    public async Task<int> CleanupExpiredRecordsAsync(
        DateTimeOffset utcNow,
        int batchSize,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await TransactionScopeHelper.OpenAutonomousConnectionAsync(
            ct => _dataSource.OpenConnectionAsync(ct), cancellationToken).ConfigureAwait(false);
        return await CleanupExpiredRecordsCoreAsync(
            connection, null, utcNow, batchSize, Math.Max(1, (int)Math.Ceiling(_commandTimeout.TotalSeconds)), cancellationToken).ConfigureAwait(false);
    }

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
        catch (MySqlException ex) when (IsTransient(ex))
        {
            throw new IdempotencyTransientException("Transient error cleaning up MariaDB records.", ex);
        }
    }

    private static DbCommand CreateCommand(IDbConnection connection, IDbTransaction? transaction, string sql, int commandTimeoutSeconds)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection is not DbConnection dbConn)
        {
            throw new InvalidOperationException($"Connection must be a {nameof(DbConnection)}.");
        }

        if (dbConn.State != ConnectionState.Open)
        {
            throw new InvalidOperationException("The provided database connection must be in the Open state.");
        }

        if (transaction is not null)
        {
            if (transaction is not DbTransaction dbTx)
            {
                throw new InvalidOperationException("The provided transaction must be a valid ADO.NET DbTransaction.");
            }
            if (transaction is MySqlTransaction { Connection: null } ||
                (transaction.Connection is not null && !ReferenceEquals(transaction.Connection, connection)))
            {
                throw new InvalidOperationException("The provided transaction is either disposed/completed or does not belong to the provided connection.");
            }

            var cmdWithTx = dbConn.CreateCommand();
            cmdWithTx.CommandText = sql;
            cmdWithTx.CommandType = CommandType.Text;
            cmdWithTx.CommandTimeout = commandTimeoutSeconds;
            cmdWithTx.Transaction = dbTx;
            return cmdWithTx;
        }

        var cmd = dbConn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandType = CommandType.Text;
        cmd.CommandTimeout = commandTimeoutSeconds;
        return cmd;
    }

    private static void AddParameter(DbCommand command, string name, DbType type, object? value)
    {
        var param = command.CreateParameter();
        param.ParameterName = name;
        param.DbType = type;
        param.Value = value ?? DBNull.Value;
        command.Parameters.Add(param);
    }

    private static async Task<MariaDbRecordDto?> ReadRecordAsync(DbDataReader reader, CancellationToken cancellationToken)
    {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var serverNowOrd = TryGetOrdinal(reader, "ServerUtcNow");
        DateTime? serverUtcNow = serverNowOrd >= 0 && !reader.IsDBNull(serverNowOrd)
            ? DateTime.SpecifyKind(reader.GetDateTime(serverNowOrd), DateTimeKind.Utc)
            : null;

        return new MariaDbRecordDto
        {
            Id = GetGuid(reader, reader.GetOrdinal("Id")),
            TenantId = GetGuid(reader, reader.GetOrdinal("TenantId")),
            Scope = reader.GetString(reader.GetOrdinal("Scope")),
            IdempotencyKey = reader.GetString(reader.GetOrdinal("IdempotencyKey")),
            Fingerprint = reader.GetString(reader.GetOrdinal("Fingerprint")),
            Status = Convert.ToByte(reader.GetValue(reader.GetOrdinal("Status")), CultureInfo.InvariantCulture),
            OwnerToken = GetGuid(reader, reader.GetOrdinal("OwnerToken")),
            ConcurrencyVersion = Convert.ToInt32(reader.GetValue(reader.GetOrdinal("ConcurrencyVersion")), CultureInfo.InvariantCulture),
            ResponseStatusCode = reader.IsDBNull(reader.GetOrdinal("ResponseStatusCode")) ? null : Convert.ToInt32(reader.GetValue(reader.GetOrdinal("ResponseStatusCode")), CultureInfo.InvariantCulture),
            ResponseHeaders = reader.IsDBNull(reader.GetOrdinal("ResponseHeaders")) ? null : reader.GetString(reader.GetOrdinal("ResponseHeaders")),
            ResponseBody = reader.IsDBNull(reader.GetOrdinal("ResponseBody")) ? null : (byte[])reader.GetValue(reader.GetOrdinal("ResponseBody")),
            CreatedAtUtc = DateTime.SpecifyKind(reader.GetDateTime(reader.GetOrdinal("CreatedAtUtc")), DateTimeKind.Utc),
            LeaseExpiresAtUtc = DateTime.SpecifyKind(reader.GetDateTime(reader.GetOrdinal("LeaseExpiresAtUtc")), DateTimeKind.Utc),
            CompletedAtUtc = reader.IsDBNull(reader.GetOrdinal("CompletedAtUtc")) ? null : DateTime.SpecifyKind(reader.GetDateTime(reader.GetOrdinal("CompletedAtUtc")), DateTimeKind.Utc),
            RetentionExpiresAtUtc = DateTime.SpecifyKind(reader.GetDateTime(reader.GetOrdinal("RetentionExpiresAtUtc")), DateTimeKind.Utc),
            ServerUtcNow = serverUtcNow
        };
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

    private static Guid GetGuid(DbDataReader reader, int ordinal)
    {
        var val = reader.GetValue(ordinal);
        if (val is Guid g) return g;
        if (val is string s) return Guid.Parse(s);
        if (val is byte[] b && b.Length == 16) return new Guid(b, bigEndian: true);
        return Guid.Parse(Convert.ToString(val, CultureInfo.InvariantCulture)!);
    }

    private static bool IsUniqueConstraintViolation(DbException ex)
    {
        if (ex is MySqlException myEx)
        {
            return myEx.Number == 1062;
        }

        return ex.Message.Contains("Duplicate entry", StringComparison.OrdinalIgnoreCase) ||
               ex.Message.Contains("1062", StringComparison.Ordinal);
    }

    private static bool IsTransient(MySqlException ex) =>
        ex.Number is 1205 // ER_LOCK_WAIT_TIMEOUT
                 or 1213; // ER_LOCK_DEADLOCK

    internal sealed class MariaDbRecordDto
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
        public string Scope { get; set; } = null!;
        public string IdempotencyKey { get; set; } = null!;
        public string Fingerprint { get; set; } = null!;
        public byte Status { get; init; }
        public Guid OwnerToken { get; init; }
        public int ConcurrencyVersion { get; init; }
        public int? ResponseStatusCode { get; init; }
        public string? ResponseHeaders { get; init; }
        public byte[]? ResponseBody { get; init; }
        public DateTime CreatedAtUtc { get; init; }
        public DateTime LeaseExpiresAtUtc { get; init; }
        public DateTime? CompletedAtUtc { get; init; }
        public DateTime RetentionExpiresAtUtc { get; init; }
        public DateTime? ServerUtcNow { get; init; }
    }
}
