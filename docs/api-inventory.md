# Public API Inventory

This document provides a high-level summary of public types, interfaces, value structs, and extension methods exported by the `EricksonLopez.Idempotency` package ecosystem. For the exhaustive 9-column AST inventory (including every constructor, overload, property, operator, and Showcase mapping), see [docs/showcase/api-inventory.md](showcase/api-inventory.md).

---

## 1. `EricksonLopez.Idempotency.Abstractions`

### Core Contracts & Interfaces
- `IIdempotencyStore`: Primary persistence contract for claiming leases, committing completed responses, and reclaiming stale idempotency keys.
- `ITransactionalIdempotencyStore`: Extended contract supporting enlistment in active database transactions (`DbTransaction`).
- `IIdempotencyPolicy`: Contract determining lease durations, retention periods, and cacheable HTTP status codes.
- `IIdempotencyKeyProvider`: Strategy for extracting the idempotency key from incoming request contexts.
- `IIdempotencyFingerprintGenerator`: Strategy for generating canonical cryptographic request fingerprints.
- `IIdempotencySerializer`: Contract for serializing and deserializing cached HTTP/domain responses without runtime reflection.
- `IIdempotencyContextAccessor`: Accessor contract providing thread-local/async-local idempotency execution context.
- `IIdempotentRequest`: Marker interface for Mediator/CQRS commands carrying idempotency keys.

### Value Structs & Records
- `IdempotencyKey`: Readonly record struct wrapping `string Value` (1–128 chars, no control characters). Implements `IEquatable<IdempotencyKey>`, `IComparable<IdempotencyKey>`, `IComparable`.
- `IdempotencyScope`: Readonly record struct partitioning idempotency keys across business operations (1–64 chars, plus `ScopeHasher.Normalize`).
- `IdempotencyClaimResult`: Immutable record encapsulating the result of a lease acquisition (`Status`, `OwnerToken`, `ConcurrencyVersion`, `CachedResponse`, `ExistingFingerprint`).
- `CachedIdempotencyResponse`: Immutable record holding cached response metadata (`StatusCode`, `Headers`, `Body`).
- `FallbackCacheEntry`: Immutable record storing bounded outage replay entries (`Fingerprint`, `StatusCode`, `Headers`, `Body`, `CreatedAtUtc`, `RetentionExpiresAtUtc`).
- `ExecutionResponse` & `IdempotencyPipelineResult`: Protocol-agnostic execution payload and pipeline outcome models.
- `IdempotencyContext`: Execution context containing tenant, scope, key, fingerprint, lease tokens, and optional shared transaction (`IDbConnection`/`IDbTransaction`/`ITransactionContext`).
- `IdempotencyOptions`, `StoreResilienceOptions`, & `StoreFailureMode`: Core pipeline options and outage resilience policies (`FailClosedGraceful`, `FailOpenWithAudit`, `FallbackCache`).
- `IFallbackCache` & `ITransactionContext`: Secondary SPIs for outage fallback caching and coordinated transaction commit/rollback.
- `ClaimResultStatus`: Enum specifying claim outcomes (`AcquiredNew`, `AcquiredStale`, `CompletedReplay`, `InFlightConflict`, `FingerprintMismatch`).
- `IdempotencyStatus`: Enum indicating persistent state (`Processing`, `Completed`, `Failed`).
- `IdempotencyPipelineOutcome`: Enum specifying pipeline outcomes (`Executed`, `Replayed`, `InFlightConflict`, `FingerprintMismatch`, `UncachedFailure`).
- `IdempotencyJsonContext` & `IdempotencyProblemDetails`: Source-generated AOT JSON metadata and RFC 9110 problem details record.

### Exceptions
- `IdempotencyException`: Base exception for idempotency faults.
- `IdempotencyConflictException`: Thrown when an identical operation is in-flight concurrently.
- `IdempotencyFingerprintMismatchException`: Thrown when an idempotency key is reused with a different request payload.
- `IdempotencyLeaseExpiredException`: Thrown when an operation execution exceeds the granted ownership lease or fails fencing validation.
- `IdempotencyTransientException`: Exception thrown when a transient, retriable infrastructure failure occurs.

---

## 2. `EricksonLopez.Idempotency` (Core)

### Orchestration, Diagnostics & Serialization
- `IdempotencyEngine`: Production coordinator managing state machine transitions and execution workflows.
- `DefaultIdempotencyPolicy`: Configurable policy based on `IdempotencyOptions`.
- `IdempotencyFingerprintHasher`: Optimized static hashing engine utilizing SHA-256 with zero-allocation span buffers.
- `SystemTextJsonIdempotencySerializer`: Reflection-free serializer for response caching.
- `AsyncLocalIdempotencyContextAccessor`: `AsyncLocal<T>`-backed implementation of `IIdempotencyContextAccessor`.
- `IdempotencyDiagnostics`: OpenTelemetry instrumentation emitting `ActivitySource` traces and `Meter` metrics.
- `MemoryFallbackCache`: Bounded, LOH-free `IFallbackCache` implementation for primary store outages.
- `IdempotencyOptionsValidator`: Startup `IValidateOptions<IdempotencyOptions>` guard.
- `IdempotencyCleanupOptions`: Configuration options (`Interval`, `BatchSize`, `MaxBatchesPerCycle`) for `AddIdempotencyCleanupService`.

### Dependency Injection
- `ServiceCollectionExtensions`:
  - `AddIdempotencyCore(Action<IdempotencyOptions>?)`: Registers core domain contracts, serializers, and engine.
  - `AddIdempotencyCleanupService(Action<IdempotencyCleanupOptions>?)`: Registers hosted background retention worker.

---

## 3. `EricksonLopez.Idempotency.AspNetCore`

### Middleware, Filters & Attributes
- `IdempotentEndpointFilter`: Minimal API endpoint filter intercepting HTTP requests carrying `Idempotency-Key` headers.
- `IdempotencyMiddleware`: ASP.NET Core middleware for controller actions decorated with `[Idempotent]`.
- `IdempotentAttribute`: Endpoint metadata attribute configuring per-route `Scope`, `LeaseDurationSeconds`, `RetentionDurationDays`, and `Required`.
- `AspNetCoreServiceCollectionExtensions`:
  - `AddAspNetCoreIdempotency(Action<IdempotencyOptions>?)`: Registers filter, middleware dependencies, and core services.
  - `UseIdempotency(IApplicationBuilder)`: Enables idempotency middleware in HTTP pipeline.
  - `WithIdempotency(RouteHandlerBuilder)`: Attaches endpoint filter to a Minimal API route.
  - `WithIdempotency(RouteGroupBuilder)`: Attaches endpoint filter to a Minimal API route group.
- `IdempotencyOptionsAspNetCoreExtensions`:
  - `UseTenantIdExtractor(Func<HttpContext, Guid>)`: Fluent helper configuring strongly typed tenant resolution.

---

## 4. `EricksonLopez.Idempotency.Mediator`

### Pipeline Behaviors & Contracts
- `IIdempotentRequest`: Marker contract exposing `IdempotencyKey` and `TenantId`.
- `IdempotencyPipelineBehavior<TRequest, TResponse>`: Scoped `sealed class` pipeline behavior for `EricksonLopez.Mediator` using struct `INext<TResponse>` continuations to enforce effectively-once execution.
- `MediatorServiceCollectionExtensions`:
  - `AddMediatorIdempotency(IServiceCollection)`: Registers `IdempotencyPipelineBehavior` into mediator pipeline.

---

## 5. `EricksonLopez.Idempotency.Result`

### Functional Extensions & Errors
- `IdempotencyResultExtensions`: Extensions bridging idempotency execution (`IdempotencyClaimResult` and `IdempotencyPipelineResult`) to `Result` and `Result<T>` (`AsErrorResult()`, `AsErrorResult<T>()`).
- `IdempotencyErrors`: Factory methods producing structured `Error` descriptors (`InFlightConflict`, `FingerprintMismatch`, `LeaseLost`, `StoreUnavailable`, `InvalidKey`).
- `ResultJsonTypeInfoResolver`, `ResultJsonConverter`, `ResultValueJsonConverter<TValue>`: Reflection-free Native AOT serialization adapters for `Result` and `Result<T>`.

---

## 6. Storage Provider Packages

- `EricksonLopez.Idempotency.PostgreSql`: PostgreSQL storage adapter using Pure ADO.NET (`NpgsqlDataSource`), `ON CONFLICT (tenant_id, scope, idempotency_key) DO NOTHING`, `PostgreSqlStorageOptions`, `PostgreSqlSessionContext` / `PostgreSqlSessionVariables` for transaction-local RLS propagation, and `ITransactionalIdempotencyStore`.
- `EricksonLopez.Idempotency.SqlServer`: SQL Server storage adapter using Pure ADO.NET (`Microsoft.Data.SqlClient`), `IF NOT EXISTS ... WITH (UPDLOCK, HOLDLOCK) INSERT`, and `ITransactionalIdempotencyStore`.
- `EricksonLopez.Idempotency.MySql`: MySQL storage adapter using Pure ADO.NET (`MySqlConnector`), plain `INSERT INTO` + `1062` duplicate-key catch + CAS `UPDATE`, and `ITransactionalIdempotencyStore`.
- `EricksonLopez.Idempotency.MariaDb`: MariaDB storage adapter using Pure ADO.NET (`MySqlConnector`), native `UUID`, plain `INSERT INTO` + `1062` duplicate-key catch + CAS `UPDATE`, and `ITransactionalIdempotencyStore`.
- `EricksonLopez.Idempotency.Oracle`: Oracle Database storage adapter using Pure ADO.NET (`Oracle.ManagedDataAccess.Core`), plain `INSERT INTO` + `ORA-00001` unique-violation catch + CAS `UPDATE`, and `ITransactionalIdempotencyStore`.
- `EricksonLopez.Idempotency.Sqlite`: SQLite storage adapter using Pure ADO.NET (`Microsoft.Data.Sqlite`), plain `INSERT INTO` + constraint catch (`1555`/`2067`/`19`) + CAS `UPDATE`, and `ITransactionalIdempotencyStore`.
- `EricksonLopez.Idempotency.Redis`: Distributed storage using `StackExchange.Redis` with atomic Lua scripts for acquisition and CAS transitions.
- `EricksonLopez.Idempotency.Testing`: In-memory thread-safe `InMemoryIdempotencyStore` for unit and integration testing with `TimeProvider` injection and `Clear()` state reset.
