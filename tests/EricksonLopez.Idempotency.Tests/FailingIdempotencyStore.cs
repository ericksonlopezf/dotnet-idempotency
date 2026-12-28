// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Idempotency.Exceptions;

namespace EricksonLopez.Idempotency.Tests;

/// <summary>
/// A test store that simulates persistent storage infrastructure outages and timeouts.
/// </summary>
public sealed class FailingIdempotencyStore : IIdempotencyStore
{
    private readonly Exception _failureException;

    public FailingIdempotencyStore(Exception? failureException = null)
    {
        _failureException = failureException ?? new IdempotencyTransientException("Simulated persistent store outage.");
    }

    public Task<IdempotencyClaimResult> TryAcquireAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        string fingerprint,
        TimeSpan leaseDuration,
        TimeSpan retentionDuration,
        CancellationToken cancellationToken = default)
    {
        return Task.FromException<IdempotencyClaimResult>(_failureException);
    }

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
        return Task.FromException<bool>(_failureException);
    }

    public Task<bool> MarkFailedAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        Guid ownerToken,
        int concurrencyVersion,
        CancellationToken cancellationToken = default)
    {
        return Task.FromException<bool>(_failureException);
    }

    public Task<int> CleanupExpiredRecordsAsync(
        DateTimeOffset utcNow,
        int batchSize,
        CancellationToken cancellationToken = default)
    {
        return Task.FromException<int>(_failureException);
    }
}
