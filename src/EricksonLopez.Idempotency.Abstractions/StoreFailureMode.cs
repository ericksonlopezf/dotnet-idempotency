// Copyright © Erickson Lopez. MIT License.

namespace EricksonLopez.Idempotency;

/// <summary>
/// Specifies the failure handling strategy when the persistent idempotency store encounters an infrastructure failure.
/// </summary>
public enum StoreFailureMode
{
    /// <summary>
    /// Specifies strict fail-closed handling that returns HTTP 503 Service Unavailable with ProblemDetails and Retry-After
    /// to prevent duplicate execution during persistent store outages. This is the default mode.
    /// </summary>
    FailClosedGraceful = 0,

    /// <summary>
    /// Specifies permissive fail-open handling for non-critical endpoints that bypasses idempotency caching,
    /// executes the handler unkeyed, and emits diagnostic warnings.
    /// </summary>
    FailOpenWithAudit = 1,

    /// <summary>
    /// Specifies resilient failover using an in-memory fallback cache to replay cached responses
    /// during persistent storage outages.
    /// </summary>
    FallbackCache = 2
}
