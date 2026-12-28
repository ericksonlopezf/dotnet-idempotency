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
using Microsoft.Data.Sqlite;

namespace EricksonLopez.Idempotency.Sqlite;

/// <summary>
/// Provides an SQLite persistence store implementation for <see cref="IIdempotencyStore"/> and
/// <see cref="ITransactionalIdempotencyStore"/> using pure ADO.NET and <see cref="SqliteConnection"/>.
/// </summary>
public sealed class SqliteIdempotencyStore : ITransactionalIdempotencyStore
{
    private readonly string _connectionString;
    private readonly TimeSpan _commandTimeout;

    private const string InsertCommandSql = """
        INSERT INTO idempotency_records (
            id, tenant_id, scope, idempotency_key, fingerprint, status,
            owner_token, concurrency_version, created_at_utc, lease_expires_at_utc, retention_expires_at_utc
        )
        VALUES (
            @Id, @TenantId, @Scope, @Key, @Fingerprint, 1,
            @OwnerToken, 1, @Now, @LeaseExpiresAt, @RetentionExpiresAt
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
               retention_expires_at_utc AS RetentionExpiresAtUtc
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
            lease_expires_at_utc = @NewLeaseExpiresAt,
            retention_expires_at_utc = @RetentionExpiresAt,
            created_at_utc = @Now
        WHERE tenant_id = @TenantId
          AND scope = @Scope
          AND idempotency_key = @Key
          AND concurrency_version = @ExpectedVersion
          AND (
              (status = 1 AND lease_expires_at_utc < @Now)
              OR status = 3
              OR (status = 2 AND retention_expires_at_utc < @Now)
          );
        """;

    private const string MarkCompletedSql = """
        UPDATE idempotency_records
        SET status = 2,
            response_status_code = @StatusCode,
            response_headers = @Headers,
            response_body = @ResponseBody,
            completed_at_utc = @Now,
            retention_expires_at_utc = @RetentionExpiresAt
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
            completed_at_utc = @Now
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
        WHERE rowid IN (
            SELECT rowid FROM idempotency_records
            WHERE retention_expires_at_utc < @UtcNow
              AND (status <> 1 OR lease_expires_at_utc < @UtcNow)
            LIMIT @BatchSize
        );
        """;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqliteIdempotencyStore"/> class with the specified connection string and optional command timeout.
    /// </summary>
    /// <param name="connectionString">The SQLite database connection string.</param>
    /// <param name="commandTimeout">Optional command timeout for database commands. Defaults to 10 seconds.</param>
    /// <exception cref="ArgumentException"><paramref name="connectionString"/> is <see langword="null"/>, empty, or consists only of white-space characters.</exception>
    public SqliteIdempotencyStore(string connectionString, TimeSpan? commandTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
        _commandTimeout = commandTimeout ?? TimeSpan.FromSeconds(10);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SqliteIdempotencyStore"/> class with the specified connection string and options.
    /// </summary>
    /// <param name="connectionString">The SQLite database connection string.</param>
    /// <param name="options">The idempotency options.</param>
    /// <exception cref="ArgumentException"><paramref name="connectionString"/> is <see langword="null"/>, empty, or consists only of white-space characters.</exception>
    public SqliteIdempotencyStore(string connectionString, IdempotencyOptions? options)
        : this(connectionString, options?.CommandTimeout)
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
        await using var connection = new SqliteConnection(_connectionString);
        await TransactionScopeHelper.OpenAutonomousConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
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
        var leaseExpiresAt = now.Add(leaseDuration);
        var retentionExpiresAt = now.Add(retentionDuration);
        var ownerToken = Guid.NewGuid();
        var recordId = Guid.NewGuid();

        var nowIso = now.ToString("O", CultureInfo.InvariantCulture);
        var leaseExpiresAtIso = leaseExpiresAt.ToString("O", CultureInfo.InvariantCulture);
        var retentionExpiresAtIso = retentionExpiresAt.ToString("O", CultureInfo.InvariantCulture);

        // 1. Try INSERT
        try
        {
            await using var insertCmd = CreateCommand(connection, transaction, InsertCommandSql, commandTimeoutSeconds);
            AddParameter(insertCmd, "@Id", DbType.String, recordId.ToString());
            AddParameter(insertCmd, "@TenantId", DbType.String, tenantId.ToString());
            AddParameter(insertCmd, "@Scope", DbType.String, scope);
            AddParameter(insertCmd, "@Key", DbType.String, key.Value);
            AddParameter(insertCmd, "@Fingerprint", DbType.String, fingerprint);
            AddParameter(insertCmd, "@OwnerToken", DbType.String, ownerToken.ToString());
            AddParameter(insertCmd, "@Now", DbType.String, nowIso);
            AddParameter(insertCmd, "@LeaseExpiresAt", DbType.String, leaseExpiresAtIso);
            AddParameter(insertCmd, "@RetentionExpiresAt", DbType.String, retentionExpiresAtIso);

            var rowsInserted = await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (rowsInserted > 0)
            {
                return new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, ownerToken, 1, null, null);
            }
        }
        catch (SqliteException ex) when (IsUniqueConstraintViolation(ex))
        {
            // Primary Key / Unique constraint violation: fall through to query existing record
        }
        catch (SqliteException ex) when (IsTransient(ex))
        {
            throw new IdempotencyTransientException("Transient error acquiring SQLite idempotency lease.", ex);
        }

        // 2. Select existing record
        SqliteRecordDto? existing;
        try
        {
            await using var selectCmd = CreateCommand(connection, transaction, SelectExistingSql, commandTimeoutSeconds);
            AddParameter(selectCmd, "@TenantId", DbType.String, tenantId.ToString());
            AddParameter(selectCmd, "@Scope", DbType.String, scope);
            AddParameter(selectCmd, "@Key", DbType.String, key.Value);

            await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            existing = await ReadRecordAsync(reader, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (IsTransient(ex))
        {
            throw new IdempotencyTransientException("Transient error querying existing SQLite record.", ex);
        }

        if (existing is null)
        {
            return new IdempotencyClaimResult(ClaimResultStatus.InFlightConflict, null, null, null, null);
        }

        // 3. Unexpired Completed record evaluation (guardrail: fingerprint mismatch on completed)
        if (existing.Status == (byte)IdempotencyStatus.Completed && existing.RetentionExpiresAtUtc >= now)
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
        if (existing.Status == (byte)IdempotencyStatus.Processing && existing.LeaseExpiresAtUtc >= now)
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
            AddParameter(stealCmd, "@TenantId", DbType.String, tenantId.ToString());
            AddParameter(stealCmd, "@Scope", DbType.String, scope);
            AddParameter(stealCmd, "@Key", DbType.String, key.Value);
            AddParameter(stealCmd, "@ExpectedVersion", DbType.Int32, existing.ConcurrencyVersion);
            AddParameter(stealCmd, "@NewOwnerToken", DbType.String, ownerToken.ToString());
            AddParameter(stealCmd, "@Fingerprint", DbType.String, fingerprint);
            AddParameter(stealCmd, "@NewLeaseExpiresAt", DbType.String, leaseExpiresAtIso);
            AddParameter(stealCmd, "@RetentionExpiresAt", DbType.String, retentionExpiresAtIso);
            AddParameter(stealCmd, "@Now", DbType.String, nowIso);

            var updatedRows = await stealCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (updatedRows > 0)
            {
                return new IdempotencyClaimResult(ClaimResultStatus.AcquiredStale, ownerToken, existing.ConcurrencyVersion + 1, null, null);
            }
        }
        catch (SqliteException ex) when (IsTransient(ex))
        {
            throw new IdempotencyTransientException("Transient error stealing SQLite idempotency lease.", ex);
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
        await using var connection = new SqliteConnection(_connectionString);
        await TransactionScopeHelper.OpenAutonomousConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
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
        var now = DateTimeOffset.UtcNow;
        var headersJson = JsonSerializer.Serialize(headers, IdempotencyJsonContext.Default.IReadOnlyDictionaryStringStringArray);
        var nowIso = now.ToString("O", CultureInfo.InvariantCulture);
        var retentionExpiresAtIso = now.Add(retentionDuration).ToString("O", CultureInfo.InvariantCulture);

        try
        {
            await using var cmd = CreateCommand(connection, transaction, MarkCompletedSql, commandTimeoutSeconds);
            AddParameter(cmd, "@TenantId", DbType.String, tenantId.ToString());
            AddParameter(cmd, "@Scope", DbType.String, scope);
            AddParameter(cmd, "@Key", DbType.String, key.Value);
            AddParameter(cmd, "@OwnerToken", DbType.String, ownerToken.ToString());
            AddParameter(cmd, "@ConcurrencyVersion", DbType.Int32, concurrencyVersion);
            AddParameter(cmd, "@StatusCode", DbType.Int32, statusCode);
            AddParameter(cmd, "@Headers", DbType.String, headersJson);
            AddParameter(cmd, "@ResponseBody", DbType.Binary, responseBody.ToArray());
            AddParameter(cmd, "@Now", DbType.String, nowIso);
            AddParameter(cmd, "@RetentionExpiresAt", DbType.String, retentionExpiresAtIso);

            var affected = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return affected > 0;
        }
        catch (SqliteException ex) when (IsTransient(ex))
        {
            throw new IdempotencyTransientException("Transient error marking SQLite record completed.", ex);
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
        await using var connection = new SqliteConnection(_connectionString);
        await TransactionScopeHelper.OpenAutonomousConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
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
        var now = DateTimeOffset.UtcNow;
        var nowIso = now.ToString("O", CultureInfo.InvariantCulture);

        try
        {
            await using var cmd = CreateCommand(connection, transaction, MarkFailedSql, commandTimeoutSeconds);
            AddParameter(cmd, "@TenantId", DbType.String, tenantId.ToString());
            AddParameter(cmd, "@Scope", DbType.String, scope);
            AddParameter(cmd, "@Key", DbType.String, key.Value);
            AddParameter(cmd, "@OwnerToken", DbType.String, ownerToken.ToString());
            AddParameter(cmd, "@ConcurrencyVersion", DbType.Int32, concurrencyVersion);
            AddParameter(cmd, "@Now", DbType.String, nowIso);

            var affected = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return affected > 0;
        }
        catch (SqliteException ex) when (IsTransient(ex))
        {
            throw new IdempotencyTransientException("Transient error marking SQLite record failed.", ex);
        }
    }

    /// <inheritdoc />
    public async Task<int> CleanupExpiredRecordsAsync(
        DateTimeOffset utcNow,
        int batchSize,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await TransactionScopeHelper.OpenAutonomousConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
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
        try
        {
            await using var cmd = CreateCommand(connection, transaction, CleanupBatchSql, commandTimeoutSeconds);
            AddParameter(cmd, "@UtcNow", DbType.String, utcNow.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            AddParameter(cmd, "@BatchSize", DbType.Int32, batchSize);

            return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (IsTransient(ex))
        {
            throw new IdempotencyTransientException("Transient error cleaning up SQLite records.", ex);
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
            if (transaction is not DbTransaction)
            {
                throw new InvalidOperationException("The provided transaction must be a valid ADO.NET DbTransaction.");
            }
            if (transaction is SqliteTransaction { Connection: null } ||
                (transaction.Connection is not null && !ReferenceEquals(transaction.Connection, connection)))
            {
                throw new InvalidOperationException("The provided transaction is either disposed/completed or does not belong to the provided connection.");
            }
        }

        var cmd = dbConn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandType = CommandType.Text;
        cmd.CommandTimeout = commandTimeoutSeconds;
        if (transaction is DbTransaction dbTx)
        {
            cmd.Transaction = dbTx;
        }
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

    private static async Task<SqliteRecordDto?> ReadRecordAsync(DbDataReader reader, CancellationToken cancellationToken)
    {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new SqliteRecordDto
        {
            Id = reader.GetString(reader.GetOrdinal("Id")),
            TenantId = reader.GetString(reader.GetOrdinal("TenantId")),
            Scope = reader.GetString(reader.GetOrdinal("Scope")),
            IdempotencyKey = reader.GetString(reader.GetOrdinal("IdempotencyKey")),
            Fingerprint = reader.GetString(reader.GetOrdinal("Fingerprint")),
            Status = Convert.ToByte(reader.GetValue(reader.GetOrdinal("Status")), CultureInfo.InvariantCulture),
            OwnerToken = reader.GetString(reader.GetOrdinal("OwnerToken")),
            ConcurrencyVersion = Convert.ToInt32(reader.GetValue(reader.GetOrdinal("ConcurrencyVersion")), CultureInfo.InvariantCulture),
            ResponseStatusCode = reader.IsDBNull(reader.GetOrdinal("ResponseStatusCode")) ? null : Convert.ToInt32(reader.GetValue(reader.GetOrdinal("ResponseStatusCode")), CultureInfo.InvariantCulture),
            ResponseHeaders = reader.IsDBNull(reader.GetOrdinal("ResponseHeaders")) ? null : reader.GetString(reader.GetOrdinal("ResponseHeaders")),
            ResponseBody = reader.IsDBNull(reader.GetOrdinal("ResponseBody")) ? null : (byte[])reader.GetValue(reader.GetOrdinal("ResponseBody")),
            CreatedAtUtc = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("CreatedAtUtc")), CultureInfo.InvariantCulture),
            LeaseExpiresAtUtc = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("LeaseExpiresAtUtc")), CultureInfo.InvariantCulture),
            CompletedAtUtc = reader.IsDBNull(reader.GetOrdinal("CompletedAtUtc")) ? null : DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("CompletedAtUtc")), CultureInfo.InvariantCulture),
            RetentionExpiresAtUtc = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("RetentionExpiresAtUtc")), CultureInfo.InvariantCulture)
        };
    }

    private static bool IsUniqueConstraintViolation(SqliteException ex) =>
        ex.SqliteExtendedErrorCode is 1555 or 2067 ||
        (ex.SqliteErrorCode == 19 &&
         (ex.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase) ||
          ex.Message.Contains("PRIMARY KEY", StringComparison.OrdinalIgnoreCase)));

    private static bool IsTransient(SqliteException ex) =>
        ex.SqliteErrorCode is 5 // SQLITE_BUSY
                           or 6; // SQLITE_LOCKED

    internal sealed class SqliteRecordDto
    {
        public string Id { get; init; } = null!;
        public string TenantId { get; init; } = null!;
        public string Scope { get; set; } = null!;
        public string IdempotencyKey { get; set; } = null!;
        public string Fingerprint { get; set; } = null!;
        public byte Status { get; init; }
        public string OwnerToken { get; init; } = null!;
        public int ConcurrencyVersion { get; init; }
        public int? ResponseStatusCode { get; init; }
        public string? ResponseHeaders { get; init; }
        public byte[]? ResponseBody { get; init; }
        public DateTimeOffset CreatedAtUtc { get; init; }
        public DateTimeOffset LeaseExpiresAtUtc { get; init; }
        public DateTimeOffset? CompletedAtUtc { get; init; }
        public DateTimeOffset RetentionExpiresAtUtc { get; init; }
    }
}
