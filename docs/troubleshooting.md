# Troubleshooting Guide: EricksonLopez.Idempotency

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

---

## 1. Diagnostic Decision Matrix

| Symptom / HTTP Status | Exception / Claim Status | Root Cause | Resolution |
|---|---|---|---|
| **HTTP 400 Bad Request** | `ArgumentException` / `ArgumentOutOfRangeException` | Missing required `Idempotency-Key` header (`RequireIdempotencyKey = true`) or invalid key format (> 128 chars or non-printable ASCII). | Supply a valid printable ASCII key (1–128 characters, e.g., UUIDv4/UUIDv7) in the configured `HeaderName` (`Idempotency-Key`). |
| **HTTP 409 Conflict** (`Retry-After` present) | `IdempotencyConflictException` (`ClaimResultStatus.InFlightConflict`) | An identical request with the same `(TenantId, Scope, Key)` is currently in flight and its lease (`DefaultLeaseDuration`) has not expired. | Honor the `Retry-After` header (`StoreResilience.DefaultInFlightRetryAfterSeconds`) and retry with exponential backoff + jitter. |
| **HTTP 409 Conflict** (Fingerprint Mismatch) | `IdempotencyFingerprintMismatchException` (`ClaimResultStatus.FingerprintMismatch`) | The client reused an existing `IdempotencyKey` within the same `(TenantId, Scope)` with a mutated HTTP method, route, authenticated subject, or request payload. | Generate a distinct `IdempotencyKey` per distinct logical mutation. Never reuse keys across different payloads. |
| **HTTP 500 / Operation Aborted** | `IdempotencyLeaseExpiredException` | The business handler took longer to execute than `DefaultLeaseDuration`, allowing another worker to steal the stale lease and increment `ConcurrencyVersion`. | Increase `IdempotencyOptions.DefaultLeaseDuration` (or `[Idempotent(LeaseDurationSeconds = ...)]`) to exceed your p99 handler execution time, or optimize the slow downstream dependency. |
| **HTTP 503 Service Unavailable** | `StoreFailureMode.FailClosedGraceful` | The underlying `IIdempotencyStore` (PostgreSQL, SQL Server, Redis, etc.) is unreachable and `StoreResilience.Mode` is set to `FailClosedGraceful`. | Restore database/Redis connectivity, verify connection strings and `CommandTimeout`, or configure `StoreFailureMode.FailOpenWithAudit` strictly on non-financial endpoints. |
| **HTTP 401 Unauthorized / Tenant Rejection** | Unresolved `TenantId` (`Guid.Empty`) | `IdempotencyOptions.AllowEmptyTenant` is `false` (default) and no tenant could be extracted from `HttpContext` or `TenantIdExtractor`. | Configure `options.UseTenantIdExtractor(...)` (or `options.TenantIdExtractor`), ensure authentication middleware runs before `app.UseIdempotency()`, or set `AllowEmptyTenant = true` for single-tenant apps. |

---

## 2. Common Operational Issues & Solutions

### 2.1. Frequent `IdempotencyConflictException` (In-Flight 409 Conflicts)

**Problem**: Clients receive HTTP 409 Conflict with `ClaimResultStatus.InFlightConflict` when retrying requests.

**Root Cause**:
- Client retry timeout is shorter than the server's execution latency, causing the client to fire a retry while the original request is still executing.
- A worker crashed mid-execution and the lease (`DefaultLeaseDuration`, default 30s) has not yet expired.

**Resolution**:
1. Ensure client timeouts are greater than the endpoint's p99 latency.
2. Tune `DefaultLeaseDuration` on `IdempotencyOptions` or `LeaseDurationSeconds` on `[Idempotent]` so that crashed leases recover promptly without being shorter than legitimate execution times.
3. Configure `StoreResilience.DefaultInFlightRetryAfterSeconds` to guide clients on when to retry.

```csharp
services.AddAspNetCoreIdempotency(options =>
{
    options.DefaultLeaseDuration = TimeSpan.FromSeconds(15);
    options.DefaultRetentionDuration = TimeSpan.FromDays(7);
    options.StoreResilience.DefaultInFlightRetryAfterSeconds = 2;
});
```

---

### 2.2. `IdempotencyFingerprintMismatchException` on Legitimate Retries

**Problem**: Retried requests with the same `Idempotency-Key` fail with `IdempotencyFingerprintMismatchException`.

**Root Cause**:
- The client includes dynamic fields in the JSON request body on every retry (e.g., `clientTimestamp`, `nonce`, or `attemptNumber`). Because `IdempotencyFingerprintHasher` computes a canonical SHA-256 hash over `(operationName, scope, tenantId, authenticatedSubject, payloadBytes)`, any byte change in the request body changes the fingerprint.
- The request body exceeds `IdempotencyOptions.MaxRequestBodySizeBytes` (default 1 MiB) and a proxy/middleware modifies the stream before idempotency inspection.

**Resolution**:
1. Keep retry payloads byte-for-byte identical across retry attempts; move per-attempt telemetry to HTTP headers (such as `traceparent` or `X-Retry-Count`) which are not part of the body hash.
2. If you require custom canonicalization (e.g., ignoring specific volatile fields), register a custom `IIdempotencyFingerprintGenerator`:

```csharp
public sealed class CustomFingerprintGenerator : IIdempotencyFingerprintGenerator
{
    public string GenerateFingerprint(
        string operationName,
        string scope,
        string tenantId,
        string? authenticatedSubject,
        ReadOnlySpan<byte> payloadBytes)
    {
        return IdempotencyFingerprintHasher.Compute(
            operationName, scope, tenantId, authenticatedSubject, payloadBytes);
    }
}
```

---

### 2.3. `IdempotencyLeaseExpiredException` During Long-Running Handlers

**Problem**: `IdempotencyEngine.ExecutePipelineAsync` or `ExecuteAsync` throws `IdempotencyLeaseExpiredException` when calling `MarkCompletedAsync`.

**Root Cause**:
- Worker A acquired the lease with `OwnerToken` $T_1$ and `ConcurrencyVersion` $V_1$.
- Worker A's execution exceeded `LeaseDuration`.
- Worker B arrived after lease expiration, stole the stale lease (`ClaimResultStatus.AcquiredStale`), and bumped the database record to `OwnerToken` $T_2$ and `ConcurrencyVersion` $V_2 = V_1 + 1$.
- When Worker A finally finished, `MarkCompletedAsync` checked the fencing token `(OwnerToken = T_1, ConcurrencyVersion = V_1)`, rejected the write (`completed == false`), rolled back any active `ITransactionContext`, and threw `IdempotencyLeaseExpiredException`.

**Resolution**:
1. Always pass `ITransactionalIdempotencyStore` with an active database transaction (`IdempotencyContext.WithTransaction(...)` or `ExecutionResponse` transaction properties) so that a lost lease rolls back domain state changes automatically.
2. Increase `LeaseDuration` for legitimate long-running commands.

---

### 2.4. Response Headers Missing on Cached Replays

**Problem**: Custom response headers returned on the original execution are missing when the response is replayed (`X-Idempotency-Replayed: true`).

**Root Cause**:
- The header is in `IdempotencyOptions.ForbiddenResponseHeaders` (e.g., `Set-Cookie`, `Authorization`, `X-Api-Key`, `traceparent`, `Date`, `Transfer-Encoding`) or `IdempotencyOptions.ResponseHeadersBlocklist`.
- `IdempotencyOptions.ResponseHeadersAllowlist` is non-empty and does not include the custom header name.

**Resolution**:
Verify header cacheability using `options.IsHeaderCacheable("X-Custom-Correlation")` and, if using an allowlist, add your safe application headers to `options.ResponseHeadersAllowlist`:

```csharp
services.AddIdempotencyCore(options =>
{
    options.ResponseHeadersAllowlist.Add("Content-Type");
    options.ResponseHeadersAllowlist.Add("X-Order-Reference");
});
```

---

### 2.5. Startup Validation Failure (`OptionsValidationException`)

**Problem**: Application fails at startup when validating `IdempotencyOptions` via `IdempotencyOptionsValidator`.

**Root Cause**:
- `DefaultLeaseDuration <= TimeSpan.Zero`
- `DefaultRetentionDuration < DefaultLeaseDuration`
- `HeaderName` is null/whitespace
- `MaxRequestBodySizeBytes <= 0` or `MaxResponseBodySizeBytes <= 0`
- `ResponseHeadersAllowlist` contains a header from `IdempotencyOptions.ForbiddenResponseHeaders`
- `CommandTimeout <= TimeSpan.Zero`

**Resolution**:
Inspect the validation failure messages returned by `IdempotencyOptionsValidator.Validate` and ensure all duration and size invariants hold.

---

### 2.6. Database Table Growth / Unbounded Storage Consumption

**Problem**: The `idempotency_records` table grows indefinitely in PostgreSQL, SQL Server, MySQL, MariaDB, Oracle, or SQLite.

**Root Cause**:
- `AddIdempotencyCleanupService` was not registered in the dependency injection container, so `IIdempotencyStore.CleanupExpiredRecordsAsync` is never invoked.

**Resolution**:
Register the hosted cleanup background service in at least one worker or API host instance:

```csharp
services.AddIdempotencyCleanupService(cleanup =>
{
    cleanup.Interval = TimeSpan.FromHours(1);
    cleanup.BatchSize = 500;
});
```

---

## 3. Observability & Telemetry Debugging

Enable OpenTelemetry tracing and metrics for `IdempotencyDiagnostics.ServiceName` (`"EricksonLopez.Idempotency"`) to diagnose production behavior:

- **High `idempotency.conflicts` counter**: Clients are retrying aggressively or concurrently firing duplicate requests before completion.
- **High `idempotency.fingerprint_mismatch` counter**: A client bug is mutating request payloads while reusing the same `Idempotency-Key`, or a replay tampering attempt is occurring.
- **High `idempotency.store_outage` counter**: The persistence store is experiencing timeouts or connectivity failures.
- **High `idempotency.storage_latency` histogram**: Database indexes on `(tenant_id, scope, idempotency_key)` or `(expires_at)` may be missing or fragmented.
