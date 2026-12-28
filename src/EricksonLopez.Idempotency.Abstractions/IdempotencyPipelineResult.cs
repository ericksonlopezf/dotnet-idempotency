// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Represents the result of an idempotency pipeline execution, containing the pipeline outcome,
/// status code, response headers, body payload, and contextual metadata.
/// </summary>
public sealed record IdempotencyPipelineResult
{
    private static readonly IReadOnlyDictionary<string, string[]> _emptyHeaders = ReadOnlyDictionary<string, string[]>.Empty;

    /// <summary>
    /// Initializes a new instance of the <see cref="IdempotencyPipelineResult"/> record.
    /// </summary>
    public IdempotencyPipelineResult()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="IdempotencyPipelineResult"/> record with the specified outcome and response components.
    /// </summary>
    /// <param name="outcome">The pipeline execution outcome.</param>
    /// <param name="statusCode">The HTTP or logical status code.</param>
    /// <param name="headers">The response headers dictionary.</param>
    /// <param name="body">The serialized raw body payload.</param>
    /// <param name="key">The optional idempotency key.</param>
    /// <param name="existingFingerprint">The existing stored fingerprint, if a mismatch occurred.</param>
    /// <param name="incomingFingerprint">The incoming request fingerprint, if a mismatch occurred.</param>
    [SetsRequiredMembers]
    public IdempotencyPipelineResult(
        IdempotencyPipelineOutcome outcome,
        int statusCode = 0,
        IReadOnlyDictionary<string, string[]>? headers = null,
        ReadOnlyMemory<byte> body = default,
        IdempotencyKey? key = null,
        string? existingFingerprint = null,
        string? incomingFingerprint = null)
    {
        Outcome = outcome;
        StatusCode = statusCode;
        Headers = headers ?? _emptyHeaders;
        Body = body;
        Key = key;
        ExistingFingerprint = existingFingerprint;
        IncomingFingerprint = incomingFingerprint;
    }

    /// <summary>
    /// Gets the outcome of the pipeline execution.
    /// </summary>
    public required IdempotencyPipelineOutcome Outcome { get; init; }

    /// <summary>
    /// Gets the HTTP or logical status code associated with the response.
    /// </summary>
    public int StatusCode { get; init; }

    /// <summary>
    /// Gets the collection of headers associated with the response.
    /// </summary>
    public IReadOnlyDictionary<string, string[]> Headers { get; init; } = _emptyHeaders;

    /// <summary>
    /// Gets the serialized raw response body payload.
    /// </summary>
    public ReadOnlyMemory<byte> Body { get; init; } = ReadOnlyMemory<byte>.Empty;

    /// <summary>
    /// Gets the idempotency key associated with this pipeline execution, if available.
    /// </summary>
    public IdempotencyKey? Key { get; init; }

    /// <summary>
    /// Gets the existing recorded fingerprint when <see cref="Outcome"/> is <see cref="IdempotencyPipelineOutcome.FingerprintMismatch"/>.
    /// </summary>
    public string? ExistingFingerprint { get; init; }

    /// <summary>
    /// Gets the incoming request fingerprint when <see cref="Outcome"/> is <see cref="IdempotencyPipelineOutcome.FingerprintMismatch"/>.
    /// </summary>
    public string? IncomingFingerprint { get; init; }

    /// <summary>
    /// Gets a value indicating whether this pipeline result represents a replayed cached response.
    /// </summary>
    public bool IsReplay => Outcome == IdempotencyPipelineOutcome.Replayed;

    /// <summary>
    /// Gets a value indicating whether the pipeline execution completed successfully (either fresh execution or replay).
    /// </summary>
    public bool IsSuccess => Outcome is IdempotencyPipelineOutcome.Executed or IdempotencyPipelineOutcome.Replayed;

    /// <summary>
    /// Creates a successful <see cref="IdempotencyPipelineResult"/> representing a newly executed operation.
    /// </summary>
    /// <param name="response">The executed response details.</param>
    /// <param name="key">The optional idempotency key.</param>
    /// <returns>A new <see cref="IdempotencyPipelineResult"/> with <see cref="IdempotencyPipelineOutcome.Executed"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="response"/> is <see langword="null"/>.</exception>
    public static IdempotencyPipelineResult FromExecuted(ExecutionResponse response, IdempotencyKey? key = null)
    {
        ArgumentNullException.ThrowIfNull(response);
        return new()
        {
            Outcome = IdempotencyPipelineOutcome.Executed,
            StatusCode = response.StatusCode,
            Headers = response.Headers,
            Body = response.Body,
            Key = key
        };
    }

    /// <summary>
    /// Creates an <see cref="IdempotencyPipelineResult"/> representing an executed operation whose response was not cached under the active policy.
    /// </summary>
    /// <param name="response">The executed response details.</param>
    /// <param name="key">The optional idempotency key.</param>
    /// <returns>A new <see cref="IdempotencyPipelineResult"/> with <see cref="IdempotencyPipelineOutcome.UncachedFailure"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="response"/> is <see langword="null"/>.</exception>
    public static IdempotencyPipelineResult FromUncached(ExecutionResponse response, IdempotencyKey? key = null)
    {
        ArgumentNullException.ThrowIfNull(response);
        return new()
        {
            Outcome = IdempotencyPipelineOutcome.UncachedFailure,
            StatusCode = response.StatusCode,
            Headers = response.Headers,
            Body = response.Body,
            Key = key
        };
    }

    /// <summary>
    /// Creates an <see cref="IdempotencyPipelineResult"/> representing a replayed cached response.
    /// </summary>
    /// <param name="cached">The cached response data, or <see langword="null"/> if the cached response carried no payload (e.g., HTTP 204 No Content).</param>
    /// <param name="key">The optional idempotency key.</param>
    /// <returns>A new <see cref="IdempotencyPipelineResult"/> with <see cref="IdempotencyPipelineOutcome.Replayed"/>.</returns>
    public static IdempotencyPipelineResult FromReplay(CachedIdempotencyResponse? cached, IdempotencyKey? key = null) =>
        new()
        {
            Outcome = IdempotencyPipelineOutcome.Replayed,
            StatusCode = cached?.StatusCode ?? 200,
            Headers = cached?.Headers ?? _emptyHeaders,
            Body = cached?.Body ?? ReadOnlyMemory<byte>.Empty,
            Key = key
        };

    /// <summary>
    /// Creates an <see cref="IdempotencyPipelineResult"/> representing an in-flight conflict.
    /// </summary>
    /// <param name="key">The conflicting idempotency key.</param>
    /// <returns>A new <see cref="IdempotencyPipelineResult"/> with <see cref="IdempotencyPipelineOutcome.InFlightConflict"/>.</returns>
    public static IdempotencyPipelineResult FromConflict(IdempotencyKey key) =>
        new()
        {
            Outcome = IdempotencyPipelineOutcome.InFlightConflict,
            Key = key
        };

    /// <summary>
    /// Creates an <see cref="IdempotencyPipelineResult"/> representing a fingerprint mismatch collision.
    /// </summary>
    /// <param name="key">The idempotency key that experienced the collision.</param>
    /// <param name="existingFingerprint">The previously recorded fingerprint.</param>
    /// <param name="incomingFingerprint">The incoming request fingerprint that differed.</param>
    /// <returns>A new <see cref="IdempotencyPipelineResult"/> with <see cref="IdempotencyPipelineOutcome.FingerprintMismatch"/>.</returns>
    public static IdempotencyPipelineResult FromFingerprintMismatch(
        IdempotencyKey key,
        string? existingFingerprint,
        string incomingFingerprint) =>
        new()
        {
            Outcome = IdempotencyPipelineOutcome.FingerprintMismatch,
            Key = key,
            ExistingFingerprint = existingFingerprint,
            IncomingFingerprint = incomingFingerprint
        };
}
