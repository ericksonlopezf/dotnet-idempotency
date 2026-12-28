// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Validates domain invariants and security guardrails on <see cref="IdempotencyOptions"/> at startup.
/// </summary>
public sealed class IdempotencyOptionsValidator : IValidateOptions<IdempotencyOptions>
{
    /// <summary>
    /// Validates the specified <see cref="IdempotencyOptions"/> instance against duration, HTTP header token,
    /// payload size, allowlist header, and store resilience invariants.
    /// </summary>
    /// <param name="name">The name of the options instance being validated.</param>
    /// <param name="options">The <see cref="IdempotencyOptions"/> instance to validate.</param>
    /// <returns>
    /// <see cref="ValidateOptionsResult.Success"/> if all invariants hold; otherwise, a failed
    /// <see cref="ValidateOptionsResult"/> containing all detected configuration errors.
    /// </returns>
    public ValidateOptionsResult Validate(string? name, IdempotencyOptions options)
    {
        if (options is null)
        {
            return ValidateOptionsResult.Fail("IdempotencyOptions instance cannot be null.");
        }

        var failures = new List<string>();

        if (options.DefaultLeaseDuration <= TimeSpan.Zero)
        {
            failures.Add($"DefaultLeaseDuration must be strictly positive (greater than TimeSpan.Zero). Value: {options.DefaultLeaseDuration}.");
        }

        if (options.DefaultRetentionDuration <= TimeSpan.Zero)
        {
            failures.Add($"DefaultRetentionDuration must be strictly positive (greater than TimeSpan.Zero). Value: {options.DefaultRetentionDuration}.");
        }

        if (options.DefaultRetentionDuration < options.DefaultLeaseDuration)
        {
            failures.Add($"DefaultRetentionDuration ({options.DefaultRetentionDuration}) must be greater than or equal to DefaultLeaseDuration ({options.DefaultLeaseDuration}).");
        }

        if (string.IsNullOrWhiteSpace(options.HeaderName))
        {
            failures.Add("HeaderName cannot be null, empty, or whitespace.");
        }
        else if (!IsValidHttpHeaderToken(options.HeaderName))
        {
            failures.Add($"HeaderName '{options.HeaderName}' is not a valid RFC 9110 HTTP field-name token.");
        }

        if (options.MaxRequestBodySizeBytes <= 0)
        {
            failures.Add($"MaxRequestBodySizeBytes must be greater than zero. Value: {options.MaxRequestBodySizeBytes}.");
        }

        if (options.MaxResponseBodySizeBytes <= 0)
        {
            failures.Add($"MaxResponseBodySizeBytes must be greater than zero. Value: {options.MaxResponseBodySizeBytes}.");
        }

        if (options.ResponseHeadersAllowlist != null && options.ResponseHeadersAllowlist.Count > 0)
        {
            foreach (var allowed in options.ResponseHeadersAllowlist)
            {
                if (!string.IsNullOrEmpty(allowed) && allowed[0] == ':')
                {
                    failures.Add($"ResponseHeadersAllowlist cannot contain HTTP/2 or HTTP/3 pseudo-header '{allowed}'.");
                }
                else if (IdempotencyOptions.IsForbiddenHeader(allowed))
                {
                    failures.Add($"ResponseHeadersAllowlist cannot contain forbidden sensitive or transport header '{allowed}'.");
                }
            }
        }

        if (options.CommandTimeout <= TimeSpan.Zero)
        {
            failures.Add($"CommandTimeout must be strictly positive (greater than TimeSpan.Zero). Value: {options.CommandTimeout}.");
        }

        if (options.StoreResilience is null)
        {
            failures.Add("StoreResilience configuration cannot be null.");
        }
        else
        {
            if (!Enum.IsDefined(options.StoreResilience.Mode))
            {
                failures.Add($"StoreResilience.Mode has an undefined value: {options.StoreResilience.Mode}.");
            }
            if (options.StoreResilience.StoreUnavailableRetryAfterSeconds <= 0)
            {
                failures.Add($"StoreResilience.StoreUnavailableRetryAfterSeconds must be greater than zero. Value: {options.StoreResilience.StoreUnavailableRetryAfterSeconds}.");
            }
            if (options.StoreResilience.DefaultInFlightRetryAfterSeconds <= 0)
            {
                failures.Add($"StoreResilience.DefaultInFlightRetryAfterSeconds must be greater than zero. Value: {options.StoreResilience.DefaultInFlightRetryAfterSeconds}.");
            }
            if (options.StoreResilience.MaxFallbackCacheEntries <= 0)
            {
                failures.Add($"StoreResilience.MaxFallbackCacheEntries must be greater than zero. Value: {options.StoreResilience.MaxFallbackCacheEntries}.");
            }
            if (options.StoreResilience.FallbackCacheRetention <= TimeSpan.Zero)
            {
                failures.Add($"StoreResilience.FallbackCacheRetention must be greater than TimeSpan.Zero. Value: {options.StoreResilience.FallbackCacheRetention}.");
            }
        }

        return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
    }

    private static bool IsValidHttpHeaderToken(string headerName)
    {
        foreach (var c in headerName)
        {
            var isTchar =
                (c is >= '0' and <= '9') ||
                (c is >= 'A' and <= 'Z') ||
                (c is >= 'a' and <= 'z') ||
                c is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';
            if (!isTchar)
            {
                return false;
            }
        }

        return true;
    }
}
