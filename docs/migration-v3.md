# Migrating to `EricksonLopez.Idempotency` v3.0.0

// Copyright © Erickson Lopez. MIT License.
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

---

## Overview

`EricksonLopez.Idempotency` **3.0.0** consolidates breaking contract hardening and ecosystem dependency upgrades from the `2.0.0` baseline:

- **Length-prefixed SHA-256 request fingerprinting (`BC-005`)**
- **Immutable `Completed` (`status = 1`) guards in `MarkFailedAsync` (`BC-006`)**
- **Eager options validation in `AddIdempotencyCore` (`BC-007`)**
- **Contract relocation (`BC-008`)** of `IdempotencyJsonContext` and `IdempotencyProblemDetails` into `EricksonLopez.Idempotency.Abstractions` (with `[TypeForwardedTo]` binary forwarders in `EricksonLopez.Idempotency`)
- **Upstream `Result 4.0.0` & `Mediator 3.0.0` + explicit core/Dapper references (`BC-009`)**
- **Pure `.NET 10 LTS` (`net10.0`) floor & `Oracle` `IsAotCompatible=false` alignment (`BC-010`)**
- **`IdempotencyContext` converted to immutable `sealed record` (`BC-011`)**
- **`ITransactionalIdempotencyStore.TryAcquireAsync` overload & fail-closed shared connection checks (`BC-012`)**
- **Control-character rejection & ordinal comparison in `IdempotencyKey` / `IdempotencyScope` (`BC-013`)**
- **Fail-closed security defaults (`AllowEmptyTenant = false` -> HTTP `401`, HTTP `413` payload ceiling, eager option validation, non-bypassable `ForbiddenResponseHeaders`) (`BC-014`)**
- **`IdempotencyEngine` lease-loss `IdempotencyLeaseExpiredException`, ctor signature, & strict Native AOT serializer guard (`BC-015`)**
- **ASP.NET Core & Mediator ctor/signature/constraint/`Scoped` lifetime/route normalization shifts (`BC-016`)**
- **Store constructors (`commandTimeout`), binary collations (`utf8mb4_bin` / `Latin1_General_100_BIN2`), & fail-closed DB error propagation (`BC-017`)**

For earlier `1.0.0 -> 2.0.0` guidance, see [`migration-guide.md`](migration-guide.md).

---

## Breaking Changes

### 1. Ecosystem Major Dependencies (`BC-009` & `BC-010`)

- `EricksonLopez.Idempotency.Result` depends on `EricksonLopez.Result >= 4.0.0`.
- `EricksonLopez.Idempotency.Mediator` depends on `EricksonLopez.Mediator >= 3.0.0`.
- All 13 NuGet packages target `net10.0` exclusively (`EricksonLopez.Idempotency.Oracle` explicitly sets `IsAotCompatible=false`).
- Provider/Result/Testing packages no longer implicitly pull `EricksonLopez.Idempotency` core or `Dapper`.

**Migration**:
Upgrade `EricksonLopez.Result` to `4.0.0` and `EricksonLopez.Mediator` to `3.0.0`, upgrade TFMs to `net10.0`, and add an explicit `<PackageReference Include="EricksonLopez.Idempotency" Version="3.0.0" />` where `IdempotencyEngine` or core types are used directly. Note that `IdempotencyPipelineBehavior<TRequest, TResponse>.Handle` implements `IPipelineBehavior<TRequest, TResponse>.Handle<TNext>(TRequest, TNext, CancellationToken)` via constrained generic `struct` continuation (`TNext : struct, INext<TResponse>`) without requiring `where TRequest : IIdempotentRequest`.

---

### 2. `BC-008`: `IdempotencyJsonContext` and `IdempotencyProblemDetails` Moved to `Abstractions`

To eliminate cross-layer duplication between Core, ASP.NET Core, and Mediator packages, `IdempotencyJsonContext` and `IdempotencyProblemDetails` now reside in `EricksonLopez.Idempotency.Abstractions` (namespace `EricksonLopez.Idempotency`).

- **Binary compatibility**: `EricksonLopez.Idempotency` emits `[assembly: TypeForwardedTo(typeof(IdempotencyJsonContext))]` and `[assembly: TypeForwardedTo(typeof(IdempotencyProblemDetails))]`.
- **Source compatibility**: Projects referencing `EricksonLopez.Idempotency` automatically receive `EricksonLopez.Idempotency.Abstractions` transitively. Projects that explicitly inspect assembly locations (e.g., reflection or `typeof(IdempotencyProblemDetails).Assembly`) now observe `EricksonLopez.Idempotency.Abstractions`.

---

### 3. `BC-005`: Length-Prefixed Framing in `IdempotencyFingerprintHasher`

`IdempotencyFingerprintHasher.Compute(operationName, scope, tenantId, authenticatedSubject, payloadBytes)` now prepends a 4-byte little-endian integer length (`BinaryPrimitives.WriteInt32LittleEndian`) to each of its five arguments (`LP32(operationName) || LP32(scope) || LP32(tenantId) || LP32(authenticatedSubject) || LE32(payloadLen) || payloadBytes`; ASP.NET Core maps the HTTP method, normalized route/target, and request body into those arguments) instead of concatenating with `:` delimiters, eliminating boundary ambiguity collisions (e.g., `"A:B"` + `"C"` vs `"A"` + `"B:C"`).

**Impact**: Active non-empty request fingerprints stored by `2.0.0` nodes will not match `3.0.0` digests and will trigger `409 Conflict` (`FingerprintMismatch`) until retention leases expire.

**Migration**: Schedule rollout during a maintenance window or allow active idempotency retention windows to drain.

---

### 4. `BC-006`: Immutable `Completed` Guard (`status = 1`) in `MarkFailedAsync`

All store implementations (`PostgreSql`, `SqlServer`, `MySql`, `MariaDb`, `Oracle`, `Sqlite`, `Redis`, `InMemory`) now require `status = 1` (`InFlight`) inside `MarkFailedAsync`. Calling `MarkFailedAsync` on an already `Completed` (`status = 2`) record safely returns `false` without mutating or deleting cached responses.

---

### 5. `BC-007`: Eager Configuration Evaluation in `AddIdempotencyCore`

`ServiceCollectionExtensions.AddIdempotencyCore(services, configure)` now evaluates `configure` eagerly during service registration in addition to registering `IOptions<IdempotencyOptions>` configuration, failing fast at startup when invalid option bounds are supplied.

---

### 6. Contracts, Security Defaults, Engine & Stores (`BC-011` through `BC-017`)

- **`BC-011` (`IdempotencyContext`)**: Converted to `public sealed record` with `{ get; init; }` properties; use `with { ... }` expressions instead of mutating properties in place.
- **`BC-012` (`ITransactionalIdempotencyStore`)**: Added `TryAcquireAsync(..., IDbConnection, IDbTransaction?, CancellationToken = default)` without a default interface implementation, and shared connections must be open (`ConnectionState.Open`).
- **`BC-013` (`IdempotencyKey` / `IdempotencyScope`)**: Rejects `char.IsControl` characters (`ArgumentException`), `IdempotencyScope.CompareTo` uses `StringComparison.Ordinal`, and `IdempotencyScope.Value` returns `_value ?? string.Empty` on `default`.
- **`BC-014` (`IdempotencyOptions` & Middleware/Filter Security)**: `AllowEmptyTenant` defaults to `false` (HTTP `401 Unauthorized` in ASP.NET Core / `InvalidOperationException` in Mediator on `Guid.Empty`); request bodies exceeding `MaxRequestBodySizeBytes` return HTTP `413 Payload Too Large`; option setters validate eagerly; `ForbiddenResponseHeaders` (17 security/hop-by-hop/trace headers) remain blocked even after `ResponseHeadersBlocklist.Clear()`. Configure `options.AllowEmptyTenant = true;` explicitly if operating intentionally in single-tenant `Guid.Empty` mode.
- **`BC-015` (`IdempotencyEngine` & `SystemTextJsonIdempotencySerializer`)**: Throws `IdempotencyLeaseExpiredException` when lease ownership is lost before `MarkCompletedAsync`; ctor adds optional `IFallbackCache? = null` (`CP0002`); AOT builds (`PublishAot=true`) throw `NotSupportedException` for payloads lacking registered `JsonTypeInfoResolvers`.
- **`BC-016` (ASP.NET Core & Mediator)**: Recompile direct instantiations of `IdempotencyMiddleware`, `IdempotentEndpointFilter`, and `IdempotencyPipelineBehavior` (registered as `Scoped`, `where TRequest : notnull`), ensure positive `IdempotentAttribute` durations (`RetentionDurationDays * 86400 >= LeaseDurationSeconds`), and note route-template normalization (`ScopeHasher.Normalize`).
- **`BC-017` (Stores & Schema)**: Relational stores add `TimeSpan? commandTimeout = null` (`CP0002`), MySQL/MariaDB use `utf8mb4_bin` and SQL Server uses `Latin1_General_100_BIN2`, and transient infrastructure failures throw `IdempotencyTransientException` while permission/schema/RLS errors propagate directly.

---

## Notable Additions & Native AOT Parity

- **Custom `JsonSerializerContext` Registration**: Register application source-generated contexts in `IdempotencyOptions.JsonTypeInfoResolvers` (and pair with `ResultJsonTypeInfoResolver` from `EricksonLopez.Idempotency.Result` for `Result`/`Result<T>` payloads under `PublishAot=true`).
- **Fallback Caching (`IFallbackCache`, `MemoryFallbackCache`, `StoreResilienceOptions`)**: Opt in to degraded fallback behavior during transient primary storage outages.
- **PostgreSQL RLS Cleanup Session Variables**: Configure `PostgreSqlStorageOptions.CleanupSessionVariables` for privileged `CleanupExpiredRecordsAsync` execution under Row-Level Security.
- **Extended Error Factories**: `IdempotencyErrors.StoreUnavailable` and `IdempotencyErrors.InvalidKey`, plus `IdempotencyPipelineResult.AsErrorResult<T>()`.
- **Oracle AOT Metadata**: `EricksonLopez.Idempotency.Oracle` explicitly marks `IsAotCompatible=false` due to `Oracle.ManagedDataAccess.Core`; all other 12 packages remain `IsAotCompatible=true` (see [`aot.md`](aot.md)).
