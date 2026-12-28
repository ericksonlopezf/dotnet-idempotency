// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Microsoft.Extensions.Options;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Provides a high-performance, thread-safe, memory-bounded fallback cache implementing <see cref="IFallbackCache"/>
/// using <see cref="ConcurrentDictionary{TKey, TValue}"/> with TTL eviction and zero-LOH capacity controls.
/// </summary>
public sealed class MemoryFallbackCache : IFallbackCache
{
    private readonly ConcurrentDictionary<string, FallbackCacheEntry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (Guid OwnerToken, string Fingerprint, DateTimeOffset LeaseExpiresAtUtc)> _leases = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;
    private readonly int _maxCapacity;
    private readonly Lock _stateLock = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="MemoryFallbackCache"/> class with explicit capacity and time provider.
    /// </summary>
    /// <param name="timeProvider">The time provider for deterministic time computation.</param>
    /// <param name="maxCapacity">The maximum capacity before pruning oldest entries.</param>
    public MemoryFallbackCache(TimeProvider? timeProvider = null, int maxCapacity = 10_000)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxCapacity = maxCapacity > 0 ? maxCapacity : 10_000;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MemoryFallbackCache"/> class from configured options.
    /// </summary>
    /// <param name="options">The idempotency options accessor.</param>
    /// <param name="timeProvider">The optional time provider.</param>
    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public MemoryFallbackCache(IOptions<IdempotencyOptions> options, TimeProvider? timeProvider = null)
        : this(timeProvider, options?.Value?.StoreResilience?.MaxFallbackCacheEntries ?? 10_000)
    {
    }

    /// <inheritdoc />
    public bool TryGet(string key, [NotNullWhen(true)] out FallbackCacheEntry? entry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var now = _timeProvider.GetUtcNow();

        if (_entries.TryGetValue(key, out var cached))
        {
            if (cached.RetentionExpiresAtUtc >= now)
            {
                entry = cached;
                return true;
            }

            _entries.TryRemove(new KeyValuePair<string, FallbackCacheEntry>(key, cached));
        }

        entry = null;
        return false;
    }

    /// <inheritdoc />
    public void Set(string key, FallbackCacheEntry entry, TimeSpan retentionDuration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(entry);

        var now = _timeProvider.GetUtcNow();
        EnforceCapacity(now);

        var expiresAt = entry.RetentionExpiresAtUtc > now
            ? entry.RetentionExpiresAtUtc
            : now.Add(retentionDuration > TimeSpan.Zero ? retentionDuration : TimeSpan.FromHours(24));

        var adjustedEntry = entry with { RetentionExpiresAtUtc = expiresAt };
        lock (_stateLock)
        {
            _entries[key] = adjustedEntry;
            _leases.TryRemove(key, out _);
        }
    }

    /// <inheritdoc />
    public bool TryAcquire(string key, string fingerprint, TimeSpan leaseDuration, out Guid ownerToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var now = _timeProvider.GetUtcNow();
        var token = Guid.NewGuid();
        var duration = leaseDuration > TimeSpan.Zero ? leaseDuration : TimeSpan.FromSeconds(30);
        var leaseExpiry = now.Add(duration);

        lock (_stateLock)
        {
            if (_entries.TryGetValue(key, out var completed) && completed.RetentionExpiresAtUtc >= now)
            {
                ownerToken = Guid.Empty;
                return false;
            }

            if (!_leases.TryGetValue(key, out var existing) || existing.LeaseExpiresAtUtc < now)
            {
                _leases[key] = (token, fingerprint, leaseExpiry);
                ownerToken = token;
                return true;
            }

            ownerToken = Guid.Empty;
            return false;
        }
    }

    /// <inheritdoc />
    public void Release(string key, Guid ownerToken)
    {
        if (string.IsNullOrWhiteSpace(key) || ownerToken == Guid.Empty)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_leases.TryGetValue(key, out var existing) && existing.OwnerToken == ownerToken)
            {
                _leases.TryRemove(new KeyValuePair<string, (Guid OwnerToken, string Fingerprint, DateTimeOffset LeaseExpiresAtUtc)>(key, existing));
            }
        }
    }

    /// <inheritdoc />
    public void Remove(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        lock (_stateLock)
        {
            _entries.TryRemove(key, out _);
            _leases.TryRemove(key, out _);
        }
    }

    /// <inheritdoc />
    public void Clear()
    {
        lock (_stateLock)
        {
            _entries.Clear();
            _leases.Clear();
        }
    }

    private void EnforceCapacity(DateTimeOffset now)
    {
        if (_entries.Count < _maxCapacity)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_entries.Count < _maxCapacity)
            {
                return;
            }

            foreach (var kvp in _entries)
            {
                if (kvp.Value.RetentionExpiresAtUtc < now)
                {
                    _entries.TryRemove(kvp);
                }
            }

            foreach (var kvp in _leases)
            {
                if (kvp.Value.LeaseExpiresAtUtc < now)
                {
                    _leases.TryRemove(kvp);
                }
            }

            if (_entries.Count >= _maxCapacity)
            {
                // Bounded max-heap of size toEvictCount (e.g. 1,000 items max = ~24 KB, never >= 85 KB LOH!)
                var toEvictCount = Math.Max(1, _maxCapacity / 10);
                var oldestHeap = new PriorityQueue<string, long>(toEvictCount + 1);

                foreach (var kvp in _entries)
                {
                    // Negate ticks so PriorityQueue (min-heap) keeps the largest ticks at the root for pop,
                    // retaining only the smallest `toEvictCount` CreatedAtUtc items.
                    var negatedTicks = -kvp.Value.CreatedAtUtc.UtcTicks;
                    oldestHeap.Enqueue(kvp.Key, negatedTicks);
                    if (oldestHeap.Count > toEvictCount)
                    {
                        oldestHeap.Dequeue();
                    }
                }

                while (oldestHeap.Count > 0)
                {
                    var evictKey = oldestHeap.Dequeue();
                    _entries.TryRemove(evictKey, out _);
                }
            }
        }
    }
}
