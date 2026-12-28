# ADR-006: Deterministic SHA-256 Cryptographic Fingerprint Strategy

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

## Status
Accepted

## Date
2026-09-04

## Context
Malicious or buggy clients might reuse the same `Idempotency-Key` with different request payloads (e.g. changing the transaction amount).

## Decision
Compute a canonical, collision-free SHA-256 hash incorporating all five canonical components in strict length-prefixed order:
`LP32(OperationName) || LP32(Scope) || LP32_Nullable(TenantId) || LP32_Nullable(AuthenticatedSubject) || LE32(PayloadLength) || PayloadBytes`,
where each string is UTF-8 encoded and preceded by its 4-byte little-endian byte length (`-1` for `null`, `0` for `""`), eliminating delimiter-injection ambiguity.
The hash is returned as a 64-character **uppercase hexadecimal** string via `Convert.ToHexString()`.
Any mismatch on subsequent requests with the same key is rejected with `HTTP 409 Conflict`.

## Consequences
- **Positive**: Complete prevention of payload tampering, delimiter-shifting collisions, and `null`-versus-empty identity confusion.
- **Positive**: Minimal heap allocations — `stackalloc` + `IncrementalHash` (with `ArrayPool<byte>` fallback for long strings) keeps steady-state payload hashing down to the single 64-char result string allocation.
