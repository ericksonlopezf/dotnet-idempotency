// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Encapsulates configuration options for the idempotency cleanup background service.
/// </summary>
public sealed class IdempotencyCleanupOptions
{
    private TimeSpan _interval = TimeSpan.FromHours(1);
    private int _batchSize = 1000;
    private int _maxBatchesPerCycle = 100;

    /// <summary>
    /// Gets or sets the interval between consecutive cleanup cycles.
    /// </summary>
    /// <value>
    /// A <see cref="TimeSpan"/> strictly greater than <see cref="TimeSpan.Zero"/>. The default value is <c>1</c> hour.
    /// </value>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is less than or equal to <see cref="TimeSpan.Zero"/>.</exception>
    public TimeSpan Interval
    {
        get => _interval;
        set
        {
            if (value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Cleanup Interval must be greater than TimeSpan.Zero.");
            }
            _interval = value;
        }
    }

    /// <summary>
    /// Gets or sets the maximum number of expired records to purge per database delete statement.
    /// </summary>
    /// <value>
    /// A positive integer specifying the batch size in records. The default value is <c>1,000</c>.
    /// </value>
    /// <remarks>Limiting the batch size prevents long-running deletes from impacting concurrent store operations.</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is less than or equal to zero.</exception>
    public int BatchSize
    {
        get => _batchSize;
        set
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Cleanup BatchSize must be greater than zero.");
            }
            _batchSize = value;
        }
    }

    /// <summary>
    /// Gets or sets the maximum number of consecutive full batches to drain within a single cleanup cycle
    /// before yielding back to the interval timer.
    /// </summary>
    /// <value>
    /// A positive integer specifying the maximum batch count per cycle. The default value is <c>100</c>.
    /// </value>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is less than or equal to zero.</exception>
    public int MaxBatchesPerCycle
    {
        get => _maxBatchesPerCycle;
        set
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Cleanup MaxBatchesPerCycle must be greater than zero.");
            }
            _maxBatchesPerCycle = value;
        }
    }
}
