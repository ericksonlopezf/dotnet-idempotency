# Architecture Guide: EricksonLopez.Idempotency

<!-- Copyright © Erickson Lopez. MIT License. -->

---

## 1. Architectural Philosophy

`EricksonLopez.Idempotency` is built around **Clean Architecture**, **Hexagonal Architecture (Ports & Adapters)**, and **Domain-Driven Design (DDD)**. It enforces strict separation of concerns across the EricksonLopez enterprise ecosystem:

```text
Idempotency   ≠   Concurrency   ≠   Transactions   ≠   Outbox   ≠   Resilience   ≠   Result
("Is this the       ("Did the        ("Are these       ("How do we      ("How do we      ("How is the
 same logical        underlying       operations        publish          recover from     outcome
 operation?")        state change?")  atomic?")         events safely?") failures?")      represented?")
```

---

## 2. Package & Layer Topology

```mermaid
flowchart TD
    subgraph Ports["Ports and Domain Contracts (EricksonLopez.Idempotency.Abstractions)"]
        IK["IdempotencyKey"]
        IS["IdempotencyScope / ScopeHasher"]
        ICR["IdempotencyClaimResult / ClaimResultStatus"]
        StorePort["IIdempotencyStore SPI"]
        TxStorePort["ITransactionalIdempotencyStore SPI"]
        FallbackPort["IFallbackCache SPI"]
    end

    subgraph Core["Core Engine (EricksonLopez.Idempotency)"]
        Engine["IdempotencyEngine"]
        Hasher["IdempotencyFingerprintHasher (SHA-256)"]
        Serializer["SystemTextJsonIdempotencySerializer (Native AOT)"]
        Fallback["MemoryFallbackCache"]
        Diagnostics["IdempotencyDiagnostics (ActivitySource and Meter)"]
        Engine --> StorePort
        Engine --> Hasher
        Engine --> Serializer
        Engine --> FallbackPort
        Engine --> Diagnostics
        Fallback -.-> FallbackPort
    end

    subgraph Presentation["Presentation and Pipeline Adapters"]
        AspNetCore["EricksonLopez.Idempotency.AspNetCore (Middleware and EndpointFilter)"]
        Mediator["EricksonLopez.Idempotency.Mediator (IdempotencyPipelineBehavior)"]
        Result["EricksonLopez.Idempotency.Result (IdempotencyErrors and ResultJsonTypeInfoResolver)"]
        AspNetCore --> Engine
        Mediator --> Engine
        Result --> StorePort
    end

    subgraph Persistence["Storage Adapters (Pure ADO.NET, Lua and InMemory)"]
        PG["PostgreSqlIdempotencyStore (Npgsql)"]
        SS["SqlServerIdempotencyStore (SqlClient)"]
        MY["MySqlIdempotencyStore (MySqlConnector)"]
        MA["MariaDbIdempotencyStore (MySqlConnector)"]
        ORA["OracleIdempotencyStore (ODP.NET)"]
        SQ["SqliteIdempotencyStore (Microsoft.Data.Sqlite)"]
        RD["RedisIdempotencyStore (StackExchange.Redis + Lua)"]
        MEM["InMemoryIdempotencyStore (Testing)"]

        PG -.-> TxStorePort
        SS -.-> TxStorePort
        MY -.-> TxStorePort
        MA -.-> TxStorePort
        ORA -.-> TxStorePort
        SQ -.-> TxStorePort
        RD -.-> StorePort
        MEM -.-> StorePort
    end
```

---

## 3. End-to-End Execution Pipeline

```mermaid
flowchart LR
    E1["1. Entry and Tenant Extraction"] --> E2["2. Fingerprint Hashing (IdempotencyFingerprintHasher.Compute)"]
    E2 --> E3["3. Atomic Lease Claim (TryAcquireAsync)"]
    E3 --> E4["4. Domain Execution (IdempotencyContext)"]
    E4 --> E5["5. Result and Telemetry (IdempotencyDiagnostics)"]
    E5 --> E6["6. Versioned Commit and Cleanup (MarkCompletedAsync / MarkFailedAsync)"]
```

---

## 4. Layer Separation Invariants

1. **Abstractions Layer (`EricksonLopez.Idempotency.Abstractions`)**:
   - Zero dependencies on ASP.NET Core, database drivers, Dapper, Redis, or external frameworks.
   - Contains pure contracts (`IIdempotencyStore`, `ITransactionalIdempotencyStore`, `ITransactionContext`, `IFallbackCache`, `IIdempotencyFingerprintGenerator`, `IIdempotencyKeyProvider<TContext>`, `IIdempotencyPolicy`, `IIdempotencySerializer`, `IIdempotencyContextAccessor`), immutable value objects (`IdempotencyKey`, `IdempotencyScope`), configuration options (`IdempotencyOptions`, `StoreResilienceOptions`), Native AOT context (`IdempotencyJsonContext`), and domain exceptions.

2. **Core Engine (`EricksonLopez.Idempotency`)**:
   - Contains the execution state machine (`IdempotencyEngine`), canonical length-prefixed SHA-256 fingerprint hasher (`IdempotencyFingerprintHasher`), bounded LOH-free `MemoryFallbackCache`, startup options validator (`IdempotencyOptionsValidator`), hosted cleanup worker (`AddIdempotencyCleanupService`), and OpenTelemetry diagnostics (`IdempotencyDiagnostics`).
   - Decoupled from persistence engines and presentation frameworks.

3. **Adapters & Providers Layer**:
   - `EricksonLopez.Idempotency.PostgreSql`: PostgreSQL persistence utilizing Pure ADO.NET (`NpgsqlDataSource`), `ON CONFLICT DO NOTHING`, transaction-local RLS GUC context (`PostgreSqlSessionContext` / `PostgreSqlStorageOptions`), lease fencing, and `ITransactionalIdempotencyStore` support.
   - `EricksonLopez.Idempotency.SqlServer`: SQL Server persistence using Pure ADO.NET with `XACT_ABORT`-safe `UPDLOCK, HOLDLOCK`, `Latin1_General_100_BIN2` binary collation, and `ITransactionalIdempotencyStore` support.
   - `EricksonLopez.Idempotency.MySql`: MySQL persistence using Pure ADO.NET with `MySqlDataSource`, `1062` duplicate-key probe, and `ITransactionalIdempotencyStore` support.
   - `EricksonLopez.Idempotency.MariaDb`: MariaDB persistence using Pure ADO.NET with native `UUID`, `1062` probe, and `ITransactionalIdempotencyStore` support.
   - `EricksonLopez.Idempotency.Oracle`: Oracle Database persistence using Pure ADO.NET (`ORA-00001` probe + `CLOB`/`BLOB` binding) and `ITransactionalIdempotencyStore` support (`IsAotCompatible=false`).
   - `EricksonLopez.Idempotency.Sqlite`: SQLite embedded storage adapter using Pure ADO.NET (plain `INSERT INTO` + unique-violation catch `1555`/`2067`/`19`, CAS `UPDATE`, WAL pragma script) and `ITransactionalIdempotencyStore` support.
   - `EricksonLopez.Idempotency.Redis`: High-throughput Redis storage provider with atomic Lua scripts and AOT `RedisIdempotencyJsonContext`.
   - `EricksonLopez.Idempotency.Testing`: Thread-safe in-memory double (`InMemoryIdempotencyStore`) for deterministic unit and integration tests.
   - `EricksonLopez.Idempotency.AspNetCore`: HTTP pipeline filters (`.WithIdempotency()`), middleware (`UseIdempotency()`), and `[Idempotent]` attribute for ASP.NET Core.
   - `EricksonLopez.Idempotency.Mediator`: Command pipeline interceptor (`IdempotencyPipelineBehavior<TRequest, TResponse>`) enforcing idempotency before handler execution.
   - `EricksonLopez.Idempotency.Result`: Functional mapping (`IdempotencyErrors`, `IdempotencyResultExtensions`) and reflection-free AOT `ResultJsonTypeInfoResolver`.

---

## 5. End-to-End Execution Sequence

```mermaid
sequenceDiagram
    autonumber
    actor Client
    participant Adapter as "AspNetCore / Mediator"
    participant Engine as "IdempotencyEngine"
    participant Store as "IIdempotencyStore"
    participant Domain as "Business Handler / DB"

    Client->>Adapter: "Request (Key, Scope, TenantId, Payload)"
    Adapter->>Engine: "ExecutePipelineAsync(tenantId, scope, key, fingerprint)"
    Engine->>Store: "TryAcquireAsync(tenantId, scope, key, fingerprint, lease, retention)"

    alt "Case 1: Fingerprint Mismatch"
        Store-->>Engine: "Status = FingerprintMismatch"
        Engine-->>Adapter: "IdempotencyPipelineOutcome.FingerprintMismatch"
        Adapter-->>Client: "409 Conflict (RFC 9110 ProblemDetails)"
    else "Case 2: In-Flight Active Lease"
        Store-->>Engine: "Status = InFlightConflict"
        Engine-->>Adapter: "IdempotencyPipelineOutcome.InFlightConflict"
        Adapter-->>Client: "409 Conflict (Retry-After)"
    else "Case 3: Completed Replay"
        Store-->>Engine: "Status = CompletedReplay (CachedResponse)"
        Engine-->>Adapter: "IdempotencyPipelineOutcome.Replayed"
        Adapter-->>Client: "200 OK (X-Idempotency-Replayed: true)"
    else "Case 4: AcquiredNew or AcquiredStale"
        Store-->>Engine: "Acquired (OwnerToken, ConcurrencyVersion)"
        Engine->>Domain: "Invoke executionDelegate(IdempotencyContext)"
        alt "Domain Operation Succeeded"
            Domain-->>Engine: "ExecutionResponse"
            Engine->>Store: "MarkCompletedAsync(OwnerToken, ConcurrencyVersion)"
            Engine-->>Adapter: "IdempotencyPipelineOutcome.Executed"
            Adapter-->>Client: "200 OK / 201 Created"
        else "Domain Operation Failed"
            Domain-->>Engine: "Exception / Non-cacheable status"
            Engine->>Store: "MarkFailedAsync(OwnerToken, ConcurrencyVersion)"
            Engine-->>Adapter: "Propagate Failure / UncachedFailure"
            Adapter-->>Client: "Error Response (Retry Eligible)"
        end
    end
```

---

## 6. Lifecycle State Machine & Structural Contracts

```mermaid
stateDiagram-v2
    [*] --> Processing : "TryAcquireAsync() -> AcquiredNew (Version = 1)"
    Processing --> Completed : "MarkCompletedAsync(OwnerToken, Version) == true"
    Processing --> Failed : "MarkFailedAsync(OwnerToken, Version) == true"
    Processing --> Processing : "Lease Expired -> AcquiredStale (Version + 1)"
    Failed --> Processing : "AllowRetryOnFailure -> AcquiredStale (Version + 1)"
    Completed --> Completed : "Within Retention -> CompletedReplay"
    Completed --> [*] : "CleanupExpiredRecordsAsync()"
    Failed --> [*] : "CleanupExpiredRecordsAsync()"
```

```mermaid
classDiagram
    class IIdempotencyStore {
        +TryAcquireAsync() Task~IdempotencyClaimResult~
        +MarkCompletedAsync() Task~bool~
        +MarkFailedAsync() Task~bool~
        +CleanupExpiredRecordsAsync() Task~int~
    }
    class ITransactionalIdempotencyStore {
        +TryAcquireAsync(connection, transaction) Task~IdempotencyClaimResult~
        +MarkCompletedAsync(connection, transaction) Task~bool~
        +MarkFailedAsync(connection, transaction) Task~bool~
    }
    class IdempotencyEngine {
        +ExecutePipelineAsync() Task~IdempotencyPipelineResult~
        +ExecuteAsync~TResult~() Task~TResult~
        +BuildCompositeCacheKey() string
    }
    class IFallbackCache {
        +TryGet() bool
        +Set() void
        +TryAcquire() bool
        +Release() void
        +Remove() void
        +Clear() void
    }
    class IIdempotencyPolicy {
        +LeaseDuration TimeSpan
        +RetentionDuration TimeSpan
        +AllowRetryOnFailure bool
        +IsCacheableStatusCode(int) bool
    }

    ITransactionalIdempotencyStore --|> IIdempotencyStore
    IdempotencyEngine --> IIdempotencyStore
    IdempotencyEngine --> IIdempotencyPolicy
    IdempotencyEngine --> IFallbackCache
```

---

## 7. Failure & Outage Decision Tree

```mermaid
flowchart TD
    Req["Incoming Request"] --> KeyCheck{"Valid IdempotencyKey?"}
    KeyCheck -- "No (Required)" --> R400["400 Bad Request (ProblemDetails)"]
    KeyCheck -- "Empty (Optional)" --> Bypass["Execute Unkeyed Pass-Through"]
    KeyCheck -- "Yes" --> Acquire["IIdempotencyStore.TryAcquireAsync()"]

    Acquire -- "Store Transient Fault" --> Resilience{"StoreResilience.Mode"}
    Resilience -- "FallbackCache / Enabled" --> FbLookup{"IFallbackCache.TryGet()"}
    FbLookup -- "Hit" --> Replay["Replay Cached Response"]
    FbLookup -- "Miss" --> R503["503 Service Unavailable + Retry-After"]
    Resilience -- "FailClosedGraceful" --> R503
    Resilience -- "FailOpenWithAudit" --> Bypass

    Acquire -- "FingerprintMismatch" --> R409M["409 Conflict (Fingerprint Mismatch)"]
    Acquire -- "InFlightConflict" --> R409C["409 Conflict (Retry-After)"]
    Acquire -- "CompletedReplay" --> Replay
    Acquire -- "AcquiredNew / AcquiredStale" --> Exec["Execute Handler"]
```

---

## 8. Ecosystem Compatibility Matrix

| Component / Concern | Coupling Mode | Interaction with Idempotency |
|---|---|---|
| `EricksonLopez.Result` (`4.0.0`) | Direct NuGet dependency (only in `.Result`) | Maps conflicts/mismatches to `Result<T>` and provides reflection-free `ResultJsonTypeInfoResolver`. |
| `EricksonLopez.Mediator` (`3.0.0`) | Direct NuGet dependency (only in `.Mediator`) | `IdempotencyPipelineBehavior` wraps commands implementing `IIdempotentRequest`. |
| Relational Transactions (`IDbTransaction`) | BCL / `Abstractions` SPI (`ITransactionalIdempotencyStore`, `ITransactionContext`) | Ensures domain state, outbox events, and idempotency completion commit atomically without external package coupling. |
| Transactional Outbox Pattern | Shared `IDbConnection` + `IDbTransaction` SPI | Prevents duplicate outbox messages when a duplicate request is replayed. |
| Domain Optimistic Concurrency | Orthogonal domain concern (ETag / rowversion) | Protects domain aggregates modified by distinct idempotency keys while `concurrency_version` fences the same key. |
| Transport Resilience (Polly / `Microsoft.Extensions.Resilience`) | Outer caller retries + `StoreResilienceOptions` SPI | Retries transient `503` and `409` (with `Retry-After`) safely without producing duplicate side effects. |

---

## 9. Architecture Decision Records

All significant design decisions, tradeoffs, and systematic rejections are documented in the `docs/adr/` directory.

See the [ADR Index](adr/adr-index.md) for a navigable overview of all 18 ADRs.

---

## 10. Distributed Consistency, Lease & Invariant Guarantees

`EricksonLopez.Idempotency` explicitly separates **at-least-once network/HTTP/broker delivery** from **effectively-once execution inside the transactional store boundary**:

- **Network & Client Transport (At-Least-Once)**: HTTP clients, load balancers, and message brokers may retry or redeliver identical requests after TCP drops or timeouts. Idempotency does not eliminate duplicate transport deliveries; it absorbs them deterministically via `CompletedReplay` or `InFlightConflict`.
- **Transactional Store Boundary (Effectively-Once Within Retention)**: When a relational provider implements `ITransactionalIdempotencyStore` over the caller's active `IDbConnection` and `IDbTransaction`, domain mutations, outbox enqueues, and `MarkCompletedAsync` commit or roll back atomically inside a single ACID transaction.

### Formal Invariant Contract `(a)–(e)`

1. **(a) Preconditions**:
   - Callers supply a validated `IdempotencyKey` (`1..128` characters), `IdempotencyScope` (`1..64` characters), and resolved `TenantId` (`AllowEmptyTenant = false` default in ASP.NET Core; unresolved tenants are rejected fail-closed with `401 Unauthorized`).
   - Request bodies must fit within `MaxRequestBodySizeBytes` (`1 MB` default) so `IdempotencyFingerprintHasher` computes a canonical length-prefixed SHA-256 digest.
   - To achieve atomic domain + idempotency commits, callers must pass the same open `IDbConnection` and `IDbTransaction` to `ITransactionalIdempotencyStore.MarkCompletedAsync`.
2. **(b) Consistency Boundary**:
   - **Relational Stores (PostgreSQL, SQL Server, MySQL, MariaDB, Oracle, SQLite)**: Single-statement atomic claim (`TryAcquireAsync`) + single-database ACID transaction (`ITransactionalIdempotencyStore`).
   - **Redis (`RedisIdempotencyStore`)**: Atomic Lua scripts provide single-key claim and `OwnerToken` check-and-set within Redis, but cannot participate in a relational `IDbTransaction` (`ADR-013`).
   - **Unkeyed / Post-Retention Calls**: Calling `ExecutePipelineAsync` with `IdempotencyKey.Empty` bypasses deduplication; keys re-submitted after `retention_expires_at` cleanup execute as fresh operations.
3. **(c) Failure Model (`Result` vs Fatal)**:
   - Expected operational conflicts (`InFlightConflict`, `FingerprintMismatch`, `LeaseExpired`, `StoreUnavailable`) are modeled explicitly in `IdempotencyClaimResult` / `IdempotencyPipelineOutcome`, projected to `Result<T>` / `Error` by `EricksonLopez.Idempotency.Result` (`IdempotencyErrors`), and mapped at the HTTP boundary to RFC 9110 `409 Conflict`, `400 Bad Request`, or `503 Service Unavailable` (`StoreFailureMode.FailClosedGraceful` default).
   - Guard/configuration violations (`ArgumentNullException`, `ArgumentException`, `IdempotencyConfigurationException`, `ObjectDisposedException`) throw immediately and are never swallowed or cached.
4. **(d) Lease, TTL & Fencing Semantics**:
   - Leases are fixed-duration (`DefaultLeaseDuration = 30s`, no background heartbeat renewal per `ADR-004`), preventing hidden timer threads and unbounded lease pinning.
   - Every acquisition issues a unique `OwnerToken` (`Guid`) and increments a monotonic `ConcurrencyVersion` fencing token (`1`, `2`, ...). All relational `MarkCompletedAsync` / `MarkFailedAsync` updates enforce `WHERE owner_token = @OwnerToken AND concurrency_version = @ConcurrencyVersion` (`0` rows affected returns `false` and rolls back the zombie worker). `RedisIdempotencyStore` enforces both `owner` (`OwnerToken`) and Lua hash `ver` (`ConcurrencyVersion`) in `CompleteScript`/`FailScript` while the key remains live in Redis, bounded by key TTL and async primary-replica failover (no shared ACID `ITransactionalIdempotencyStore`).
   - Retention TTL (`DefaultRetentionDuration`) governs replay validity and periodic batch deletion via `IdempotencyCleanupBackgroundService`.
5. **(e) Safety & Liveness Guarantees**:
   - **Safety**: Under transactional store participation and bounded clock skew (`< LeaseDuration`), at most one worker commits domain state and `Completed` response for a given `(TenantId, Scope, IdempotencyKey)` within retention; altered payloads with an existing key are rejected with `FingerprintMismatch` (`409 Conflict`).
   - **Liveness**: Crashed or stalled workers automatically forfeit ownership after `lease_expires_at` (`AcquiredStale` reclaim with `ConcurrencyVersion + 1`), handler faults invoke `MarkFailedAsync` so retries proceed, and `FailClosedGraceful` returns `503 + Retry-After` during storage outages (or replays verified hits if `IFallbackCache` is enabled).
