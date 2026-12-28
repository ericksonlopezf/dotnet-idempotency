// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Idempotency.Testing;

/// <summary>
/// Provides a thread-safe in-memory implementation of <see cref="IIdempotencyStore"/> for unit testing and local development.
/// </summary>
/// <remarks>
/// This store maintains records in a thread-safe in-memory collection keyed by structured composite tuples
/// and supports deterministic time control via <see cref="TimeProvider"/>. It is intended for testing and development environments only.
/// </remarks>
public sealed class InMemoryIdempotencyStore : IIdempotencyStore
{
    private static readonly IReadOnlyDictionary<string, string[]> _emptyHeaders =
        new ReadOnlyDictionary<string, string[]>(new Dictionary<string, string[]>(0));

    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<(Guid TenantId, string Scope, string Key), StoredRecord> _records = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryIdempotencyStore"/> class.
    /// </summary>
    /// <param name="timeProvider">Optional time provider for deterministic time manipulation in unit tests.</param>
    public InMemoryIdempotencyStore(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public Task<IdempotencyClaimResult> TryAcquireAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        string fingerprint,
        TimeSpan leaseDuration,
        TimeSpan retentionDuration,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var recordKey = BuildKey(tenantId, scope, key);
        var now = _timeProvider.GetUtcNow();
        var ownerToken = Guid.NewGuid();
        var leaseExpiresAt = now.Add(leaseDuration);
        var retentionExpiresAt = now.Add(retentionDuration);

        while (true)
        {
            if (_records.TryGetValue(recordKey, out var existing))
            {
                // 1. While within the retention window, reject any payload tampering / key hijacking across ALL statuses (INV-04 / Feature 16)
                if (existing.RetentionExpiresAtUtc >= now &&
                    !string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    return Task.FromResult(new IdempotencyClaimResult(
                        ClaimResultStatus.FingerprintMismatch, null, null, null, existing.Fingerprint));
                }

                // 2. Unexpired completed record replays cached response
                if (existing.Status == IdempotencyStatus.Completed && existing.RetentionExpiresAtUtc >= now)
                {
                    var cachedResponse = new CachedIdempotencyResponse(
                        existing.StatusCode,
                        CloneHeaders(existing.Headers),
                        existing.ResponseBody.ToArray());

                    return Task.FromResult(new IdempotencyClaimResult(
                        ClaimResultStatus.CompletedReplay, null, null, cachedResponse, existing.Fingerprint));
                }

                // 3. Active in-flight processing lease returns conflict
                if (existing.Status == IdempotencyStatus.Processing && existing.LeaseExpiresAtUtc >= now)
                {
                    return Task.FromResult(new IdempotencyClaimResult(
                        ClaimResultStatus.InFlightConflict, null, null, null, existing.Fingerprint));
                }

                // 3. Steal expired lease, retry failed record, or recycle retention-expired completed record
                var updated = existing with
                {
                    Fingerprint = fingerprint,
                    Status = IdempotencyStatus.Processing,
                    OwnerToken = ownerToken,
                    ConcurrencyVersion = existing.ConcurrencyVersion + 1,
                    StatusCode = 0,
                    Headers = null,
                    ResponseBody = ReadOnlyMemory<byte>.Empty,
                    LeaseExpiresAtUtc = leaseExpiresAt,
                    RetentionExpiresAtUtc = retentionExpiresAt
                };

                if (_records.TryUpdate(recordKey, updated, existing))
                {
                    return Task.FromResult(new IdempotencyClaimResult(
                        ClaimResultStatus.AcquiredStale, ownerToken, updated.ConcurrencyVersion, null, null));
                }
            }
            else
            {
                var newRecord = new StoredRecord(
                    Fingerprint: fingerprint,
                    Status: IdempotencyStatus.Processing,
                    OwnerToken: ownerToken,
                    ConcurrencyVersion: 1,
                    StatusCode: 0,
                    Headers: null,
                    ResponseBody: ReadOnlyMemory<byte>.Empty,
                    LeaseExpiresAtUtc: leaseExpiresAt,
                    RetentionExpiresAtUtc: retentionExpiresAt);

                if (_records.TryAdd(recordKey, newRecord))
                {
                    return Task.FromResult(new IdempotencyClaimResult(
                        ClaimResultStatus.AcquiredNew, ownerToken, 1, null, null));
                }
            }
        }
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
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var recordKey = BuildKey(tenantId, scope, key);
        var now = _timeProvider.GetUtcNow();
        var clonedHeaders = CloneHeaders(headers);
        var clonedBody = responseBody.ToArray();

        while (_records.TryGetValue(recordKey, out var existing))
        {
            if (existing.Status != IdempotencyStatus.Processing ||
                existing.OwnerToken != ownerToken ||
                existing.ConcurrencyVersion != concurrencyVersion)
            {
                return Task.FromResult(false);
            }

            var updated = existing with
            {
                Status = IdempotencyStatus.Completed,
                StatusCode = statusCode,
                Headers = clonedHeaders,
                ResponseBody = clonedBody,
                RetentionExpiresAtUtc = now.Add(retentionDuration)
            };

            if (_records.TryUpdate(recordKey, updated, existing))
            {
                return Task.FromResult(true);
            }
        }

        return Task.FromResult(false);
    }

    /// <inheritdoc />
    public Task<bool> MarkFailedAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        Guid ownerToken,
        int concurrencyVersion,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var recordKey = BuildKey(tenantId, scope, key);

        while (_records.TryGetValue(recordKey, out var existing))
        {
            if (existing.Status != IdempotencyStatus.Processing ||
                existing.OwnerToken != ownerToken ||
                existing.ConcurrencyVersion != concurrencyVersion)
            {
                return Task.FromResult(false);
            }

            var updated = existing with
            {
                Status = IdempotencyStatus.Failed
            };

            if (_records.TryUpdate(recordKey, updated, existing))
            {
                return Task.FromResult(true);
            }
        }

        return Task.FromResult(false);
    }

    /// <inheritdoc />
    public Task<int> CleanupExpiredRecordsAsync(
        DateTimeOffset utcNow,
        int batchSize,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (batchSize <= 0)
        {
            return Task.FromResult(0);
        }

        var count = 0;
        var dictCollection = (ICollection<KeyValuePair<(Guid TenantId, string Scope, string Key), StoredRecord>>)_records;

        foreach (var entry in _records)
        {
            if (count >= batchSize)
            {
                break;
            }

            var record = entry.Value;
            var isRetentionExpired = record.RetentionExpiresAtUtc < utcNow;
            var isSafeToPurge = record.Status != IdempotencyStatus.Processing || record.LeaseExpiresAtUtc < utcNow;

            if (isRetentionExpired && isSafeToPurge && dictCollection.Remove(entry))
            {
                count++;
            }
        }

        return Task.FromResult(count);
    }

    /// <summary>
    /// Removes all stored idempotency records from memory.
    /// </summary>
    public void Clear() => _records.Clear();

    private static (Guid TenantId, string Scope, string Key) BuildKey(Guid tenantId, string scope, IdempotencyKey key) =>
        (tenantId, scope, key.Value);

    private static IReadOnlyDictionary<string, string[]> CloneHeaders(IReadOnlyDictionary<string, string[]>? source)
    {
        if (source is null || source.Count == 0)
        {
            return _emptyHeaders;
        }

        var copy = new Dictionary<string, string[]>(source.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in source)
        {
            var values = kvp.Value;
            copy[kvp.Key] = values is null ? [] : (string[])values.Clone();
        }

        return new ReadOnlyDictionary<string, string[]>(copy);
    }

    private sealed record StoredRecord(
        string Fingerprint,
        IdempotencyStatus Status,
        Guid OwnerToken,
        int ConcurrencyVersion,
        int StatusCode,
        IReadOnlyDictionary<string, string[]>? Headers,
        ReadOnlyMemory<byte> ResponseBody,
        DateTimeOffset LeaseExpiresAtUtc,
        DateTimeOffset RetentionExpiresAtUtc);
}
