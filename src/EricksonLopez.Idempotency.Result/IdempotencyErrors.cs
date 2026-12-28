// Copyright © Erickson Lopez. MIT License.
using EricksonLopez.Result;

namespace EricksonLopez.Idempotency.Result;

/// <summary>
/// Provides domain error factory methods for idempotency failures when utilizing the Result pattern.
/// </summary>
public static class IdempotencyErrors
{
    /// <summary>
    /// Creates a conflict error indicating that an operation with the same key is actively executing.
    /// </summary>
    /// <param name="key">The conflicting idempotency key.</param>
    /// <returns>A standardized <see cref="Error"/> representing the conflict.</returns>
    public static Error InFlightConflict(string key) =>
        Error.Conflict(
            code: "Idempotency.InFlightConflict",
            description: $"An identical operation with idempotency key '{key}' is currently being processed.");

    /// <summary>
    /// Creates a validation error indicating that a key was reused with conflicting payload parameters.
    /// </summary>
    /// <param name="key">The mismatched idempotency key.</param>
    /// <returns>A standardized <see cref="Error"/> representing the validation mismatch.</returns>
    public static Error FingerprintMismatch(string key) =>
        Error.Validation(
            code: "Idempotency.FingerprintMismatch",
            description: $"The idempotency key '{key}' was previously used with a different request payload.");

    /// <summary>
    /// Creates an <see cref="ErrorType.Failure"/> domain error (<c>Idempotency.LeaseLost</c>) indicating lease expiration or fencing loss prior to completion.
    /// </summary>
    /// <param name="key">Idempotency key whose ownership lease lapsed before <c>MarkCompletedAsync</c>.</param>
    /// <returns>A failure <see cref="Error"/> with code <c>Idempotency.LeaseLost</c>.</returns>
    public static Error LeaseLost(string key) =>
        Error.Failure(
            code: "Idempotency.LeaseLost",
            description: $"Ownership lease for idempotency key '{key}' was lost before completion.");

    /// <summary>
    /// Creates an infrastructure error indicating that the primary idempotency store is temporarily unavailable.
    /// </summary>
    /// <param name="key">The idempotency key associated with the failed store operation.</param>
    /// <returns>A standardized <see cref="Error"/> representing the unavailable store.</returns>
    public static Error StoreUnavailable(string key) =>
        Error.Create(
                code: "Idempotency.StoreUnavailable",
                description: $"The idempotency store is temporarily unavailable while processing key '{key}'.")
            .WithType(ErrorType.Infrastructure)
            .Build();

    /// <summary>
    /// Creates a validation error indicating that a supplied idempotency key is missing or malformed.
    /// </summary>
    /// <param name="key">The raw invalid key value.</param>
    /// <param name="reason">An optional human-readable validation failure reason.</param>
    /// <returns>A standardized <see cref="Error"/> representing the invalid key.</returns>
    public static Error InvalidKey(string key, string? reason = null) =>
        Error.Validation(
            code: "Idempotency.InvalidKey",
            description: string.IsNullOrWhiteSpace(reason)
                ? $"The idempotency key '{key}' is invalid."
                : $"The idempotency key '{key}' is invalid: {reason}");
}
