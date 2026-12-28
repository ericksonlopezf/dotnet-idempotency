// Copyright © Erickson Lopez. MIT License.

namespace EricksonLopez.Idempotency;

/// <summary>
/// Defines a contract for accessing the current <see cref="IdempotencyContext"/> across execution flows.
/// </summary>
public interface IIdempotencyContextAccessor
{
    /// <summary>
    /// Gets or sets the current <see cref="IdempotencyContext"/>.
    /// </summary>
    IdempotencyContext? IdempotencyContext { get; set; }
}
