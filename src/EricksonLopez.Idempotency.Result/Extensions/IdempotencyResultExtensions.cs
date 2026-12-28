// Copyright © Erickson Lopez. MIT License.
using System;
using EricksonLopez.Result;

namespace EricksonLopez.Idempotency.Result;

/// <summary>
/// Provides extension methods for <see cref="IdempotencyClaimResult"/> and <see cref="IdempotencyPipelineResult"/>
/// to convert idempotency outcomes into functional <see cref="EricksonLopez.Result.Result"/> and <see cref="Result{T}"/> instances.
/// </summary>
public static class IdempotencyResultExtensions
{
    /// <summary>
    /// Converts a conflicted or mismatched claim result into a corresponding failure <see cref="Result{T}"/>.
    /// </summary>
    /// <typeparam name="T">The result payload type.</typeparam>
    /// <param name="claimResult">The claim outcome to evaluate.</param>
    /// <param name="key">The idempotency key string.</param>
    /// <returns>
    /// A failure <see cref="Result{T}"/> if the claim encountered a conflict or mismatch; otherwise, <see langword="null"/>.
    /// </returns>
    public static Result<T>? AsErrorResult<T>(this IdempotencyClaimResult claimResult, string key)
    {
        if (claimResult.Status == ClaimResultStatus.FingerprintMismatch)
        {
            return Result<T>.Failure(IdempotencyErrors.FingerprintMismatch(key));
        }

        if (claimResult.Status == ClaimResultStatus.InFlightConflict)
        {
            return Result<T>.Failure(IdempotencyErrors.InFlightConflict(key));
        }

        return null;
    }

    /// <summary>
    /// Converts a conflicted or mismatched claim result into a non-generic failure <see cref="EricksonLopez.Result.Result"/>.
    /// </summary>
    /// <param name="claimResult">The claim outcome to evaluate.</param>
    /// <param name="key">The idempotency key string.</param>
    /// <returns>
    /// A failure <see cref="EricksonLopez.Result.Result"/> if the claim encountered a conflict or mismatch; otherwise, <see langword="null"/>.
    /// </returns>
    public static EricksonLopez.Result.Result? AsErrorResult(this IdempotencyClaimResult claimResult, string key)
    {
        if (claimResult.Status == ClaimResultStatus.FingerprintMismatch)
        {
            return EricksonLopez.Result.Result.Failure(IdempotencyErrors.FingerprintMismatch(key));
        }

        if (claimResult.Status == ClaimResultStatus.InFlightConflict)
        {
            return EricksonLopez.Result.Result.Failure(IdempotencyErrors.InFlightConflict(key));
        }

        return null;
    }

    /// <summary>
    /// Converts a conflicted or mismatched pipeline result into a corresponding failure <see cref="Result{T}"/>.
    /// </summary>
    /// <typeparam name="T">The result payload type.</typeparam>
    /// <param name="pipelineResult">The pipeline execution result to evaluate.</param>
    /// <param name="keyOverride">An optional key override when <see cref="IdempotencyPipelineResult.Key"/> is empty or null.</param>
    /// <returns>
    /// A failure <see cref="Result{T}"/> if the pipeline outcome is <see cref="IdempotencyPipelineOutcome.InFlightConflict"/>
    /// or <see cref="IdempotencyPipelineOutcome.FingerprintMismatch"/>; otherwise, <see langword="null"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="pipelineResult"/> is <see langword="null"/>.</exception>
    public static Result<T>? AsErrorResult<T>(this IdempotencyPipelineResult pipelineResult, string? keyOverride = null)
    {
        ArgumentNullException.ThrowIfNull(pipelineResult);
        var effectiveKey = keyOverride ?? pipelineResult.Key?.Value ?? string.Empty;

        return pipelineResult.Outcome switch
        {
            IdempotencyPipelineOutcome.FingerprintMismatch => Result<T>.Failure(IdempotencyErrors.FingerprintMismatch(effectiveKey)),
            IdempotencyPipelineOutcome.InFlightConflict => Result<T>.Failure(IdempotencyErrors.InFlightConflict(effectiveKey)),
            _ => (Result<T>?)null
        };
    }

    /// <summary>
    /// Converts a conflicted or mismatched pipeline result into a non-generic failure <see cref="EricksonLopez.Result.Result"/>.
    /// </summary>
    /// <param name="pipelineResult">The pipeline execution result to evaluate.</param>
    /// <param name="keyOverride">An optional key override when <see cref="IdempotencyPipelineResult.Key"/> is empty or null.</param>
    /// <returns>
    /// A failure <see cref="EricksonLopez.Result.Result"/> if the pipeline outcome is <see cref="IdempotencyPipelineOutcome.InFlightConflict"/>
    /// or <see cref="IdempotencyPipelineOutcome.FingerprintMismatch"/>; otherwise, <see langword="null"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="pipelineResult"/> is <see langword="null"/>.</exception>
    public static EricksonLopez.Result.Result? AsErrorResult(this IdempotencyPipelineResult pipelineResult, string? keyOverride = null)
    {
        ArgumentNullException.ThrowIfNull(pipelineResult);
        var effectiveKey = keyOverride ?? pipelineResult.Key?.Value ?? string.Empty;

        return pipelineResult.Outcome switch
        {
            IdempotencyPipelineOutcome.FingerprintMismatch => EricksonLopez.Result.Result.Failure(IdempotencyErrors.FingerprintMismatch(effectiveKey)),
            IdempotencyPipelineOutcome.InFlightConflict => EricksonLopez.Result.Result.Failure(IdempotencyErrors.InFlightConflict(effectiveKey)),
            _ => (EricksonLopez.Result.Result?)null
        };
    }
}
