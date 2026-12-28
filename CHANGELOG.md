# Changelog

All notable changes to `EricksonLopez.Idempotency` will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [3.0.0] - 2026-12-28
### Breaking Changes

- **BC-005: Canonical Length-Prefix Framing in `IdempotencyFingerprintHasher` Replacing Colon (`:`) Delimiters**
  - **Component**: `IdempotencyFingerprintHasher` (`src/EricksonLopez.Idempotency/IdempotencyFingerprintHasher.cs:112-142`)
  - **Previous State**: `IdempotencyFingerprintHasher` concatenated request method, path, query, headers, and body components using colon (`:`) delimiters, which allowed canonicalization boundary collisions when component values contained colons (e.g., `"A:B"` + `"C"` vs `"A"` + `"B:C"`).
  - **Current State**: Prepends each component with a 4-byte little-endian integer length prefix (`BinaryPrimitives.WriteInt32LittleEndian`, or `-1` for null/absent segments) before feeding UTF-8 bytes into `IncrementalHash` (SHA-256).
  - **Impact**: All SHA-256 request fingerprint digests produced by `IdempotencyFingerprintHasher` are cryptographically distinct from `2.0.0` digests; replaying a request against an active `2.0.0` record with a non-empty fingerprint reports a fingerprint mismatch (`409 Conflict`).
  - **Migration**: Deploy during a maintenance window or allow active idempotency retention leases to expire during rollout.
    ```csharp
    using System;
    using EricksonLopez.Idempotency;

    // Before: Colon delimiter framing ("POST:/orders:a:b") risked component boundary collisions
    // Digest differed structurally from length-prefixed framing

    // After: 4-byte little-endian length prefix precedes every component
    string digest = IdempotencyFingerprintHasher.Compute("POST", "/orders", Guid.Empty.ToString(), authenticatedSubject: null, payloadBytes: ReadOnlySpan<byte>.Empty);
    ```

- **BC-006: Immutable `Completed` State Guard (`status = 1`) Enforced in `MarkFailedAsync` Across All Stores**
  - **Component**: `PostgreSqlIdempotencyStore` (`src/EricksonLopez.Idempotency.PostgreSql/PostgreSqlIdempotencyStore.cs:96-101,600-640`), `SqlServerIdempotencyStore`, `MySqlIdempotencyStore`, `MariaDbIdempotencyStore`, `OracleIdempotencyStore`, `SqliteIdempotencyStore`, `RedisIdempotencyStore`, `InMemoryIdempotencyStore`
  - **Previous State**: `MarkFailedAsync` updated or deleted records matching `(tenant_id, scope, idempotency_key, fencing_token)` without filtering on `status = 1` (`InFlight`), allowing a late error handler to overwrite or demote an already `Completed` (`status = 2`) record.
  - **Current State**: All 8 store implementations enforce `AND status = 1` (`InFlight`) in `MarkFailedAsync` so `Completed` records are strictly immutable.
  - **Impact**: Calling `MarkFailedAsync` on a record that has already transitioned to `Completed` (`status = 2`) now safely returns `false` as a no-op instead of mutating or deleting the completed record.
  - **Migration**: Ensure callers only invoke `MarkFailedAsync` for in-flight executions and expect `false` if completion already won the race.
    ```csharp
    using System;
    using System.Threading;
    using System.Threading.Tasks;
    using EricksonLopez.Idempotency;

    // Before: MarkFailedAsync could overwrite or delete an already Completed record
    // await store.MarkFailedAsync(tenantId, scope, key, fencingToken, ct);

    // After: Enforces WHERE status = 1 (InFlight); returns false if already Completed
    bool transitioned = await store.MarkFailedAsync(tenantId, IdempotencyScope.Create("orders"), IdempotencyKey.NewKey(), ownerToken, concurrencyVersion, CancellationToken.None);
    ```

- **BC-007: Eager Evaluation of `configure` Delegate in `ServiceCollectionExtensions.AddIdempotencyCore`**
  - **Component**: `ServiceCollectionExtensions.AddIdempotencyCore` (`src/EricksonLopez.Idempotency/Extensions/ServiceCollectionExtensions.cs:21-35`)
  - **Previous State**: `AddIdempotencyCore(IServiceCollection services, Action<IdempotencyOptions>? configure)` only registered `services.Configure(configure)` lazily, so invalid options inside the `configure` callback were not validated until `IOptions<IdempotencyOptions>.Value` was first resolved at runtime.
  - **Current State**: Eagerly instantiates `new IdempotencyOptions()` and invokes `configure(eagerOptions)` during `AddIdempotencyCore` registration in addition to registering `services.Configure(configure)`, failing fast at startup on invalid option values.
  - **Impact**: Invalid configuration logic inside `AddIdempotencyCore(options => ...)` now throws `ArgumentOutOfRangeException` / `ArgumentException` immediately during `ConfigureServices` rather than on first request.
  - **Migration**: Ensure configuration callbacks supplied to `AddIdempotencyCore` set valid option bounds (`DefaultRetentionDuration >= DefaultLeaseDuration > TimeSpan.Zero`).
    ```csharp
    using System;
    using EricksonLopez.Idempotency;
    using Microsoft.Extensions.DependencyInjection;

    // Before: Invalid options in configure threw lazily when IOptions<IdempotencyOptions>.Value was first resolved
    // services.AddIdempotencyCore(options => { options.DefaultRetentionDuration = TimeSpan.Zero; });

    // After: Eagerly validates options during service registration; supply valid bounds
    var services = new ServiceCollection();
    services.AddIdempotencyCore(static options =>
    {
        options.DefaultLeaseDuration = TimeSpan.FromSeconds(30);
        options.DefaultRetentionDuration = TimeSpan.FromDays(7);
    });
    ```

- **BC-008: Contract Relocation (`IdempotencyJsonContext` & `IdempotencyProblemDetails`) with `[TypeForwardedTo]` Compatibility**
  - **Component**: `IdempotencyJsonContext` (`src/EricksonLopez.Idempotency.Abstractions/IdempotencyJsonContext.cs:35`), `IdempotencyProblemDetails` (`src/EricksonLopez.Idempotency.Abstractions/IdempotencyProblemDetails.cs`)
  - **Previous State**: `IdempotencyJsonContext` and `IdempotencyProblemDetails` were defined in `EricksonLopez.Idempotency`, preventing `AspNetCore` and `Mediator` packages from sharing AOT-safe metadata directly without circular dependencies.
  - **Current State**: Moved `IdempotencyJsonContext` and `IdempotencyProblemDetails` from `EricksonLopez.Idempotency` to `EricksonLopez.Idempotency.Abstractions` with `[assembly: TypeForwardedTo(...)]` attributes retained in `EricksonLopez.Idempotency.dll`.
  - **Impact**: Binary consumers compiled against `2.0.0` resolve via `[TypeForwardedTo]`, while source/reflection consumers inspecting `typeof(IdempotencyProblemDetails).Assembly` or referencing only `Abstractions` observe the `EricksonLopez.Idempotency.Abstractions` assembly identity.
  - **Migration**: Update explicit assembly-qualified type strings targeting `EricksonLopez.Idempotency` to `EricksonLopez.Idempotency.Abstractions`.
    ```csharp
    using System.Reflection;
    using EricksonLopez.Idempotency;

    // Before: Types resided physically in EricksonLopez.Idempotency.dll
    // Assembly coreAsm = typeof(IdempotencyJsonContext).Assembly; // Was EricksonLopez.Idempotency

    // After: Physical home is EricksonLopez.Idempotency.Abstractions (TypeForwardedTo preserves binary links)
    Assembly abstractionsAsm = typeof(IdempotencyJsonContext).Assembly;
    ```

- **BC-009: Downstream Ecosystem Dependency Upgrades (`EricksonLopez.Result` `4.0.0`, `EricksonLopez.Mediator` `3.0.0`) & Transitive Reference Removal**
  - **Component**: `Directory.Packages.props`, `EricksonLopez.Idempotency.Result`, `EricksonLopez.Idempotency.Mediator`, `EricksonLopez.Idempotency.PostgreSql`, `SqlServer`, `MySql`, `MariaDb`, `Oracle`, `Sqlite`, `Redis`, `Testing`
  - **Previous State**: Depended on `EricksonLopez.Result` `3.0.0` and `EricksonLopez.Mediator` `2.0.0`, and persistence provider / `Result` / `Testing` packages carried implicit `<ProjectReference>` to `EricksonLopez.Idempotency` core and transitive `Dapper` references.
  - **Current State**: Upgraded package floors to `EricksonLopez.Result` `4.0.0` (`Microsoft.Extensions.DependencyInjection*` `10.0.12`) and `EricksonLopez.Mediator` `3.0.0`, and removed transitive `<ProjectReference>` to `EricksonLopez.Idempotency` core (and `Dapper` from non-Dapper layers), leaving only `Abstractions` references.
  - **Impact**: Projects on `EricksonLopez.Result` `3.x` or `EricksonLopez.Mediator` `2.x` hit NuGet dependency conflicts, and consumer projects relying on a provider package alone to pull `IdempotencyEngine` transitively fail compilation (`CS0246`).
  - **Migration**: Upgrade to `EricksonLopez.Result` `4.0.0` and `EricksonLopez.Mediator` `3.0.0`, and add an explicit `<PackageReference Include="EricksonLopez.Idempotency" Version="3.0.0" />` when consuming core engine types.
    ```csharp
    using EricksonLopez.Idempotency;
    using EricksonLopez.Idempotency.Result;
    using EricksonLopez.Result;

    // Before: Result 3.0.0 / Mediator 2.0.0 and transitive core package references via provider packages
    // <PackageReference Include="EricksonLopez.Idempotency.PostgreSql" Version="2.0.0" />

    // After: Add explicit EricksonLopez.Idempotency 3.0.0 and align Result 4.0.0 / Mediator 3.0.0
    Error transient = IdempotencyErrors.StoreUnavailable("order-1");
    ```

- **BC-010: Pure `.NET 10 LTS` Runtime Floor (`net10.0`) & `Oracle` AOT Alignment (`IsAotCompatible=false`)**
  - **Component**: `Directory.Build.props`, all 13 production `.csproj` files, `src/EricksonLopez.Idempotency.Oracle/EricksonLopez.Idempotency.Oracle.csproj:11`
  - **Previous State**: Multi-targeted `net8.0;net9.0;net10.0` with conditional polyfills, marked `EricksonLopez.Idempotency.Oracle` `<IsAotCompatible>true</IsAotCompatible>`, and used `NetArchTest.Rules` in architecture tests.
  - **Current State**: Targets pure `net10.0` (`C# 14.0`, `AnalysisLevel=10.0-recommended`, native `System.Threading.Lock`), explicitly sets `<IsAotCompatible>false</IsAotCompatible>` and `<EnableTrimAnalyzer>false</EnableTrimAnalyzer>` on `EricksonLopez.Idempotency.Oracle` (matching `Oracle.ManagedDataAccess.Core`), and replaces `NetArchTest.Rules` with BCL `System.Reflection` checks.
  - **Impact**: Consuming applications targeting `net8.0` or `net9.0` cannot restore `3.0.0` packages, and trimming/AOT publishers referencing `EricksonLopez.Idempotency.Oracle` observe `Oracle` marked non-AOT-compatible.
  - **Migration**: Upgrade target frameworks to `net10.0` and choose PostgreSQL, SQL Server, MySQL, MariaDB, SQLite, or Redis for Native AOT deployments.
    ```csharp
    using System;
    using System.Runtime.InteropServices;

    // Before: Multi-targeted net8.0;net9.0;net10.0 with Oracle falsely flagged IsAotCompatible=true
    // <TargetFrameworks>net8.0;net9.0;net10.0</TargetFrameworks>

    // After: Pure .NET 10 LTS (net10.0) runtime floor
    if (!RuntimeInformation.FrameworkDescription.Contains(".NET 10", StringComparison.Ordinal))
    {
        throw new PlatformNotSupportedException("EricksonLopez.Idempotency 3.0.0 requires .NET 10.0 or later.");
    }
    ```

- **BC-011: `IdempotencyContext` Converted from Mutable `class` to Immutable `record`**
  - **Component**: `IdempotencyContext` (`src/EricksonLopez.Idempotency.Abstractions/IdempotencyContext.cs:16`)
  - **Previous State**: Declared as `public sealed class IdempotencyContext` with mutable `{ get; set; }` property setters.
  - **Current State**: Changed to `public sealed record IdempotencyContext` with `{ get; init; }` immutable properties (and value-based record equality).
  - **Impact**: Source/binary breaking change (`CS8852` / missing setter methods) for callers mutating `context.FencingToken = ...` or `context.Key = ...` after construction or relying on reference equality instead of record equality.
  - **Migration**: Construct `IdempotencyContext` via object initializer or copy via `with { ... }` expressions.
    ```csharp
    using System;
    using EricksonLopez.Idempotency;

    // Before: Post-construction property mutation on sealed class
    // var ctx = new IdempotencyContext { Key = IdempotencyKey.NewKey() };
    // ctx.TenantId = Guid.NewGuid();

    // After: Immutable sealed record using init-only / with-expression semantics
    var ctx = new IdempotencyContext
    {
        TenantId = Guid.NewGuid(),
        Scope = IdempotencyScope.Create("orders"),
        Key = IdempotencyKey.NewKey(),
        FencingToken = Guid.NewGuid()
    };
    var updated = ctx with { FencingToken = Guid.NewGuid() };
    ```

- **BC-012: `ITransactionalIdempotencyStore` Interface Expansion (`TryAcquireAsync`) & Fail-Closed Shared Connection Validation**
  - **Component**: `ITransactionalIdempotencyStore` (`src/EricksonLopez.Idempotency.Abstractions/ITransactionalIdempotencyStore.cs:148`), `PostgreSqlIdempotencyStore`, `SqlServerIdempotencyStore`, `MySqlIdempotencyStore`, `MariaDbIdempotencyStore`, `OracleIdempotencyStore`
  - **Previous State**: `ITransactionalIdempotencyStore` only declared transactional `MarkCompletedAsync` and `MarkFailedAsync` overloads, and relational stores silently opened a fallback connection if a caller passed a null or closed shared `IDbConnection`.
  - **Current State**: `ITransactionalIdempotencyStore` requires `TryAcquireAsync(Guid, IdempotencyScope, IdempotencyKey, string?, TimeSpan, DateTimeOffset, IDbConnection, IDbTransaction?, CancellationToken = default)` without a default interface implementation, and all relational transactional overloads throw `ArgumentNullException` on null `connection` and `InvalidOperationException` when `connection.State != ConnectionState.Open` or `transaction.Connection` belongs to another connection.
  - **Impact**: Custom `ITransactionalIdempotencyStore` implementations fail compilation (`CS0535`), and callers passing unopened or mismatched shared connections/transactions throw `InvalidOperationException` instead of falling back to separate connections.
  - **Migration**: Implement the new `TryAcquireAsync` overload on custom `ITransactionalIdempotencyStore` types and ensure shared `IDbConnection` instances are opened prior to invoking transactional store methods.
    ```csharp
    using System;
    using System.Data;
    using System.Threading;
    using System.Threading.Tasks;
    using EricksonLopez.Idempotency;

    // Before: Custom stores omitted transactional TryAcquireAsync and closed connections opened silently
    // After: Custom stores must implement TryAcquireAsync(..., IDbConnection, IDbTransaction?) with open connection
    if (connection.State != ConnectionState.Open)
    {
        connection.Open();
    }
    IdempotencyClaimResult claim = await transactionalStore.TryAcquireAsync(
        tenantId, scope, key, fingerprint, leaseDuration, TimeSpan.FromDays(7), connection, transaction, CancellationToken.None);
    ```

- **BC-013: Control-Character Rejection & Case-Sensitive Ordering in `IdempotencyKey` and `IdempotencyScope`**
  - **Component**: `IdempotencyKey` (`src/EricksonLopez.Idempotency.Abstractions/IdempotencyKey.cs:43-65`), `IdempotencyScope` (`src/EricksonLopez.Idempotency.Abstractions/IdempotencyScope.cs:55-115`)
  - **Previous State**: `IdempotencyKey` and `IdempotencyScope` permitted ASCII/Unicode control characters (e.g., `\0`, `\r`, `\n`), `IdempotencyScope.CompareTo` used `StringComparison.OrdinalIgnoreCase` while `Equals` used `StringComparison.Ordinal`, and `default(IdempotencyScope).Value` could return `null`.
  - **Current State**: Both types reject `char.IsControl` characters (`Create` throws `ArgumentException`, `TryParse` returns `false`), `IdempotencyScope.CompareTo` uses `StringComparison.Ordinal` matching `Equals`, and `IdempotencyScope.Value` returns `_value ?? string.Empty` on `default`.
  - **Impact**: Keys or scopes containing control characters now throw `ArgumentException` (`400 Bad Request` in HTTP adapters), sorted `IdempotencyScope` collections order ordinally by ASCII code point (`'Z' < 'a'`), and `default(IdempotencyScope).Value is null` evaluates `false`.
  - **Migration**: Sanitize caller-provided keys/scopes before constructing value objects and check `scope.IsEmpty` / `string.IsNullOrEmpty(scope.Value)` instead of `null`.
    ```csharp
    using System;
    using EricksonLopez.Idempotency;

    // Before: Control characters were accepted and IdempotencyScope.CompareTo ignored ASCII case
    // var key = IdempotencyKey.Create("order\r\n1");

    // After: Control characters fail validation and CompareTo matches Ordinal equality
    if (IdempotencyKey.TryParse("order-1", out IdempotencyKey key) && !IdempotencyScope.Default.IsEmpty)
    {
        int ordinalOrder = IdempotencyScope.Create("Alpha").CompareTo(IdempotencyScope.Create("beta"));
    }
    ```

- **BC-014: Fail-Closed `IdempotencyOptions` Security Defaults (`AllowEmptyTenant = false` -> `401` / `InvalidOperationException`), Eager Setter Validation, `413 Payload Too Large`, and Non-Bypassable `ForbiddenResponseHeaders`**
  - **Component**: `IdempotencyOptions` (`src/EricksonLopez.Idempotency.Abstractions/IdempotencyOptions.cs:60-291`), `IdempotencyMiddleware` (`src/EricksonLopez.Idempotency.AspNetCore/IdempotencyMiddleware.cs:155-225`), `IdempotentEndpointFilter` (`src/EricksonLopez.Idempotency.AspNetCore/IdempotentEndpointFilter.cs:172-225`), `IdempotencyPipelineBehavior`
  - **Previous State**: `AllowEmptyTenant` defaulted to `true`, oversized request bodies above `MaxRequestBodySizeBytes` were truncated silently, option property setters accepted invalid bounds until later validator runs, and `ResponseHeadersBlocklist.Clear()` disabled sensitive header stripping completely.
  - **Current State**: `AllowEmptyTenant` defaults to `false` causing unauthenticated/`Guid.Empty` tenant requests to fail with **HTTP `401 Unauthorized`** in ASP.NET Core and **`InvalidOperationException`** in Mediator; exceeding `MaxRequestBodySizeBytes` returns **HTTP `413 Payload Too Large`**; property setters (`DefaultLeaseDuration`, `DefaultRetentionDuration`, `MaxRequestBodySizeBytes`, `MaxResponseBodySizeBytes`, `CommandTimeout`, `HeaderName`) validate eagerly; `IsForbiddenHeader` unconditionally blocks 17 security/hop-by-hop/trace headers (`ForbiddenResponseHeaders`) even after `ResponseHeadersBlocklist.Clear()`.
  - **Impact**: Single-tenant deployments omitting `TenantIdExtractor` receive HTTP `401 Unauthorized` or `InvalidOperationException`, large request bodies return HTTP `413`, and clearing `ResponseHeadersBlocklist` no longer replays `Set-Cookie`/`Authorization`/hop-by-hop headers.
  - **Migration**: Explicitly set `options.AllowEmptyTenant = true` for intentional single-tenant applications, configure `TenantIdExtractor` for multi-tenant apps, handle HTTP `413`, and supply valid option property values.
    ```csharp
    using System;
    using EricksonLopez.Idempotency;
    using Microsoft.Extensions.DependencyInjection;

    // Before: AllowEmptyTenant defaulted to true and ResponseHeadersBlocklist.Clear() disabled all header stripping
    // services.AddAspNetCoreIdempotency(options => options.ResponseHeadersBlocklist.Clear());

    // After: Explicitly opt in to single-tenant Guid.Empty mode if no TenantIdExtractor is configured
    services.AddAspNetCoreIdempotency(static options =>
    {
        options.AllowEmptyTenant = true;
        options.MaxRequestBodySizeBytes = 2 * 1024 * 1024;
    });
    ```

- **BC-015: `IdempotencyEngine` Lease-Loss Exception (`IdempotencyLeaseExpiredException`), Constructor Binary Change (`CP0002`), and Strict AOT Serializer Guard**
  - **Component**: `IdempotencyEngine` (`src/EricksonLopez.Idempotency/IdempotencyEngine.cs:40-81,99`), `SystemTextJsonIdempotencySerializer` (`src/EricksonLopez.Idempotency/SystemTextJsonIdempotencySerializer.cs:61-89`)
  - **Previous State**: When `MarkCompletedAsync` returned `false` (lost fencing token / expired lease) in `ExecuteAsync<TResult>` or `ExecutePipelineAsync`, `IdempotencyEngine` logged and returned the response silently; `IdempotencyEngine` exposed a 5-parameter constructor; `SystemTextJsonIdempotencySerializer` fell back to `DefaultJsonTypeInfoResolver` under `PublishAot=true`.
  - **Current State**: Throws **`IdempotencyLeaseExpiredException`** whenever completion loses the lease fence; replaces the 5-parameter constructor with `(IIdempotencyStore, IIdempotencyPolicy, IIdempotencySerializer, IIdempotencyContextAccessor, ILogger<IdempotencyEngine>, IFallbackCache? = null)` and an 8-parameter overload; `SystemTextJsonIdempotencySerializer` (and `IdempotentEndpointFilter`) throw `NotSupportedException` under `!JsonSerializer.IsReflectionEnabledByDefault` when a type has no registered source-generated `IJsonTypeInfoResolver`.
  - **Impact**: Callers whose handler execution outlasts the lease receive `IdempotencyLeaseExpiredException`, pre-compiled binaries targeting the 5-argument ctor fail with `MissingMethodException`, and Native AOT builds lacking `JsonTypeInfoResolvers` entries fail fast with `NotSupportedException`.
  - **Migration**: Catch `IdempotencyLeaseExpiredException` (or extend lease durations), recompile callers against `3.0.0`, and register `JsonSerializerContext` resolvers via `options.JsonTypeInfoResolvers`.
    ```csharp
    using System;
    using EricksonLopez.Idempotency;
    using Microsoft.Extensions.Logging.Abstractions;

    // Before: Constructed 5-arg IdempotencyEngine and ignored lease loss during MarkCompletedAsync
    // var engine = new IdempotencyEngine(store, policy, serializer, accessor, logger);

    // After: Recompile for optional IFallbackCache parameter and handle IdempotencyLeaseExpiredException
    var engine = new IdempotencyEngine(
        store,
        new DefaultIdempotencyPolicy(new IdempotencyOptions()),
        new SystemTextJsonIdempotencySerializer(),
        new AsyncLocalIdempotencyContextAccessor(),
        NullLogger<IdempotencyEngine>.Instance,
        fallbackCache: null);
    ```

- **BC-016: ASP.NET Core & Mediator Signature, Constraint, Lifetime, and Route-Normalization Shifts**
  - **Component**: `IdempotentAttribute` (`src/EricksonLopez.Idempotency.AspNetCore/IdempotentAttribute.cs:45-75`), `IdempotencyMiddleware` (`src/EricksonLopez.Idempotency.AspNetCore/IdempotencyMiddleware.cs:56`), `IdempotentEndpointFilter` (`src/EricksonLopez.Idempotency.AspNetCore/IdempotentEndpointFilter.cs:45-95`), `IdempotencyPipelineBehavior` (`src/EricksonLopez.Idempotency.Mediator/IdempotencyPipelineBehavior.cs:19-82`), `MediatorServiceCollectionExtensions` (`src/EricksonLopez.Idempotency.Mediator/Extensions/MediatorServiceCollectionExtensions.cs:37`), `ScopeHasher` (`src/EricksonLopez.Idempotency.Abstractions/ScopeHasher.cs:28`)
  - **Previous State**: `IdempotentAttribute` accepted non-positive durations, `IdempotencyMiddleware.InvokeAsync` took 3 parameters and ran on safe methods when an endpoint matched, `IdempotentEndpointFilter` had a 2-arg primary ctor, `IdempotencyPipelineBehavior` constrained `where TRequest : IIdempotentRequest`, had a 3-arg ctor, and registered as `Transient`, and `IdempotentEndpointFilter`/`Middleware` used raw request paths instead of normalized route patterns.
  - **Current State**: `IdempotentAttribute` validates `LeaseDurationSeconds > 0` / `RetentionDurationDays > 0` (`ArgumentOutOfRangeException`) and rejects `retention < lease` (`InvalidOperationException`); `IdempotencyMiddleware.InvokeAsync` takes 8 DI parameters and skips safe HTTP methods (`GET`/`HEAD`/`OPTIONS`/`TRACE`) without `[Idempotent]` opt-in; `IdempotentEndpointFilter` replaces 2-arg ctor with 5-arg `[ActivatorUtilitiesConstructor]` and 7-arg ctor; `IdempotencyPipelineBehavior` drops `where TRequest : IIdempotentRequest` constraint (`where TRequest : notnull`), replaces 3-arg ctor with 4-arg and 7-arg `[ActivatorUtilitiesConstructor]`, and registers as **`Scoped`** (`TryAddScoped`); route template normalization uses `ScopeHasher.Normalize`.
  - **Impact**: Binary/source callers instantiating filters, middleware, or pipeline behaviors with old constructor/method signatures fail with `MissingMethodException`/`CS1729`; generic type references expecting `where TRequest : IIdempotentRequest` observe `where TRequest : notnull`; per-request DI scope sharing changes from `Transient` to `Scoped`.
  - **Migration**: Use DI extensions (`AddAspNetCoreIdempotency`, `AddMediatorIdempotency`), recompile direct instantiations against `3.0.0`, and align scope expectations to normalized route patterns.
    ```csharp
    using EricksonLopez.Idempotency;
    using EricksonLopez.Idempotency.AspNetCore;
    using EricksonLopez.Idempotency.Mediator;
    using Microsoft.Extensions.DependencyInjection;

    // Before: Old 2-arg filter / 3-arg behavior ctors and non-positive attribute bounds
    // new IdempotentEndpointFilter(store, options);
    // new IdempotentAttribute { LeaseDurationSeconds = 0 };

    // After: Register via DI extensions (Scoped pipeline behavior) and use valid attribute durations
    var attr = new IdempotentAttribute { LeaseDurationSeconds = 30, RetentionDurationDays = 7 };
    var services = new ServiceCollection();
    services.AddMediatorIdempotency();
    ```

- **BC-017: Store Constructor Signatures (`commandTimeout` Optional Arg `CP0002`), Case-Sensitive Collations, and Fail-Closed Error Propagation**
  - **Component**: `PostgreSqlIdempotencyStore` (`src/EricksonLopez.Idempotency.PostgreSql/PostgreSqlIdempotencyStore.cs:135-190,354`), `SqlServerIdempotencyStore`, `MySqlIdempotencyStore`, `MariaDbIdempotencyStore`, `OracleIdempotencyStore`, `SqliteIdempotencyStore`, `RedisIdempotencyStore`, `MySqlScripts`, `MariaDbScripts`, `SqlServerScripts`
  - **Previous State**: All 6 relational stores exposed 1-parameter constructors `(connectionSource)` without `commandTimeout`, MySQL/MariaDB used case-insensitive `utf8mb4_unicode_ci` and SQL Server used default database collation, and relational `INSERT` / Redis `EvalAsync` paths swallowed non-duplicate `DbException`s as `InFlightConflict` or `null` misses.
  - **Current State**: Relational store primary constructors add optional `TimeSpan? commandTimeout = null` (`CP0002` binary break); MySQL/MariaDB DDL switches to binary case-sensitive `utf8mb4_bin` and SQL Server DDL to `Latin1_General_100_BIN2`; stores wrap transient SQL deadlocks/timeouts and corrupt Redis payloads in **`IdempotencyTransientException`** while propagating permission, schema, and RLS errors directly instead of returning `InFlightConflict`.
  - **Impact**: Pre-compiled binaries calling 1-arg store constructors fail with `MissingMethodException`; case-variant keys (`"Key"` vs `"key"`) on fresh MySQL/MariaDB/SQL Server schemas are distinct; infrastructure DB faults surface as `IdempotencyTransientException` or provider exceptions rather than silent `409 Conflict`.
  - **Migration**: Recompile against `3.0.0`, handle `IdempotencyTransientException` (HTTP `503` / `IdempotencyErrors.StoreUnavailable`) for transient database outages, and plan collation alignment if migrating existing MySQL/MariaDB/SQL Server tables.
    ```csharp
    using System;
    using EricksonLopez.Idempotency;
    using EricksonLopez.Idempotency.PostgreSql;
    using Npgsql;

    // Before: Binary signature took single connection parameter without commandTimeout and masked DbExceptions
    // var store = new PostgreSqlIdempotencyStore(dataSource); // 1-arg binary ctor in 2.0.0

    // After: Recompile for optional commandTimeout parameter and handle IdempotencyTransientException
    var store = new PostgreSqlIdempotencyStore(dataSource, commandTimeout: TimeSpan.FromSeconds(10));
    ```

### Added

- **Native AOT & Custom Type Resolution (`IdempotencyOptions.JsonTypeInfoResolvers`, `SystemTextJsonIdempotencySerializer.Create`)**:
  - Added `IdempotencyOptions.JsonTypeInfoResolvers` and `ResultJsonTypeInfoResolver` (`EricksonLopez.Idempotency.Result`) so Native AOT applications (`PublishAot=true`) can register application-specific `JsonSerializerContext` resolvers and round-trip `Result`/`Result<T>` values without reflection.
- **Fallback Caching & Store Resilience (`IFallbackCache`, `MemoryFallbackCache`, `StoreResilienceOptions`)**:
  - Added `IFallbackCache`, `FallbackCacheEntry`, `MemoryFallbackCache`, `StoreResilienceOptions`, `StoreFailureMode`, and `IdempotencyTransientException` for degraded-mode resilience when primary storage experiences transient outages.
- **PostgreSQL RLS & SQLite WAL Support (`PostgreSqlStorageOptions`, `IPostgreSqlSessionContext`, `SqliteScripts.EnableWalPragmaScript`)**:
  - Added `PostgreSqlStorageOptions`, `IPostgreSqlSessionContext`, `PostgreSqlSessionContext`, `IPostgreSqlSessionVariablesProvider`, `PostgreSqlSessionVariables`, and `SqliteScripts.EnableWalPragmaScript`.
- **Extended Domain Error & Result Mapping (`EricksonLopez.Idempotency.Result`)**:
  - Added `IdempotencyErrors.StoreUnavailable` and `IdempotencyErrors.InvalidKey`, plus `IdempotencyPipelineOutcome` / `IdempotencyPipelineResult.AsErrorResult<T>` mapping extensions.

### Fixed

- **Relational & Distributed Store Fencing, Clock Authority, and Diagnostics (Reliability & Concurrency Hardening)**:
  - Added optimistic `AND concurrency_version = @ExpectedVersion` guards to `StealLeaseSql` (preventing ABA version skew), `AND status = 1` guards to `MarkCompletedSql`, server-clock projection (`ServerUtcNow`), retention-expiry re-acquisition parity, and unified safe `CleanupBatchSql` predicates protecting active in-flight `Processing` leases across all providers.
  - Removed all 9 orphan bound parameters and `SYS_EXTRACT_UTC` timezone stripping in `OracleIdempotencyStore` (eliminating `ORA-01036`), switched to explicit `OracleDbType.Clob`/`Blob` parameter binding for `> 32 KB` payloads.
  - Fixed RFC 4122 big-endian `UUID` byte hydration in `MariaDbIdempotencyStore`, UTC offset normalization in `SqliteIdempotencyStore.CleanupExpiredRecordsAsync`, composite key delimiter escaping and sub-millisecond TTL clamping in `RedisIdempotencyStore`, and tuple keying plus defensive payload cloning in `InMemoryIdempotencyStore`.
- **Core Engine & ASP.NET Core Concurrency & Security Hardening**:
  - Implemented autonomous `MarkFailedAsync` outside rolled-back domain transactions (`TransactionScopeHelper`), nested `AsyncLocal` context restoration, `[ThreadStatic]` native hash handle elimination, multi-batch `IdempotencyCleanupBackgroundService` draining, `BoundedResponseCaptureStream`, and `StoreResponseBody = false` persistence semantics.
  - Upgraded `System.Security.Cryptography.Pkcs` to `10.0.16` in `SqlServer` and `Oracle` providers to eliminate transitive `GHSA-2fmv-rv2c-59x7` / `GHSA-846f-f764-76mx` vulnerabilities.

## [2.0.0] - 2026-09-24

### Breaking Changes

- **BC-001: Default Response Header Stripping (`SEC-001`)**
  - **Component**: `IdempotencyOptions.ResponseHeadersBlocklist`, `IdempotencyMiddleware`, `IdempotentEndpointFilter` (`src/EricksonLopez.Idempotency.Abstractions/IdempotencyOptions.cs:34`)
  - **Previous State**: In `v1.0.0`, all non-pseudo HTTP response headers were persisted and replayed, including session cookies and authorization tokens.
  - **Current State**: `IdempotencyOptions.ResponseHeadersBlocklist` blocks sensitive HTTP response headers by default (`Set-Cookie`, `Set-Cookie2`, `Authorization`, `Proxy-Authenticate`, `Proxy-Authorization`, `WWW-Authenticate`) and strips them before storage.
  - **Impact**: Clients or services relying on receiving cached `Set-Cookie` or `Authorization` headers on replayed idempotent requests will no longer receive them by default.
  - **Migration**: To restore the `v1.0.0` behavior of persisting all headers, call `options.ResponseHeadersBlocklist.Clear()` inside `services.AddAspNetCoreIdempotency(options => ...)`.
    ```csharp
    // Before: Sensitive headers (Set-Cookie, Authorization) persisted and replayed
    services.AddAspNetCoreIdempotency();

    // After: Sensitive headers stripped by default; clear blocklist if needed
    services.AddAspNetCoreIdempotency(options =>
    {
        options.ResponseHeadersBlocklist.Clear(); // Restores v1.0.0 behavior
    });
    ```

- **BC-002: Uniform Minimal API Metadata & Scope Resolution (`ADR-018`)**
  - **Component**: `IdempotentEndpointFilter` (`src/EricksonLopez.Idempotency.AspNetCore/IdempotentEndpointFilter.cs:48`)
  - **Previous State**: In `v1.0.0`, Minimal API routes attached with `.WithIdempotency()` ignored attached `[Idempotent]` metadata attributes; the scope was hardcoded to `httpContext.Request.Path.Value`, and opt-out via `[Idempotent(Enabled = false)]` was ignored.
  - **Current State**: `IdempotentEndpointFilter` resolves and prioritizes `IdempotentAttribute` metadata (`Scope`, `LeaseDurationSeconds`, `RetentionDurationDays`, `Required`, `Enabled`). If `[Idempotent(Scope = "...")]` is present, the attribute scope takes precedence over the URL path; if `[Idempotent(Enabled = false)]` is present, idempotency is bypassed.
  - **Impact**: Applications that decorated Minimal API endpoints with `.WithMetadata(new IdempotentAttribute { Scope = "custom.scope" })` while running on `v1.0.0` will now resolve `"custom.scope"` instead of the request path.
  - **Migration**: Wait for in-flight requests and retention windows to expire before upgrading, or align attribute `Scope` values with endpoint route paths.
    ```csharp
    // Before: Minimal APIs ignored IdempotentAttribute Scope metadata
    app.MapPost("/orders", () => { })
       .WithIdempotency()
       .WithMetadata(new IdempotentAttribute { Scope = "custom.scope" }); // Ignored

    // After: Custom attribute scope takes precedence over request path
    app.MapPost("/orders", () => { })
       .WithIdempotency()
       .WithMetadata(new IdempotentAttribute { Scope = "custom.scope" });
    ```

- **BC-003: Dynamic Null/Property Suppression in `SystemTextJsonIdempotencySerializer`**
  - **Component**: `SystemTextJsonIdempotencySerializer` (`src/EricksonLopez.Idempotency/SystemTextJsonIdempotencySerializer.cs:52`)
  - **Previous State**: In `v1.0.0`, standard `System.Text.Json` serialization output included all declared properties (e.g., `"error": null` or `"value": null`).
  - **Current State**: A `DefaultJsonTypeInfoResolver` modifier dynamically excludes the `Error` property when `IsSuccess == true` and excludes the `Value` property when `IsFailure == true` on types implementing Result patterns.
  - **Impact**: Downstream consumers, client parsers, or storage queries that expect explicit `null` fields for inactive Result branches will observe those properties omitted.
  - **Migration**: Inject custom `JsonSerializerOptions` into `SystemTextJsonIdempotencySerializer` without the conditional type modifier, or register a custom `IIdempotencySerializer`.
    ```csharp
    // Before: Serialized JSON included explicit null fields (e.g. "error": null)
    // Payload: {"isSuccess":true,"value":"OK","error":null}

    // After: Inactive Result branch properties are omitted dynamically
    // Payload: {"isSuccess":true,"value":"OK"}
    ```

- **BC-004: RFC 9110 400 Bad Request on Malformed Idempotency Keys in Minimal APIs**
  - **Component**: `IdempotentEndpointFilter` (`src/EricksonLopez.Idempotency.AspNetCore/IdempotentEndpointFilter.cs:86`)
  - **Previous State**: In `v1.0.0`, invalid or oversized idempotency keys threw unhandled `ArgumentException` / `ArgumentOutOfRangeException`, resulting in HTTP 500 Internal Server Error.
  - **Current State**: Catches `ArgumentException` and `ArgumentOutOfRangeException` during `IdempotencyKey` instantiation and returns an RFC 9110 HTTP 400 Bad Request Problem Details response (`Results.Problem`).
  - **Impact**: API clients or test suites asserting HTTP 500 on malformed idempotency headers will now receive HTTP 400 Bad Request.
  - **Migration**: Update automated test assertions and client-side error handling to expect HTTP 400 Bad Request for malformed idempotency keys.
    ```csharp
    // Before: Malformed or oversized idempotency key caused unhandled HTTP 500
    // HTTP 500 Internal Server Error

    // After: Returns RFC 9110 HTTP 400 Bad Request Problem Details
    // HTTP 400 Bad Request (application/problem+json)
    ```

### Added

- **Relational Outbox Support for MySQL & MariaDB (`STORE-001`)**:
  - `MySqlIdempotencyStore` and `MariaDbIdempotencyStore` now implement `ITransactionalIdempotencyStore`, exposing `MarkCompletedAsync` and `MarkFailedAsync` overloads accepting `IDbConnection` and `IDbTransaction?`.
  - Added `services.TryAddSingleton<ITransactionalIdempotencyStore>(...)` in `MySqlServiceCollectionExtensions` and `MariaDbServiceCollectionExtensions`.
- **Security & Header Sanitization (`SEC-001`)**:
  - Added `IdempotencyOptions.ResponseHeadersBlocklist` with default case-insensitive blocking of `Set-Cookie`, `Set-Cookie2`, `Authorization`, `Proxy-Authenticate`, `Proxy-Authorization`, and `WWW-Authenticate`.
- **Observability in ASP.NET Core (`OBS-001`)**:
  - Wired full OpenTelemetry metrics emission (`requests`, `replayed`, `duplicates`, `conflicts`, `executions`, `completed`, `failed`, `fingerprint_mismatch`, `duration`) into `IdempotencyMiddleware` and `IdempotentEndpointFilter`.
- **Architecture Decision Record (`ADR-018`)**:
  - Added `docs/adr/adr-018-uniform-endpoint-metadata-resolution.md` documenting uniform endpoint metadata precedence across MVC and Minimal APIs.

### Fixed

- **Concurrency Test Flakiness (`BUG-002`)**:
  - Replaced blocking thread-pool-exhausting `Barrier(60)` with non-blocking async `TaskCompletionSource` in `InMemoryStoreUnitTests`.
- **SQL Server Transaction Abortion (`DB-001`)**:
  - Added defensive `IF NOT EXISTS (SELECT 1 FROM idempotency_records WITH (UPDLOCK, HOLDLOCK) ...)` probe in `SqlServerIdempotencyStore` to prevent ambient transaction doom under `SET XACT_ABORT ON`.
- **Chaos Resilience (`CHAOS-001`)**:
  - Added explicit `cancellationToken.ThrowIfCancellationRequested()` guards across all methods in `InMemoryIdempotencyStore`.

---

## [1.0.0] - 2026-08-29

### Added

- **Core Engine & Abstractions**:
  - `IdempotencyKey` and `IdempotencyScope` value objects with length invariants, ordinal comparison, and convenience factory helpers (`Empty`, `IsEmpty`, `Create(Guid)`, `NewKey()`, `TryParse(string, out IdempotencyKey)`).
  - `IIdempotencyStore` persistence SPI with atomic `TryAcquireAsync`, `MarkCompletedAsync`, `MarkFailedAsync`, and `CleanupExpiredRecordsAsync`.
  - `ITransactionalIdempotencyStore` SPI — extends `IIdempotencyStore` with `MarkCompletedAsync` and `MarkFailedAsync` overloads accepting `IDbConnection`/`IDbTransaction?`, enabling Outbox + Idempotency atomic transactional patterns (ADR-011).
  - `IIdempotencyFingerprintGenerator` SPI — pluggable fingerprint computation strategy with built-in zero-allocation `IdempotencyFingerprintHasher` producing canonical uppercase SHA-256 digests.
  - `IdempotencyEngine` orchestrator with state machine handling, distributed lock fencing tokens, and automatic response replay.
  - `SystemTextJsonIdempotencySerializer` and source-generated `IdempotencyJsonContext` for 100% Native AOT compatibility.
  - Ambient execution context propagation via `AsyncLocalIdempotencyContextAccessor` and `IdempotencyContext`.
  - Native OpenTelemetry instrumentation with `ActivitySource` ("EricksonLopez.Idempotency") and `Meter` ("EricksonLopez.Idempotency") counters/histograms in `IdempotencyDiagnostics`.
  - `IdempotencyOptions` configuration with `CacheOnlySuccessResponses` (default `true`), `Enabled` global kill-switch, and pluggable `TenantIdExtractor` (`Func<object, Guid>?`).
  - `IdempotencyCleanupBackgroundService` — AOT-safe `BackgroundService` for periodic cleanup of expired records using high-performance `[LoggerMessage]`.
  - Multi-target framework support targeting `net8.0`, `net9.0`, and `net10.0`.
  - Strong-name assembly signing enabled across all ecosystem packages.

- **ASP.NET Core Integration (`EricksonLopez.Idempotency.AspNetCore`)**:
  - `IdempotentEndpointFilter` for ASP.NET Core Minimal APIs with `.WithIdempotency()` route extension.
  - `IdempotencyMiddleware` with `[Idempotent]` attribute for MVC and API controller actions.
  - `[Idempotent(Enabled = false)]` — per-endpoint opt-out without removing attribute decoration.
  - `IdempotencyOptionsAspNetCoreExtensions.UseTenantIdExtractor` — fluent extension method for strongly-typed `HttpContext` tenant resolution.
  - Automatic RFC 9110 `application/problem+json` formatting for missing keys (400), in-flight conflicts (409 with `Retry-After`), and payload fingerprint mismatches (409).
  - `AddIdempotencyCleanupService()` DI extension for registering the background cleanup service.

- **Mediator Pipeline Integration (`EricksonLopez.Idempotency.Mediator`)**:
  - `IIdempotentRequest` marker contract exposing `IdempotencyKey` and `TenantId`.
  - `IdempotencyPipelineBehavior<TRequest, TResponse>` for `EricksonLopez.Mediator` — struct-based pipeline behavior providing idempotency guarantees within the mediator pipeline.
  - Multi-tenant CQRS command isolation through composite key matching `(TenantId, Scope, Key)`.

- **Result Monad Integration (`EricksonLopez.Idempotency.Result`)**:
  - `IdempotencyErrors` domain error factories (`InFlightConflict`, `FingerprintMismatch`, `LeaseLost`) for `EricksonLopez.Result`.
  - `IdempotencyResultExtensions.AsErrorResult<T>` extension method.

- **Persistence Providers (Multi-DB SPI Adapters)**:
  - `EricksonLopez.Idempotency.Testing`: In-memory thread-safe `InMemoryIdempotencyStore` supporting `TimeProvider` injection for deterministic unit testing.
  - `EricksonLopez.Idempotency.PostgreSql`: High-performance PostgreSQL persistence using `NpgsqlDataSource`, Dapper, `ON CONFLICT DO NOTHING`, and full `ITransactionalIdempotencyStore` support.
  - `EricksonLopez.Idempotency.SqlServer`: SQL Server persistence provider using SELECT + conditional INSERT with row-level locking, plus full `ITransactionalIdempotencyStore` support.
  - `EricksonLopez.Idempotency.Oracle`: Oracle Database storage provider using `MERGE INTO`, plus full `ITransactionalIdempotencyStore` support.
  - `EricksonLopez.Idempotency.MySql` & `EricksonLopez.Idempotency.MariaDb`: MySQL and MariaDB storage providers using atomic `INSERT IGNORE INTO`.
  - `EricksonLopez.Idempotency.Sqlite`: SQLite storage provider using atomic `INSERT OR IGNORE INTO`.
  - `EricksonLopez.Idempotency.Redis`: Redis storage provider using `StackExchange.Redis` with atomic Lua scripts and source-generated AOT JSON context.

- **Architecture Decision Records**:
  - 17 Architecture Decision Records (ADRs 001–017) in `docs/adr/` documenting design invariants, rejected alternatives, and storage patterns.

- **Showcase & Benchmarks**:
  - Interactive executable Showcase (`EricksonLopez.Idempotency.Showcase`) featuring 11 progressive levels (Levels 00 to 10).
  - BenchmarkDotNet suite (`EricksonLopez.Idempotency.Benchmarks`) evaluating fingerprint hashing throughput, memory footprint, and zero-allocation profiles.

- **Documentation**:
  - Native AOT compatibility matrix with provider-level support table (`docs/aot.md`).
  - `IIdempotencyFingerprintGenerator` customization guide (`docs/fingerprinting.md`).
  - SPI Extension Points guide (`docs/extension-points.md`).
  - Outbox + Idempotency atomic pattern using `ITransactionalIdempotencyStore` (`docs/transaction-integration.md`).
  - Comprehensive cookbook with real-world recipes (`docs/cookbook.md`).

---

<!-- Comparison links -->
[Unreleased]: https://github.com/ericksonlopezf/dotnet-idempotency/compare/v3.0.0...HEAD
[3.0.0]: https://github.com/ericksonlopezf/dotnet-idempotency/compare/v2.0.0...v3.0.0
[2.0.0]: https://github.com/ericksonlopezf/dotnet-idempotency/compare/v1.0.0...v2.0.0
[1.0.0]: https://github.com/ericksonlopezf/dotnet-idempotency/releases/tag/v1.0.0
