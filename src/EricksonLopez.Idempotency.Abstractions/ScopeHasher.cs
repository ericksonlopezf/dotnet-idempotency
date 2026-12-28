// Copyright © Erickson Lopez. MIT License.
using System;
using System.Security.Cryptography;
using System.Text;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Provides deterministic hashing and normalization utilities for idempotency scopes.
/// </summary>
public static class ScopeHasher
{
    /// <summary>
    /// Specifies the maximum allowed character length for an idempotency scope (64 characters).
    /// </summary>
    public const int MaxScopeLength = 64;

    /// <summary>
    /// Normalizes a scope string, deterministically hashing it with SHA-256 into a lowercase 64-character
    /// hexadecimal representation if its length exceeds <see cref="MaxScopeLength"/>.
    /// </summary>
    /// <param name="rawScope">The raw scope string to normalize.</param>
    /// <returns>
    /// The original <paramref name="rawScope"/> if its length is less than or equal to 64;
    /// otherwise, a deterministic 64-character lowercase hexadecimal SHA-256 hash.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="rawScope"/> is <see langword="null"/>, empty, or whitespace.</exception>
    public static string Normalize(string rawScope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawScope);

        if (rawScope.Length <= MaxScopeLength)
        {
            return rawScope;
        }

        Span<byte> hashBytes = stackalloc byte[32];
        var byteCount = Encoding.UTF8.GetByteCount(rawScope);
        if (byteCount <= 512)
        {
            Span<byte> utf8Bytes = stackalloc byte[byteCount];
            Encoding.UTF8.GetBytes(rawScope, utf8Bytes);
            SHA256.HashData(utf8Bytes, hashBytes);
        }
        else
        {
            var utf8Bytes = Encoding.UTF8.GetBytes(rawScope);
            SHA256.HashData(utf8Bytes, hashBytes);
        }

        return Convert.ToHexStringLower(hashBytes);
    }
}
