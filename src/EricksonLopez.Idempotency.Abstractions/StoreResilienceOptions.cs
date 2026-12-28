// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Configures resilience policies and failover behaviors for storage operations.
/// </summary>
public sealed class StoreResilienceOptions
{
    /// <summary>
    /// Gets or sets the failure handling strategy used when storage operations fail due to infrastructure errors.
    /// </summary>
    /// <value>
    /// A defined <see cref="StoreFailureMode"/> value. The default value is <see cref="StoreFailureMode.FailClosedGraceful"/>.
    /// </value>
    public StoreFailureMode Mode { get; set; } = StoreFailureMode.FailClosedGraceful;

    /// <summary>
    /// Gets or sets the base number of seconds for the <c>Retry-After</c> header when the store is unavailable.
    /// </summary>
    /// <value>
    /// A positive integer specifying the delay in seconds. The default value is <c>5</c> seconds.
    /// </value>
    public int StoreUnavailableRetryAfterSeconds { get; set; } = 5;

    /// <summary>
    /// Gets or sets the base number of seconds for the <c>Retry-After</c> header on 409 in-flight conflicts.
    /// </summary>
    /// <value>
    /// A positive integer specifying the delay in seconds. The default value is <c>2</c> seconds.
    /// </value>
    public int DefaultInFlightRetryAfterSeconds { get; set; } = 2;

    /// <summary>
    /// Gets or sets a value indicating whether the in-memory fallback cache is enabled for resilient replay during store outages.
    /// </summary>
    /// <value>
    /// <see langword="true"/> to enable the fallback cache; otherwise, <see langword="false"/>. The default value is <see langword="true"/>.
    /// </value>
    public bool EnableFallbackCache { get; set; } = true;

    /// <summary>
    /// Gets or sets the retention duration for entries stored in the fallback cache.
    /// </summary>
    /// <value>
    /// A <see cref="TimeSpan"/> strictly greater than <see cref="TimeSpan.Zero"/>. The default value is <c>24</c> hours.
    /// </value>
    public TimeSpan FallbackCacheRetention { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Gets or sets the maximum number of entries maintained in the fallback cache.
    /// </summary>
    /// <value>
    /// A positive integer specifying the maximum entry capacity. The default value is <c>10,000</c>.
    /// </value>
    public int MaxFallbackCacheEntries { get; set; } = 10_000;
}
