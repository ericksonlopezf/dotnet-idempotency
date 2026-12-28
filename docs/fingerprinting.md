# Request Fingerprinting & Payload Collision Protection

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

---

## 1. The Key-Reuse Attack & Payload Mismatch

An idempotency key alone is insufficient to guarantee semantic safety. Consider the dangerous scenario of **Idempotency Key Reuse with Different Payloads**:

```text
Request 1: POST /payments | Key: "KEY-999" | Body: { "amount": 100, "currency": "USD" }
Request 2: POST /payments | Key: "KEY-999" | Body: { "amount": 5000, "currency": "EUR" }
```

If the server blindly replays the response of Request 1 for Request 2:
- The caller thinks their **5000 EUR** payment succeeded.
- The merchant actually charged **100 USD**.
- Financial integrity is completely compromised.

---

## 2. Deterministic Cryptographic Fingerprints

To prevent payload collisions and malicious key tampering, `EricksonLopez.Idempotency` calculates a canonical **SHA-256 Request Fingerprint**.

```text
CanonicalFrame = LP32(OperationName) || LP32(Scope) || LP32(TenantId) || LP32(AuthenticatedSubject) || LE32(PayloadBytes.Length) || PayloadBytes
Fingerprint    = UppercaseHex(SHA-256(CanonicalFrame))
```
*(Each string field is encoded as a 4-byte little-endian UTF-8 byte length (`-1` when `null`) followed by its UTF-8 bytes, eliminating delimiter-injection collisions and `null`-vs-empty ambiguity.)*

### Implementation Details:
`IdempotencyFingerprintHasher` computes the canonical SHA-256 digest on .NET 10 using `stackalloc` for canonical frames up to `1024` bytes (`StackAllocThresholdBytes = 1024`) and `ArrayPool<byte>.Shared` for larger frames, avoiding heap buffer allocations on typical request paths (`Convert.ToHexString` allocates only the 64-char hex output string).

```csharp
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace EricksonLopez.Idempotency;

public sealed class IdempotencyFingerprintHasher : IIdempotencyFingerprintGenerator
{
    private const int StackAllocThresholdBytes = 1024;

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
            WriteCanonicalFrame(buffer, operationName, opByteCount, scope, scopeByteCount, tenantId, tenantByteCount, authenticatedSubject, subjectByteCount, payloadBytes);
            SHA256.HashData(buffer, hashOutput);
            return Convert.ToHexString(hashOutput);
        }

        var rented = ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            var span = rented.AsSpan(0, totalBytes);
            WriteCanonicalFrame(span, operationName, opByteCount, scope, scopeByteCount, tenantId, tenantByteCount, authenticatedSubject, subjectByteCount, payloadBytes);
            SHA256.HashData(span, hashOutput);
            return Convert.ToHexString(hashOutput);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public string GenerateFingerprint(
        string operationName,
        string scope,
        string tenantId,
        string? authenticatedSubject,
        ReadOnlySpan<byte> payloadBytes) =>
        Compute(operationName, scope, tenantId, authenticatedSubject, payloadBytes);
}
```

---

## 3. Fingerprint Mismatch Handling

When a claim arrives with an existing key but a conflicting fingerprint:

1. **Storage Layer**: Identifies `existing.Fingerprint != incoming.Fingerprint`.
2. **Claim Result**: Returns `ClaimResultStatus.FingerprintMismatch`.
3. **Core Engine**: Throws `IdempotencyFingerprintMismatchException`.
4. **HTTP Adapter**: Returns `409 Conflict` (RFC 9110 §15.5.10) with standardized `ProblemDetails`.
5. **Result Monad**: Maps to `Error.Validation("Idempotency.FingerprintMismatch")`.

---

## 4. Custom Fingerprint Generator (IIdempotencyFingerprintGenerator SPI)

The built-in `IdempotencyFingerprintHasher` (SHA-256 of Method + Path + TenantId + Subject + Body)
covers the vast majority of use cases. However, the `IIdempotencyFingerprintGenerator` SPI allows
you to replace it with any custom algorithm.

### When to use a custom generator

- You want to **exclude certain fields** from the fingerprint (e.g., ignore timestamps or nonces in the body).
- You need to **include additional context** not available in the standard fingerprint inputs (e.g., a `Request-Context` header).
- You require a **different hashing algorithm** (e.g., HMAC-SHA256 with a secret for server-side verification).
- You are building a **test double** that always returns a fixed fingerprint.

### Interface contract

```csharp
namespace EricksonLopez.Idempotency;

/// <summary>
/// Defines a strategy for computing deterministic cryptographic fingerprints from request components.
/// </summary>
public interface IIdempotencyFingerprintGenerator
{
    /// <summary>
    /// Computes a deterministic hexadecimal SHA-256 fingerprint from the specified operation components.
    /// </summary>
    string GenerateFingerprint(
        string operationName,
        string scope,
        string tenantId,
        string? authenticatedSubject,
        ReadOnlySpan<byte> payloadBytes);
}
```

### Example: Exclude body from fingerprint (operation + scope only)

Useful for APIs where the idempotency key alone is sufficient and payload changes are acceptable
(e.g., a GET-equivalent idempotent read operation):

```csharp
using EricksonLopez.Idempotency;
using System;
using System.Security.Cryptography;
using System.Text;

public sealed class MethodScopeFingerprintGenerator : IIdempotencyFingerprintGenerator
{
    public string GenerateFingerprint(
        string operationName,
        string scope,
        string tenantId,
        string? authenticatedSubject,
        ReadOnlySpan<byte> payloadBytes)
    {
        // Only fingerprint operation + scope + tenantId — ignore payload
        var input = $"{operationName}\n{scope}\n{tenantId}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash);
    }
}
```

Registration (replaces the built-in generator):

```csharp
services.AddIdempotencyCore();
services.AddSingleton<IIdempotencyFingerprintGenerator, MethodScopeFingerprintGenerator>();
```

> [!WARNING]
> Replacing the fingerprint generator changes the collision detection behavior globally.
> Ensure the replacement generates sufficiently unique fingerprints for your use case.
> A generator that always returns the same value will suppress all fingerprint-mismatch 409 responses.

### Example: HMAC-SHA256 with a server secret

Useful for APIs that want to detect tampering of the fingerprint itself:

```csharp
public sealed class HmacFingerprintGenerator : IIdempotencyFingerprintGenerator
{
    private readonly byte[] _secretKey;

    public HmacFingerprintGenerator(string secret)
    {
        _secretKey = Encoding.UTF8.GetBytes(secret);
    }

    public string GenerateFingerprint(
        string operationName,
        string scope,
        string tenantId,
        string? authenticatedSubject,
        ReadOnlySpan<byte> payloadBytes)
    {
        using var hmac = new HMACSHA256(_secretKey);
        var prefix = Encoding.UTF8.GetBytes($"{operationName}\n{scope}\n{tenantId}\n{authenticatedSubject ?? string.Empty}\n");
        hmac.TransformBlock(prefix, 0, prefix.Length, null, 0);
        
        var body = payloadBytes.ToArray();
        hmac.TransformFinalBlock(body, 0, body.Length);
        
        return Convert.ToHexString(hmac.Hash!);
    }
}
```

