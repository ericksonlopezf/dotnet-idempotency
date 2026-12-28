# Functional Map & Invariant Specification: EricksonLopez.Idempotency

<!-- Copyright © Erickson Lopez. MIT License. -->

This document defines the invariant-driven end-to-end functional flow of `EricksonLopez.Idempotency` under **Archetype II (Mediation, Cross-Cutting State, Security, Resilience & Data)**, grounded strictly in the verified Phase 1 AST inventory ([api-inventory.md](api-inventory.md)).

---

## 1. End-to-End Archetype II Flow

```mermaid
flowchart LR
    S1["1. Application Entry and Tenant Resolution (HttpContext / IIdempotentRequest / IIdempotencyKeyProvider)"]
    S2["2. Pipeline Interception and Fingerprint Guard (IdempotencyMiddleware / IdempotentEndpointFilter / IdempotencyPipelineBehavior)"]
    S3["3. Resource Acquisition (IIdempotencyStore.TryAcquireAsync: Lease + OwnerToken + ConcurrencyVersion)"]
    S4["4. Core Execution and Storage (IdempotencyEngine / ITransactionalIdempotencyStore / MemoryFallbackCache)"]
    S5["5. Telemetry, Result Wrapping and Replay (IdempotencyDiagnostics / IdempotencyResultExtensions / SystemTextJsonIdempotencySerializer)"]
    S6["6. Deterministic Release and TTL Cleanup (MarkCompletedAsync / MarkFailedAsync / IdempotencyCleanupBackgroundService)"]

    S1 --> S2 --> S3 --> S4 --> S5 --> S6
```

---

## 2. The Five Formal Invariant Axes

### Axis A: Caller Preconditions
1. **Validated Value Objects**: Keys must satisfy `IdempotencyKey` invariants (non-whitespace, trimmed length 1–128, zero ASCII/Unicode control characters). Scopes must satisfy `IdempotencyScope` / `ScopeHasher.Normalize` bounds (1–64 characters, hashed deterministically via lowercase SHA-256 if longer).
2. **Tenant Isolation**: When `IdempotencyOptions.AllowEmptyTenant` is `false` (default), callers must resolve a non-empty `Guid` tenant identifier via `TenantIdExtractor`, `HttpContext.Items["TenantId"]`, verified `tenant_id` claim, or `IIdempotentRequest.TenantId` before lease acquisition.
3. **Configuration Bounds**: `DefaultLeaseDuration > TimeSpan.Zero`, `DefaultRetentionDuration >= DefaultLeaseDuration`, `MaxRequestBodySizeBytes > 0`, `MaxResponseBodySizeBytes > 0`, `CommandTimeout > TimeSpan.Zero`, and `PostgreSqlStorageOptions.SessionContextIsLocal == true` are enforced fail-closed at startup by `IdempotencyOptionsValidator` and `PostgreSqlStorageOptionsValidator`.
4. **Shared Transaction Preconditions**: Passing `IDbConnection` / `IDbTransaction` / `ITransactionContext` requires `IIdempotencyStore` to implement `ITransactionalIdempotencyStore` and the connection to be in `ConnectionState.Open`.

### Axis B: Atomicity & Consistency Boundary
1. **Single-Roundtrip Atomic Claim**: Primary stores perform atomic insert-or-probe (`ON CONFLICT DO NOTHING`, `UPDLOCK, HOLDLOCK`, `1062` / `ORA-00001` probe, or Redis atomic Lua) keyed by the composite partition `(TenantId, Scope, IdempotencyKey)`.
2. **Relational Enlistment**: When domain writes and idempotency completion must commit together (e.g., Outbox + Domain + Idempotency), `ITransactionalIdempotencyStore.MarkCompletedAsync` executes inside the caller's open `IDbConnection` and `IDbTransaction`. If lease fencing returns `false`, `IdempotencyEngine` rolls back `ITransactionContext` before throwing `IdempotencyLeaseExpiredException`.
3. **Autonomous Failure Marking**: When a domain delegate throws an exception, `IdempotencyEngine` rolls back any active `ITransactionContext` first and then executes `IIdempotencyStore.MarkFailedAsync` autonomously outside the rolled-back transaction so `Status = Failed` persists.
4. **Immutable `Completed` Guard**: All 8 store implementations enforce `status = 1 (Processing)` inside `MarkCompletedAsync` and `MarkFailedAsync`, preventing late error handlers or zombie workers from overwriting an already `Completed` (`status = 2`) record.

### Axis C: Failure Model (`Result` / `Error` vs Contract Guard Exceptions)
1. **Expected Pipeline & Conflict Outcomes (Non-Throwing)**:
   - `IdempotencyEngine.ExecutePipelineAsync` returns `IdempotencyPipelineResult` with `IdempotencyPipelineOutcome` (`Executed`, `Replayed`, `InFlightConflict`, `FingerprintMismatch`, `UncachedFailure`).
   - `IdempotencyResultExtensions.AsErrorResult` / `AsErrorResult<T>` maps conflict and mismatch claims/results into `EricksonLopez.Result.Result` / `Result<T>` failures via `IdempotencyErrors` (`InFlightConflict`, `FingerprintMismatch`, `LeaseLost`, `StoreUnavailable`, `InvalidKey`) without throwing.
   - HTTP adapters (`IdempotencyMiddleware`, `IdempotentEndpointFilter`) translate outcomes into RFC 9110 `IdempotencyProblemDetails` (`400`, `401`, `409` with `Retry-After`, `413`, `503` with jittered `Retry-After`).
2. **Typed Execution Exceptions (`ExecuteAsync<TResult>` & Mediator)**:
   - `IdempotencyConflictException` (`InFlightConflict`), `IdempotencyFingerprintMismatchException` (`FingerprintMismatch`), `IdempotencyLeaseExpiredException` (fencing rejection), and `IdempotencyTransientException` (retriable store outage) represent explicit domain/infrastructure boundaries.
3. **Fail-Closed Contract Guards**: Null arguments, invalid keys/scopes, invalid options (`SessionContextIsLocal = false`), non-open connections, and unregistered AOT types throw `ArgumentException`, `ArgumentOutOfRangeException`, `InvalidOperationException`, or `NotSupportedException`.

### Axis D: Temporal Semantics & Monotonic Fencing
1. **Expiring Ownership Leases**: `TryAcquireAsync` grants an exclusive lease bounded by `leaseDuration`. Active leases (`lease_expires_at_utc >= server_utc_now`) reject concurrent duplicates with `ClaimResultStatus.InFlightConflict`.
2. **Monotonic Fencing Tokens**: Every newly inserted record starts at `ConcurrencyVersion = 1` with a unique `Guid OwnerToken`. Reclaiming an expired lease (`AcquiredStale`) or retrying a `Failed` record atomically increments `ConcurrencyVersion` (`concurrency_version = concurrency_version + 1` guarded by `AND concurrency_version = @ExpectedVersion`) and rotates `OwnerToken`.
3. **Retention Window & Tamper Detection**: Within `retentionDuration`, any reuse of the same `(TenantId, Scope, IdempotencyKey)` with a differing SHA-256 fingerprint returns `ClaimResultStatus.FingerprintMismatch` across all lifecycle states (`Processing`, `Completed`, `Failed`).
4. **Server-Clock Authority**: Relational stores evaluate lease and retention expiration using database server UTC timestamps (`ServerUtcNow`), avoiding application-node clock skew.

### Axis E: Safety & Liveness Guarantees Under Concurrency & Partial Outages
1. **Concurrency Safety (At-Most-Once Side Effect)**: Under concurrent contention, at most one caller receives `AcquiredNew` or `AcquiredStale`. Split-brain zombie workers holding stale `(OwnerToken, ConcurrencyVersion)` tuples are fenced out on `MarkCompletedAsync` (`false` -> `IdempotencyLeaseExpiredException`).
2. **Liveness Recovery**: Crashed workers release ownership automatically upon lease expiration (`lease_expires_at_utc < now`) or explicit `MarkFailedAsync` (when `IIdempotencyPolicy.AllowRetryOnFailure == true`).
3. **Outage Degraded Modes (`StoreFailureMode`)**:
   - `FailClosedGraceful`: Returns `503 Service Unavailable` (or replays from `IFallbackCache` if enabled and present), protecting financial invariants against duplicate execution.
   - `FallbackCache`: Uses bounded `MemoryFallbackCache` (LOH-free min-heap eviction) for outage replay while verifying request fingerprints.
   - `FailOpenWithAudit`: Logs structured warning (`LogFailOpenDegradedExecution`), emits `idempotency.store_outage`, and executes unkeyed for availability-critical non-financial endpoints.

---

## 3. Per-Transition Contracts

| Transition Stage | Input Type | Responsible Component | Observable Mutation / Effect | Output Type |
|---|---|---|---|---|
| **1. Entry & Context Resolution** | `HttpContext` / `TRequest` / `TContext` | `IIdempotencyKeyProvider<T>`, `TenantIdExtractor`, `IdempotencyKey`, `ScopeHasher` | Validates key (1–128 chars), resolves `Guid TenantId`, normalizes `Scope` (<= 64 chars), extracts subject. | `(Guid TenantId, string Scope, IdempotencyKey Key, string? Subject)` |
| **2. Interception & Fingerprinting** | Request metadata + raw body `ReadOnlySpan<byte>` | `IdempotencyMiddleware`, `IdempotentEndpointFilter`, `IdempotencyPipelineBehavior`, `IdempotencyFingerprintHasher` | Buffers request within `MaxRequestBodySizeBytes`, computes 4-byte length-prefixed SHA-256 hex digest. | `string Fingerprint` (64-char uppercase hex) |
| **3. Resource Acquisition** | `(TenantId, Scope, Key, Fingerprint, Lease, Retention)` | `IIdempotencyStore` / `ITransactionalIdempotencyStore` | Atomically inserts `Processing` row (`Version=1`), steals stale lease (`Version+1`), returns cached replay, or signals conflict/mismatch. | `IdempotencyClaimResult` |
| **4. Core Execution & Storage** | `IdempotencyClaimResult`, `Func<IdempotencyContext, Task<ExecutionResponse>>` | `IdempotencyEngine`, `AsyncLocalIdempotencyContextAccessor`, `PostgreSqlSessionContext`, `MemoryFallbackCache` | Sets copy-on-write `AsyncLocal` `IdempotencyContext`, runs delegate, propagates transaction-local RLS GUCs, handles store outages. | `ExecutionResponse` |
| **5. Telemetry, Result & Replay** | `ExecutionResponse` / `IdempotencyPipelineResult` | `IdempotencyDiagnostics`, `SystemTextJsonIdempotencySerializer`, `IdempotencyResultExtensions`, `IdempotencyJsonContext` | Emits `ActivitySource` spans and `Meter` metrics, serializes/deserializes AOT payloads, maps `Result<T>` errors, sanitizes headers. | `IdempotencyPipelineResult` / `Result<T>` / HTTP response |
| **6. Release & TTL Cleanup** | `(OwnerToken, ConcurrencyVersion, StatusCode, Headers, Body)` / `DateTimeOffset utcNow` | `IIdempotencyStore.MarkCompletedAsync`, `MarkFailedAsync`, `ITransactionContext`, `IdempotencyCleanupBackgroundService` | Commits `Completed` (`status=2`) or `Failed` (`status=3`) with fencing verification; drains expired rows in bounded batches. | `bool` (fencing result) / `int` (purged count) |

---

## 4. Lifecycle State Machine & Failure Decision Tree

```mermaid
stateDiagram-v2
    [*] --> Processing : "TryAcquireAsync() -> AcquiredNew (Version=1)"
    Processing --> Completed : "MarkCompletedAsync(OwnerToken, Version) == true"
    Processing --> Failed : "MarkFailedAsync(OwnerToken, Version) == true"
    Processing --> Processing : "Lease expired -> AcquiredStale (Version+1)"
    Failed --> Processing : "AllowRetryOnFailure -> AcquiredStale (Version+1)"
    Completed --> Completed : "Within Retention -> CompletedReplay"
    Completed --> [*] : "CleanupExpiredRecordsAsync() after Retention"
    Failed --> [*] : "CleanupExpiredRecordsAsync() after Retention"
```

```mermaid
flowchart TD
    Start["TryAcquireAsync(tenantId, scope, key, fingerprint)"] --> CheckStore{"Store reachable?"}
    CheckStore -- "Yes" --> Outcome{"ClaimResultStatus"}
    CheckStore -- "No (Transient Error)" --> Outage{"StoreResilience.Mode"}
    Outage -- "FallbackCache / Enabled" --> FbHit{"IFallbackCache.TryGet()?"}
    FbHit -- "Match" --> Replay["Return CompletedReplay"]
    FbHit -- "Fingerprint Mismatch" --> Mismatch["409 FingerprintMismatch"]
    FbHit -- "Miss + FailClosedGraceful" --> Err503["503 Service Unavailable + Retry-After"]
    Outage -- "FailOpenWithAudit" --> ExecDegraded["Execute Degraded Unkeyed"]

    Outcome -- "AcquiredNew / AcquiredStale" --> RunHandler["Execute Delegate with IdempotencyContext"]
    Outcome -- "CompletedReplay" --> Replay
    Outcome -- "InFlightConflict" --> Conflict["409 Conflict + Retry-After"]
    Outcome -- "FingerprintMismatch" --> Mismatch

    RunHandler --> HandlerOk{"Delegate succeeded and cacheable?"}
    HandlerOk -- "Yes" --> MarkDone["MarkCompletedAsync(OwnerToken, Version)"]
    MarkDone -- "true" --> Commit["Commit ITransactionContext + Populate IFallbackCache"]
    MarkDone -- "false (Zombie)" --> Rollback["Rollback ITransactionContext + Throw IdempotencyLeaseExpiredException"]
    HandlerOk -- "No / Exception" --> MarkFail["Rollback TX + Autonomous MarkFailedAsync()"]
```
