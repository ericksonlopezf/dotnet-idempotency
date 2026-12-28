// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Represents a cached response entry stored within the in-memory fallback cache.
/// </summary>
/// <param name="Fingerprint">The cryptographic fingerprint of the original request.</param>
/// <param name="StatusCode">The HTTP or protocol status code.</param>
/// <param name="Headers">The collection of cached response headers.</param>
/// <param name="Body">The payload body bytes.</param>
/// <param name="CreatedAtUtc">The timestamp when the entry was created.</param>
/// <param name="RetentionExpiresAtUtc">The expiration timestamp for retention.</param>
public sealed record FallbackCacheEntry(
    string Fingerprint,
    int StatusCode,
    IReadOnlyDictionary<string, string[]> Headers,
    ReadOnlyMemory<byte> Body,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset RetentionExpiresAtUtc);
