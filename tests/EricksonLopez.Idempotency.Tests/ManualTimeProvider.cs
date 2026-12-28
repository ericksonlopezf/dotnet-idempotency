// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Idempotency.Tests;

/// <summary>
/// A controllable <see cref="TimeProvider"/> for deterministic time-based testing.
/// </summary>
public sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _utcNow;

    public ManualTimeProvider(DateTimeOffset initialUtcNow)
    {
        _utcNow = initialUtcNow;
    }

    public ManualTimeProvider()
        : this(new DateTimeOffset(2026, 11, 7, 12, 0, 0, TimeSpan.Zero))
    {
    }

    public override DateTimeOffset GetUtcNow() => _utcNow;

    /// <summary>
    /// Advances the simulated time by the specified duration.
    /// </summary>
    /// <param name="duration">The time duration to advance.</param>
    public void Advance(TimeSpan duration)
    {
        _utcNow = _utcNow.Add(duration);
    }

    public void SetUtcNow(DateTimeOffset time)
    {
        _utcNow = time;
    }
}
