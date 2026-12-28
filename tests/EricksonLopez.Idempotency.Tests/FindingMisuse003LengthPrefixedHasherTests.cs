// Copyright © Erickson Lopez. MIT License.
using System;
using System.Text;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using Xunit;

namespace EricksonLopez.Idempotency.Tests;

public sealed class FindingMisuse003LengthPrefixedHasherTests
{
    [Fact]
    public void Compute_TokensWithColons_CannotCollideAcrossBoundaries()
    {
        // Delimiter injection scenario:
        // Pairing A: operationName="orders:v1", scope="create"
        // Pairing B: operationName="orders", scope="v1:create"
        var hashA = IdempotencyFingerprintHasher.Compute(
            "orders:v1",
            "create",
            "tenant-1",
            "user-1",
            Encoding.UTF8.GetBytes("{\"amount\":100}"));

        var hashB = IdempotencyFingerprintHasher.Compute(
            "orders",
            "v1:create",
            "tenant-1",
            "user-1",
            Encoding.UTF8.GetBytes("{\"amount\":100}"));

        hashA.Should().NotBe(hashB, "Length-prefixed encoding guarantees distinct boundaries even when tokens contain colons");
    }

    [Fact]
    public void Compute_NullSubjectVsEmptySubject_ProducesDistinctHashes()
    {
        var hashNull = IdempotencyFingerprintHasher.Compute(
            "POST",
            "/api/payments",
            "tenant-1",
            null,
            ReadOnlySpan<byte>.Empty);

        var hashEmpty = IdempotencyFingerprintHasher.Compute(
            "POST",
            "/api/payments",
            "tenant-1",
            "",
            ReadOnlySpan<byte>.Empty);

        hashNull.Should().NotBe(hashEmpty, "Null authenticated subject (-1 prefix) is cryptographically distinct from empty string (0 prefix)");
    }

    [Fact]
    public void Compute_PrefixBoundaryDrift_ProducesDistinctHashes()
    {
        // "ab" and "cd" vs "a" and "bcd"
        var hash1 = IdempotencyFingerprintHasher.Compute("ab", "cd", "tenant-1", null, ReadOnlySpan<byte>.Empty);
        var hash2 = IdempotencyFingerprintHasher.Compute("a", "bcd", "tenant-1", null, ReadOnlySpan<byte>.Empty);

        hash1.Should().NotBe(hash2);
    }
}
