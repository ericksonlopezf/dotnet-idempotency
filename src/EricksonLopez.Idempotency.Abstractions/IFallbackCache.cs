// Copyright © Erickson Lopez. MIT License.
using System;
using System.Diagnostics.CodeAnalysis;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Defines the abstraction for an in-memory fallback cache to provide high-resilience idempotency
/// replay when the primary persistent storage provider is unavailable.
/// </summary>
public interface IFallbackCache
{
    /// <summary>
    /// Attempts to retrieve a completed idempotency response entry from the fallback cache.
    /// </summary>
    /// <param name="key">The idempotency cache key.</param>
    /// <param name="entry">When this method returns, contains the cached entry if found and unexpired; otherwise, <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if an unexpired entry was found; otherwise, <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty or whitespace.</exception>
    bool TryGet(string key, [NotNullWhen(true)] out FallbackCacheEntry? entry);

    /// <summary>
    /// Stores or updates an idempotency response entry in the fallback cache.
    /// </summary>
    /// <param name="key">The idempotency cache key.</param>
    /// <param name="entry">The response entry to cache.</param>
    /// <param name="retentionDuration">The retention duration before eviction.</param>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="entry"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty or whitespace.</exception>
    [SuppressMessage("Design", "CA1716:Identifiers should not match keywords", Justification = "Standard cache API name matching Microsoft.Extensions.Caching")]
    void Set(string key, FallbackCacheEntry entry, TimeSpan retentionDuration);

    /// <summary>
    /// Attempts to acquire an in-flight lease in the fallback cache.
    /// </summary>
    /// <param name="key">The idempotency cache key.</param>
    /// <param name="fingerprint">The cryptographic fingerprint of the request.</param>
    /// <param name="leaseDuration">The lease duration.</param>
    /// <param name="ownerToken">When successful, contains the unique token for the lease owner.</param>
    /// <returns><see langword="true"/> if the lease was acquired; otherwise, <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty or whitespace.</exception>
    bool TryAcquire(string key, string fingerprint, TimeSpan leaseDuration, out Guid ownerToken);

    /// <summary>
    /// Releases an acquired in-flight lease if the owner token matches.
    /// </summary>
    /// <param name="key">The idempotency cache key.</param>
    /// <param name="ownerToken">The lease owner token.</param>
    void Release(string key, Guid ownerToken);

    /// <summary>
    /// Removes an entry from the fallback cache.
    /// </summary>
    /// <param name="key">The idempotency cache key.</param>
    void Remove(string key);

    /// <summary>
    /// Clears all entries from the fallback cache.
    /// </summary>
    void Clear();
}
