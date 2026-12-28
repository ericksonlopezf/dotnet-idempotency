// Copyright © Erickson Lopez. MIT License.

namespace EricksonLopez.Idempotency;

/// <summary>
/// Specifies the execution outcome of an idempotent pipeline run orchestrated by <c>IdempotencyEngine</c>.
/// </summary>
public enum IdempotencyPipelineOutcome
{
    /// <summary>
    /// Indicates that the operation successfully acquired lease ownership, executed the delegate, and marked the completed response in the store.
    /// </summary>
    Executed = 0,

    /// <summary>
    /// Indicates that the operation matched an existing completed idempotency record and replayed the previously cached response.
    /// </summary>
    Replayed = 1,

    /// <summary>
    /// Indicates that a concurrent operation with the same idempotency key is currently executing and holds an active lease.
    /// </summary>
    InFlightConflict = 2,

    /// <summary>
    /// Indicates that the idempotency key exists but was previously recorded with a different request fingerprint.
    /// </summary>
    FingerprintMismatch = 3,

    /// <summary>
    /// Indicates that the operation executed the delegate, but the resulting status code was not cacheable under the active policy,
    /// causing the execution lease to be marked as failed / released without response caching.
    /// </summary>
    UncachedFailure = 4
}
