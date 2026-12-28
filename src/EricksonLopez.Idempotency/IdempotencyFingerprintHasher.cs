// Copyright © Erickson Lopez. MIT License.
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Provides high-performance, deterministic SHA-256 cryptographic fingerprint generation for idempotent operations.
/// </summary>
public sealed class IdempotencyFingerprintHasher : IIdempotencyFingerprintGenerator
{
    private const int StackAllocThresholdBytes = 1024;

    /// <summary>
    /// Computes a deterministic hexadecimal SHA-256 fingerprint from the canonical components of an operation.
    /// </summary>
    /// <param name="operationName">The logical operation or endpoint route name.</param>
    /// <param name="scope">The functional partition scope.</param>
    /// <param name="tenantId">The string tenant identifier.</param>
    /// <param name="authenticatedSubject">The authenticated subject or user identifier if present; otherwise, <see langword="null"/>.</param>
    /// <param name="payloadBytes">The raw payload byte content to hash.</param>
    /// <returns>An uppercase hexadecimal SHA-256 hash string uniquely identifying the combination of all provided inputs.</returns>
    public static string Compute(
        string operationName,
        string scope,
        string tenantId,
        string? authenticatedSubject,
        ReadOnlySpan<byte> payloadBytes)
    {
        var opByteCount = operationName is null ? 0 : Encoding.UTF8.GetByteCount(operationName);
        var scopeByteCount = scope is null ? 0 : Encoding.UTF8.GetByteCount(scope);
        var tenantByteCount = tenantId is null ? 0 : Encoding.UTF8.GetByteCount(tenantId);
        var subjectByteCount = authenticatedSubject is null ? 0 : Encoding.UTF8.GetByteCount(authenticatedSubject);

        var totalBytes = checked(
            (5 * sizeof(int)) +
            opByteCount +
            scopeByteCount +
            tenantByteCount +
            subjectByteCount +
            payloadBytes.Length);

        Span<byte> hashOutput = stackalloc byte[SHA256.HashSizeInBytes];

        if (totalBytes <= StackAllocThresholdBytes)
        {
            Span<byte> buffer = stackalloc byte[totalBytes];
            WriteCanonicalFrame(
                buffer,
                operationName,
                opByteCount,
                scope,
                scopeByteCount,
                tenantId,
                tenantByteCount,
                authenticatedSubject,
                subjectByteCount,
                payloadBytes);

            SHA256.HashData(buffer, hashOutput);
            return Convert.ToHexString(hashOutput);
        }

        var rented = ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            var span = rented.AsSpan(0, totalBytes);
            WriteCanonicalFrame(
                span,
                operationName,
                opByteCount,
                scope,
                scopeByteCount,
                tenantId,
                tenantByteCount,
                authenticatedSubject,
                subjectByteCount,
                payloadBytes);

            SHA256.HashData(span, hashOutput);
            return Convert.ToHexString(hashOutput);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <inheritdoc />
    public string GenerateFingerprint(
        string operationName,
        string scope,
        string tenantId,
        string? authenticatedSubject,
        ReadOnlySpan<byte> payloadBytes) =>
        Compute(operationName, scope, tenantId, authenticatedSubject, payloadBytes);

    private static void WriteCanonicalFrame(
        Span<byte> destination,
        string? operationName,
        int opByteCount,
        string? scope,
        int scopeByteCount,
        string? tenantId,
        int tenantByteCount,
        string? authenticatedSubject,
        int subjectByteCount,
        ReadOnlySpan<byte> payloadBytes)
    {
        var offset = 0;
        offset += WriteLengthPrefixedString(destination[offset..], operationName, opByteCount);
        offset += WriteLengthPrefixedString(destination[offset..], scope, scopeByteCount);
        offset += WriteLengthPrefixedString(destination[offset..], tenantId, tenantByteCount);
        offset += WriteLengthPrefixedString(destination[offset..], authenticatedSubject, subjectByteCount);

        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset, sizeof(int)), payloadBytes.Length);
        offset += sizeof(int);

        if (!payloadBytes.IsEmpty)
        {
            payloadBytes.CopyTo(destination[offset..]);
        }
    }

    private static int WriteLengthPrefixedString(Span<byte> destination, string? value, int byteCount)
    {
        if (value is null)
        {
            BinaryPrimitives.WriteInt32LittleEndian(destination[..sizeof(int)], -1);
            return sizeof(int);
        }

        BinaryPrimitives.WriteInt32LittleEndian(destination[..sizeof(int)], byteCount);
        if (byteCount > 0)
        {
            Encoding.UTF8.GetBytes(value.AsSpan(), destination.Slice(sizeof(int), byteCount));
        }

        return sizeof(int) + byteCount;
    }
}
