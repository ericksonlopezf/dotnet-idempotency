// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Idempotency.Exceptions;
using StackExchange.Redis;

namespace EricksonLopez.Idempotency.Redis;

/// <summary>
/// Provides a Redis-backed persistence store implementation for <see cref="IIdempotencyStore"/> using
/// <see cref="IConnectionMultiplexer"/> and atomic Lua scripts.
/// </summary>
/// <remarks>
/// <para>
/// Correctness guarantee note: This provider enforces atomic single-instance claim acquisition and
/// replay within the configured TTL window, but does not participate in shared relational ACID transactions
/// (<see cref="ITransactionalIdempotencyStore"/>) and is subject to asynchronous master-replica failover
/// and Redis <c>maxmemory</c> eviction policies.
/// <list type="bullet">
///   <item><description>Concurrent acquisition on a single primary node is serialized by an atomic Lua script.</description></item>
///   <item><description>In-flight conflict detection and versioned completion checks hold while the key remains live in Redis.</description></item>
///   <item><description>Zombie worker protection via <c>concurrency_version</c> is bounded by key TTL; a zombie worker that completes after TTL expiry and key recreation with a reset version is rejected by <c>owner_token</c>, though Redis failover can lose un-replicated claims.</description></item>
/// </list>
/// For mission-critical financial operations requiring shared ACID transactions, prefer a relational SQL provider
/// implementing <see cref="ITransactionalIdempotencyStore"/>.
/// </para>
/// <para>
/// See <c>docs/adr/adr-013-no-idistributedcache-abstraction.md</c> for the design rationale.
/// </para>
/// </remarks>
public sealed class RedisIdempotencyStore : IIdempotencyStore
{
    private static readonly TimeSpan _defaultFailedTtl = TimeSpan.FromMinutes(5);

    private readonly IConnectionMultiplexer _redis;
    private readonly RedisIdempotencyOptions _options;

    // Lua script: atomic acquire or detect existing record
    // KEYS[1] = composite key
    // ARGV[1] = fingerprint, ARGV[2] = ownerToken, ARGV[3] = leaseTtlMs
    // Returns array: [resultCode, status_code_or_nil, data_or_nil, fingerprint_or_nil, version_or_nil]
    // resultCode: 1=acquired, 2=completed(replay), 3=in-flight, 4=fingerprint mismatch
    private const string AcquireScript = @"
local key = KEYS[1]
local existing = redis.call('HGETALL', key)
if #existing == 0 then
    redis.call('HSET', key, 'status', 'InFlight', 'fp', ARGV[1], 'owner', ARGV[2], 'ver', 1)
    redis.call('PEXPIRE', key, ARGV[3])
    return {1, false, false, ARGV[1]}
end
local map = {}
for i = 1, #existing, 2 do map[existing[i]] = existing[i+1] end
local st = map['status']
local fp = map['fp']
if st == 'Completed' then
    if fp ~= ARGV[1] then return {4, false, false, fp} end
    return {2, map['sc'], map['data'], fp}
end
if st == 'InFlight' then
    if fp ~= ARGV[1] then return {4, false, false, fp} end
    return {3, false, false, fp}
end
if st ~= 'Failed' then
    return {3, false, false, fp}
end
redis.call('HSET', key, 'status', 'InFlight', 'fp', ARGV[1], 'owner', ARGV[2], 'ver', tonumber(map['ver'] or 0)+1)
redis.call('PEXPIRE', key, ARGV[3])
return {1, false, false, ARGV[1], tonumber(map['ver'] or 0)+1}
";

    // Lua script: conditional complete (owner-token, concurrency-version, and InFlight status check)
    // KEYS[1] = composite key
    // ARGV[1] = ownerToken, ARGV[2] = statusCode, ARGV[3] = serialized data, ARGV[4] = retentionTtlMs, ARGV[5] = concurrencyVersion
    private const string CompleteScript = @"
local key = KEYS[1]
if redis.call('HGET', key, 'owner') ~= ARGV[1] then return 0 end
if tonumber(redis.call('HGET', key, 'ver') or 0) ~= tonumber(ARGV[5]) then return 0 end
if redis.call('HGET', key, 'status') ~= 'InFlight' then return 0 end
redis.call('HSET', key, 'status', 'Completed', 'sc', ARGV[2], 'data', ARGV[3])
redis.call('PEXPIRE', key, ARGV[4])
return 1
";

    // Lua script: conditional fail (owner-token and concurrency-version check, with status InFlight guard)
    // KEYS[1] = composite key
    // ARGV[1] = ownerToken, ARGV[2] = concurrencyVersion, ARGV[3] = optional custom failedTtlMs (defaults to 300000)
    private const string FailScript = @"
local key = KEYS[1]
if redis.call('HGET', key, 'owner') ~= ARGV[1] then return 0 end
if tonumber(redis.call('HGET', key, 'ver') or 0) ~= tonumber(ARGV[2]) then return 0 end
if redis.call('HGET', key, 'status') ~= 'InFlight' then return 0 end
redis.call('HSET', key, 'status', 'Failed')
if ARGV[3] then
    redis.call('PEXPIRE', key, ARGV[3])
else
    redis.call('PEXPIRE', key, 300000)
end
return 1
";

    internal const string AcquireScriptText = AcquireScript;
    internal const string CompleteScriptText = CompleteScript;
    internal const string FailScriptText = FailScript;

    /// <summary>
    /// Initializes a new instance of the <see cref="RedisIdempotencyStore"/> class with the specified Redis connection and options.
    /// </summary>
    /// <param name="redis">The Redis connection multiplexer.</param>
    /// <param name="options">The Redis store configuration options.</param>
    /// <exception cref="ArgumentNullException"><paramref name="redis"/> or <paramref name="options"/> is <see langword="null"/>.</exception>
    public RedisIdempotencyStore(IConnectionMultiplexer redis, RedisIdempotencyOptions options)
    {
        _redis = redis ?? throw new ArgumentNullException(nameof(redis));
        _options = options ?? throw new ArgumentNullException(nameof(options));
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
        cancellationToken.ThrowIfCancellationRequested();

        var redisKey = BuildKey(tenantId, scope, key.Value);
        var ownerToken = Guid.NewGuid();
        var leaseTtlMs = Math.Max(1L, (long)Math.Ceiling(leaseDuration.TotalMilliseconds));

        RedisValue[] result;
        try
        {
            var db = _redis.GetDatabase();
            result = (RedisValue[])(await db.ScriptEvaluateAsync(
                AcquireScript,
                keys: new RedisKey[] { redisKey },
                values: new RedisValue[] { fingerprint, ownerToken.ToString(), leaseTtlMs }).ConfigureAwait(false))!;
        }
        catch (Exception ex) when (ex is RedisException or RedisTimeoutException)
        {
            throw new IdempotencyTransientException("Transient Redis failure while acquiring idempotency claim.", ex);
        }

        var code = (int)result[0];
        var version = result.Length > 4 && !result[4].IsNull ? (int)result[4] : 1;

        return code switch
        {
            1 => new IdempotencyClaimResult(version > 1 ? ClaimResultStatus.AcquiredStale : ClaimResultStatus.AcquiredNew, ownerToken, version, null, null),
            2 => new IdempotencyClaimResult(ClaimResultStatus.CompletedReplay, null, null, DeserializeCachedResponse((string?)result[2], (int?)result[1]), null),
            3 => new IdempotencyClaimResult(ClaimResultStatus.InFlightConflict, null, null, null, null),
            4 => new IdempotencyClaimResult(ClaimResultStatus.FingerprintMismatch, null, null, null, (string?)result[3]),
            _ => new IdempotencyClaimResult(ClaimResultStatus.InFlightConflict, null, null, null, null)
        };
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
        cancellationToken.ThrowIfCancellationRequested();

        var redisKey = BuildKey(tenantId, scope, key.Value);
        var payload = JsonSerializer.Serialize(
            new RedisResponsePayload(statusCode, headers, responseBody.ToArray()),
            RedisIdempotencyJsonContext.Default.RedisResponsePayload);

        var ttlMs = Math.Max(1L, (long)Math.Ceiling(retentionDuration.TotalMilliseconds));

        try
        {
            var db = _redis.GetDatabase();
            var result = (int)(await db.ScriptEvaluateAsync(
                CompleteScript,
                keys: new RedisKey[] { redisKey },
                values: new RedisValue[] { ownerToken.ToString(), statusCode, payload, ttlMs, concurrencyVersion }).ConfigureAwait(false));

            return result == 1;
        }
        catch (Exception ex) when (ex is RedisException or RedisTimeoutException)
        {
            throw new IdempotencyTransientException("Transient Redis failure while marking idempotency record completed.", ex);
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
        cancellationToken.ThrowIfCancellationRequested();

        var redisKey = BuildKey(tenantId, scope, key.Value);
        var values = _options.FailedRecordTtl == _defaultFailedTtl
            ? new RedisValue[] { ownerToken.ToString(), concurrencyVersion }
            : new RedisValue[] { ownerToken.ToString(), concurrencyVersion, Math.Max(1L, (long)Math.Ceiling(_options.FailedRecordTtl.TotalMilliseconds)) };

        try
        {
            var db = _redis.GetDatabase();
            var result = (int)(await db.ScriptEvaluateAsync(
                FailScript,
                keys: new RedisKey[] { redisKey },
                values: values).ConfigureAwait(false));

            return result == 1;
        }
        catch (Exception ex) when (ex is RedisException or RedisTimeoutException)
        {
            throw new IdempotencyTransientException("Transient Redis failure while marking idempotency record failed.", ex);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Redis stores use TTL-based eviction rather than explicit cleanup. This method
    /// returns 0 and performs no operation because Redis keys expire automatically.
    /// </remarks>
    public Task<int> CleanupExpiredRecordsAsync(
        DateTimeOffset utcNow,
        int batchSize,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(0);
    }

    private string BuildKey(Guid tenantId, string scope, string keyValue)
    {
        var escapedScope = scope.IndexOfAny([':', '%']) < 0
            ? scope
            : scope.Replace("%", "%25", StringComparison.Ordinal).Replace(":", "%3A", StringComparison.Ordinal);

        return string.Concat(_options.KeyPrefix, tenantId.ToString("D"), ":", escapedScope, ":", keyValue);
    }

    private static CachedIdempotencyResponse DeserializeCachedResponse(string? json, int? statusCode)
    {
        if (string.IsNullOrWhiteSpace(json) || statusCode is null)
        {
            throw new IdempotencyTransientException("Completed idempotency record in Redis is missing its serialized response payload or status code.");
        }

        try
        {
            var payload = JsonSerializer.Deserialize(json, RedisIdempotencyJsonContext.Default.RedisResponsePayload);
            if (payload is not null)
            {
                return new CachedIdempotencyResponse(
                    payload.StatusCode,
                    payload.Headers,
                    payload.Body);
            }
        }
        catch (JsonException ex)
        {
            throw new IdempotencyTransientException("Completed idempotency record in Redis contains a corrupted JSON response payload.", ex);
        }

        throw new IdempotencyTransientException("Completed idempotency record in Redis deserialized to a null response payload.");
    }
}
