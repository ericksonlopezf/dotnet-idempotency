// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Idempotency.Redis;

/// <summary>
/// Encapsulates configuration options for the Redis idempotency store.
/// </summary>
public sealed class RedisIdempotencyOptions
{
    /// <summary>
    /// Gets or sets the key prefix applied to all Redis keys managed by this store.
    /// </summary>
    /// <value>
    /// A string prefix prepended to all Redis idempotency keys. The default value is <c>"idempotency:"</c>.
    /// </value>
    /// <remarks>
    /// All idempotency record keys are namespaced under this prefix to avoid collisions
    /// with other Redis data.
    /// </remarks>
    public string KeyPrefix { get; set; } = "idempotency:";

    /// <summary>
    /// Gets or sets the time-to-live applied to failed idempotency records so monotonically incremented
    /// concurrency versions remain preserved across immediate retry cycles.
    /// </summary>
    /// <value>
    /// A <see cref="TimeSpan"/> specifying the retention duration for failed records. The default value is <c>5</c> minutes.
    /// </value>
    public TimeSpan FailedRecordTtl { get; set; } = TimeSpan.FromMinutes(5);
}
