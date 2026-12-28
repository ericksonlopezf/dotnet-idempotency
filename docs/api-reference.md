# API Reference: EricksonLopez.Idempotency

<!-- Copyright © Erickson Lopez. MIT License. -->

This reference follows the 12-section Microsoft Learn specification and maps directly to the verified AST inventory in [docs/showcase/api-inventory.md](showcase/api-inventory.md).

---

## `EricksonLopez.Idempotency.IdempotencyKey`

### 1. Signature
```csharp
public readonly record struct IdempotencyKey : IEquatable<IdempotencyKey>, IComparable<IdempotencyKey>, IComparable
{
    public static readonly IdempotencyKey Empty;
    public string Value { get; }
    public bool IsEmpty { get; }
    public IdempotencyKey(string value);
    public static IdempotencyKey Create(string value);
    public static IdempotencyKey Create(Guid identifier);
    public static IdempotencyKey NewKey();
    public static bool TryParse(string? candidate, out IdempotencyKey key);
    public static bool operator <(IdempotencyKey left, IdempotencyKey right);
    public static bool operator <=(IdempotencyKey left, IdempotencyKey right);
    public static bool operator >(IdempotencyKey left, IdempotencyKey right);
    public static bool operator >=(IdempotencyKey left, IdempotencyKey right);
    public static implicit operator string(IdempotencyKey key);
    public static explicit operator IdempotencyKey(string value);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `value` | `string` | Raw idempotency key string supplied by caller. | Non-null, non-whitespace; trimmed length `1..128` UTF-16 chars; zero control chars (`char.IsControl`). | — |
| `identifier` | `Guid` | Deterministic identifier formatted into `"N"` key string. | Must not be `Guid.Empty` (`32` hex chars). | — |
| `candidate` | `string?` | Nullable candidate string for non-throwing `TryParse`. | Returns `false` if null, whitespace, > 128 chars, or contains control chars. | — |
| `key` | `out IdempotencyKey` | Populated parsed `IdempotencyKey` on success. | Set to `default` when `TryParse` returns `false`. | — |

### 3. Returns
Validated `IdempotencyKey` value object (or `bool` for `TryParse` and relational comparison operators).

### 4. Exceptions & Failure Contracts
- `ArgumentException`: Thrown by constructor, `Create(string)`, `Create(Guid.Empty)`, and explicit cast when input is null, whitespace, `Guid.Empty`, or contains ASCII/Unicode control characters.
- `ArgumentOutOfRangeException`: Thrown when trimmed length exceeds 128 characters.
- `TryParse`: Never throws; returns `false` on invalid input.

### 5. Remarks
`IdempotencyKey` is a `readonly record struct` providing value-type allocation efficiency, ordinal comparison, and automatic whitespace trimming. Native AOT safe.

### 6. Basic Example
```csharp
using System;
using EricksonLopez.Idempotency;

var key = new IdempotencyKey("PAY-ORDER-1001");
var random = IdempotencyKey.NewKey();
Console.WriteLine($"{key.Value} / {random.Value}");
```

### 7. Advanced Example
```csharp
using System;
using EricksonLopez.Idempotency;

var correlationId = Guid.NewGuid();
var key = IdempotencyKey.Create(correlationId);
if (IdempotencyKey.TryParse("  REQ-2026-01  ", out var parsed) && parsed < key)
{
    string raw = parsed;
    Console.WriteLine(raw);
}
```

### 8. Best Practices
- Use `IdempotencyKey.TryParse` at untrusted HTTP/message ingress boundaries to return RFC 9110 `400 Bad Request` cleanly.
- Use `IdempotencyKey.Create(Guid)` for deterministic saga step or message ID deduplication.

### 9. Performance Profile
Zero heap allocation for wrapper struct; `Create(Guid)` allocates a single 32-char string via `string.Create`. Ordinal comparison is $O(n)$ with $n \le 128$.

### 10. Common Errors
- Passing `Guid.Empty` to `IdempotencyKey.Create(Guid)` throws `ArgumentException`.
- Passing raw un-trimmed keys > 128 characters after trimming throws `ArgumentOutOfRangeException`.

### 11. When to Use
Every idempotent operation key across HTTP headers, Mediator commands, and worker message handlers.

### 12. When NOT to Use
Do not use `IdempotencyKey` for functional partitions or routes; use `IdempotencyScope` instead.

---

## `EricksonLopez.Idempotency.IdempotencyScope`

### 1. Signature
```csharp
public readonly record struct IdempotencyScope : IEquatable<IdempotencyScope>, IComparable<IdempotencyScope>, IComparable
{
    public static readonly IdempotencyScope Empty;
    public static readonly IdempotencyScope Default;
    public string Value { get; }
    public bool IsEmpty { get; }
    public IdempotencyScope(string value);
    public static IdempotencyScope Create(string value);
    public static IdempotencyScope CreateNormalized(string value);
    public static bool TryParse(string? candidate, out IdempotencyScope scope);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `value` | `string` | Functional partition scope identifier. | Non-null, non-whitespace, no control chars; `1..64` chars for `ctor`/`Create`, `>= 1` for `CreateNormalized`. | — |
| `candidate` | `string?` | Nullable candidate scope string for `TryParse`. | Non-throwing; validates length `1..64` and no control chars. | — |
| `scope` | `out IdempotencyScope` | Resulting scope when `TryParse` returns `true`. | Set to `default` on parse failure. | — |

### 3. Returns
Validated `IdempotencyScope` instance (`<= 64` characters) or `bool` from `TryParse`.

### 4. Exceptions & Failure Contracts
- `ArgumentException`: Thrown when `value` is null, whitespace, or contains control characters.
- `ArgumentOutOfRangeException`: Thrown by constructor/`Create` when `value.Length > 64` (use `CreateNormalized` to hash longer strings deterministically).

### 5. Remarks
Partitions identical client keys across distinct operations (e.g., `"orders"` vs `"payments"`). `ScopeHasher.Normalize` hashes inputs > 64 chars into 64-char lowercase SHA-256 hex using `stackalloc` for <= 512 UTF-8 bytes.

### 6. Basic Example
```csharp
using EricksonLopez.Idempotency;

var scope = IdempotencyScope.Create("orders");
var fallback = IdempotencyScope.Default;
```

### 7. Advanced Example
```csharp
using EricksonLopez.Idempotency;

var normalized = IdempotencyScope.CreateNormalized(
    "enterprise-billing/v2/regions/emea/recurring-settlements/batch-execution");
string direct = ScopeHasher.Normalize(normalized.Value);
```

### 8. Best Practices
- Prefer `IdempotencyScope.CreateNormalized` when deriving scopes from dynamic route templates or closed generic Mediator command type names.

### 9. Performance Profile
Zero heap allocation when input length `<= 64`; zero heap intermediate buffer for SHA-256 hashing up to 512 UTF-8 bytes via `stackalloc`.

### 10. Common Errors
- Passing a 90-character type name directly to `new IdempotencyScope(...)` throws `ArgumentOutOfRangeException`; call `CreateNormalized` instead.

### 11. When to Use
Isolating idempotency namespaces per endpoint, command handler, or background job type.

### 12. When NOT to Use
Do not embed tenant IDs inside `IdempotencyScope`; pass `Guid tenantId` separately to preserve relational composite indexing and RLS isolation.

---

## `EricksonLopez.Idempotency.IdempotencyOptions`

### 1. Signature
```csharp
public sealed class IdempotencyOptions
{
    public bool Enabled { get; set; }
    public bool RequireIdempotencyKey { get; set; }
    public bool AllowEmptyTenant { get; set; }
    public bool EnableSensitiveDataLogging { get; set; }
    public TimeSpan DefaultLeaseDuration { get; set; }
    public TimeSpan DefaultRetentionDuration { get; set; }
    public long MaxRequestBodySizeBytes { get; set; }
    public long MaxResponseBodySizeBytes { get; set; }
    public TimeSpan CommandTimeout { get; set; }
    public string HeaderName { get; set; }
    public bool StoreResponseBody { get; set; }
    public bool CacheOnlySuccessResponses { get; set; }
    public bool UseVersionInvariantGenericRequestScopes { get; set; }
    public Func<object, Guid>? TenantIdExtractor { get; set; }
    public IList<IJsonTypeInfoResolver> JsonTypeInfoResolvers { get; }
    public HashSet<string> ResponseHeadersAllowlist { get; }
    public static readonly HashSet<string> ForbiddenResponseHeaders;
    public HashSet<string> ResponseHeadersBlocklist { get; }
    public StoreResilienceOptions StoreResilience { get; set; }
    public static bool IsForbiddenHeader(string? headerName);
    public bool IsHeaderCacheable(string headerName);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `headerName` | `string?` / `string` | HTTP header name evaluated by `IsForbiddenHeader` or `IsHeaderCacheable`. | Ordinal case-insensitive comparison against 17 immutable `ForbiddenResponseHeaders`, `ResponseHeadersBlocklist`, and `ResponseHeadersAllowlist`. | — |

### 3. Returns
Configured `IdempotencyOptions` state and boolean header safety predicates (`IsForbiddenHeader`, `IsHeaderCacheable`).

### 4. Exceptions & Failure Contracts
- Property setters throw `ArgumentOutOfRangeException` / `ArgumentException` immediately when durations `<= TimeSpan.Zero`, `DefaultRetentionDuration < DefaultLeaseDuration`, body sizes `<= 0`, or `HeaderName` is blank.
- `IdempotencyOptionsValidator` fails startup validation if `ResponseHeadersAllowlist` includes forbidden headers (`Set-Cookie`, `Authorization`, pseudo-headers `:status`, etc.) or invalid `StoreResilienceOptions`.

### 5. Remarks
Default secure posture: `AllowEmptyTenant = false`, `CacheOnlySuccessResponses = true`, `EnableSensitiveDataLogging = false`, `StoreResilience.Mode = StoreFailureMode.FailClosedGraceful`.

### 6. Basic Example
```csharp
using System;
using EricksonLopez.Idempotency;

var options = new IdempotencyOptions
{
    HeaderName = "X-Idempotency-Key",
    RequireIdempotencyKey = true,
    DefaultLeaseDuration = TimeSpan.FromSeconds(45),
    DefaultRetentionDuration = TimeSpan.FromDays(14)
};
```

### 7. Advanced Example
```csharp
using System;
using EricksonLopez.Idempotency;

var options = new IdempotencyOptions
{
    AllowEmptyTenant = false,
    UseVersionInvariantGenericRequestScopes = true,
    StoreResilience = new StoreResilienceOptions
    {
        Mode = StoreFailureMode.FallbackCache,
        MaxFallbackCacheEntries = 5_000
    }
};
options.ResponseHeadersAllowlist.Add("Content-Type");
bool safe = options.IsHeaderCacheable("Content-Type") && !IdempotencyOptions.IsForbiddenHeader("Content-Type");
```

### 8. Best Practices
- Register all application `JsonSerializerContext` and `ResultJsonTypeInfoResolver` instances in `JsonTypeInfoResolvers` for Native AOT.
- Keep `EnableSensitiveDataLogging = false` in production so telemetry masks keys via `IdempotencyDiagnostics.MaskKey`.

### 9. Performance Profile
`IsForbiddenHeader` uses a precomputed `FrozenSet<string>` (`OrdinalIgnoreCase`) for $O(1)$ lock-free lookups.

### 10. Common Errors
- Setting `DefaultRetentionDuration` shorter than `DefaultLeaseDuration` throws `ArgumentException`.
- Adding `"Set-Cookie"` to `ResponseHeadersAllowlist` fails startup validation in `IdempotencyOptionsValidator`.

### 11. When to Use
Configuring DI services via `AddIdempotencyCore`, `AddAspNetCoreIdempotency`, or `AddMediatorIdempotency`.

### 12. When NOT to Use
For PostgreSQL-specific RLS GUC names or Redis key prefixes, use `PostgreSqlStorageOptions` or `RedisIdempotencyOptions`.

---

## `EricksonLopez.Idempotency.IdempotencyEngine`

### 1. Signature
```csharp
public sealed partial class IdempotencyEngine
{
    public IdempotencyEngine(
        IIdempotencyStore store,
        IIdempotencyPolicy policy,
        IIdempotencySerializer serializer,
        IIdempotencyContextAccessor contextAccessor,
        ILogger<IdempotencyEngine> logger,
        IFallbackCache? fallbackCache = null);

    public IdempotencyEngine(
        IIdempotencyStore store,
        IIdempotencyPolicy policy,
        IIdempotencySerializer serializer,
        IIdempotencyContextAccessor contextAccessor,
        ILogger<IdempotencyEngine> logger,
        IFallbackCache? fallbackCache,
        IdempotencyOptions? options,
        TimeProvider? timeProvider = null);

    public Task<IdempotencyPipelineResult> ExecutePipelineAsync(
        Guid tenantId, string scope, IdempotencyKey key, string fingerprint,
        TimeSpan leaseDuration, TimeSpan retentionDuration,
        Func<IdempotencyContext, Task<ExecutionResponse>> executionDelegate,
        CancellationToken cancellationToken = default);

    public Task<TResult> ExecuteAsync<TResult>(
        Guid tenantId, string scope, IdempotencyKey key, string fingerprint,
        Func<CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken = default);

    public static string BuildCompositeCacheKey(Guid tenantId, string scope, string keyValue);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `tenantId` | `Guid` | Tenant partition identifier in composite key. | `Guid.Empty` permitted for single-tenant or engine calls; ASP.NET Core/Mediator reject `Guid.Empty` when `AllowEmptyTenant == false`. | — |
| `scope` | `string` | Operation scope partition. | Non-null, non-whitespace; normalized via `ScopeHasher.Normalize` (`<= 64` chars). | — |
| `key` | `IdempotencyKey` | Validated idempotency key. | `IdempotencyKey.Empty` executes delegate via unkeyed pass-through without store writes. | — |
| `fingerprint` | `string` | Canonical SHA-256 request fingerprint. | 64-char uppercase hex digest from `IdempotencyFingerprintHasher`. | — |
| `leaseDuration` | `TimeSpan` | Effective execution lease TTL. | Must resolve `> TimeSpan.Zero` (falls back to `IIdempotencyPolicy.LeaseDuration` when `<= TimeSpan.Zero`). | Policy default (`30s`) |
| `retentionDuration` | `TimeSpan` | Effective completed record retention TTL. | Must resolve `>= leaseDuration` and `> TimeSpan.Zero` (falls back to `IIdempotencyPolicy.RetentionDuration` when `<= TimeSpan.Zero`). | Policy default (`7d`) |
| `executionDelegate` / `operation` | `Func<...>` | User operation delegate invoked only on lease acquisition. | Non-null (`ArgumentNullException`); `executionDelegate` must not return `null`. | — |
| `cancellationToken` | `CancellationToken` | Cooperative cancellation token. | Cancels `TryAcquireAsync` and delegate execution; `MarkCompletedAsync`/`MarkFailedAsync` use `CancellationToken.None`. | `default` |

### 3. Returns
- `ExecutePipelineAsync`: `Task<IdempotencyPipelineResult>` representing `Executed`, `Replayed`, `InFlightConflict`, `FingerprintMismatch`, or `UncachedFailure`.
- `ExecuteAsync<TResult>`: `Task<TResult>` returning fresh or deserialized cached result.
- `BuildCompositeCacheKey`: Percent-escaped composite key `{tenantId:D}:{escapedScope}:{keyValue}`.

### 4. Exceptions & Failure Contracts
- `ExecutePipelineAsync`: Returns conflict/mismatch via `IdempotencyPipelineResult`; throws `IdempotencyLeaseExpiredException` if `MarkCompletedAsync` fails fencing, `InvalidOperationException` on invalid shared `IDbConnection`, or primary store exceptions when not handled by `StoreFailureMode`.
- `ExecuteAsync<TResult>`: Throws `IdempotencyConflictException`, `IdempotencyFingerprintMismatchException`, or `IdempotencyLeaseExpiredException`.
- Note: `MarkCompletedAsync` and `MarkFailedAsync` use `CancellationToken.None` internally after delegate execution so client disconnects do not lose finalized state.

### 5. Remarks
Thread-safe when dependencies are registered per DI lifetime (engine is `Scoped`, store/policy/serializer/fallback cache are `Singleton`). Native AOT safe.

### 6. Basic Example
```csharp
using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Testing;
using Microsoft.Extensions.Logging.Abstractions;

var engine = new IdempotencyEngine(
    new InMemoryIdempotencyStore(),
    new DefaultIdempotencyPolicy(new IdempotencyOptions()),
    new SystemTextJsonIdempotencySerializer(),
    new AsyncLocalIdempotencyContextAccessor(),
    NullLogger<IdempotencyEngine>.Instance);

var key = new IdempotencyKey("ORD-100");
var fp = IdempotencyFingerprintHasher.Compute("POST", "orders", Guid.Empty.ToString(), null, Encoding.UTF8.GetBytes("{}"));
var orderId = await engine.ExecuteAsync(Guid.Empty, "orders", key, fp, _ => Task.FromResult("ORD-100"));
```

### 7. Advanced Example
```csharp
using System;
using System.Text;
using System.Threading.Tasks;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Testing;
using Microsoft.Extensions.Logging.Abstractions;

var opts = new IdempotencyOptions();
var engine = new IdempotencyEngine(
    new InMemoryIdempotencyStore(),
    new DefaultIdempotencyPolicy(opts),
    SystemTextJsonIdempotencySerializer.Create(opts),
    new AsyncLocalIdempotencyContextAccessor(),
    NullLogger<IdempotencyEngine>.Instance,
    new MemoryFallbackCache(),
    opts,
    TimeProvider.System);

var key = new IdempotencyKey("PIPE-200");
var fp = IdempotencyFingerprintHasher.Compute("POST", "billing", Guid.Empty.ToString(), null, []);
var pipeline = await engine.ExecutePipelineAsync(
    Guid.Empty, "billing", key, fp, TimeSpan.FromSeconds(30), TimeSpan.FromDays(7),
    _ => Task.FromResult(new ExecutionResponse(201, ExecutionResponse.EmptyHeaders, Encoding.UTF8.GetBytes("{}"))));
```

### 8. Best Practices
- Use `ExecutePipelineAsync` when building custom HTTP/gRPC/Result pipelines that prefer non-throwing outcome matching.
- Use `ExecuteAsync<TResult>` in workers and Mediator behaviors where exceptions signal retry/conflict boundaries.

### 9. Performance Profile
Single `TryAcquireAsync` + single `MarkCompletedAsync` roundtrip on cold execution; single `TryAcquireAsync` on replay. Emits zero-allocation `Stopwatch.GetTimestamp()` telemetry.

### 10. Common Errors
- Returning `HandledTransactionally = true` without committing or calling `MarkCompletedAsync` inside the delegate leaves the record stuck in `Processing` until lease expiry.

### 11. When to Use
Direct orchestration of idempotent business operations, background consumers, or custom protocol adapters.

### 12. When NOT to Use
For ASP.NET Core endpoints or Mediator commands, prefer `.WithIdempotency()`, `UseIdempotency()`, or `IdempotencyPipelineBehavior` instead of calling the engine manually.

---

## `EricksonLopez.Idempotency.IdempotencyFingerprintHasher`

### 1. Signature
```csharp
public sealed class IdempotencyFingerprintHasher : IIdempotencyFingerprintGenerator
{
    public static string Compute(
        string operationName,
        string scope,
        string tenantId,
        string? authenticatedSubject,
        ReadOnlySpan<byte> payloadBytes);

    public string GenerateFingerprint(
        string operationName,
        string scope,
        string tenantId,
        string? authenticatedSubject,
        ReadOnlySpan<byte> payloadBytes);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `operationName` | `string` | Logical operation or HTTP method + resolved route descriptor. | `null` framed as `-1` length prefix; otherwise UTF-8 byte count LP32-prefixed. | — |
| `scope` | `string` | Normalized functional scope. | `null` framed as `-1` length prefix; otherwise UTF-8 byte count LP32-prefixed. | — |
| `tenantId` | `string` | String tenant identifier. | `null` framed as `-1` length prefix; distinct from `string.Empty` (`0`). | — |
| `authenticatedSubject` | `string?` | Optional authenticated user/subject ID. | `null` is framed distinctly (`len = -1`) from `""` (`len = 0`). | — |
| `payloadBytes` | `ReadOnlySpan<byte>` | Raw canonical request payload bytes. | Prefixed by 4-byte little-endian `payloadBytes.Length`. | — |

### 3. Returns
64-character uppercase hexadecimal SHA-256 digest (`string`).

### 4. Exceptions & Failure Contracts
Never throws on valid spans; uses `checked` arithmetic on total buffer size.

### 5. Remarks
Uses 4-byte little-endian length-prefix framing (`[len][bytes]`) for every component, eliminating delimiter collision attacks (`"A:B"+"C"` vs `"A"+"B:C"`).

### 6. Basic Example
```csharp
using System.Text;
using EricksonLopez.Idempotency;

var fp = IdempotencyFingerprintHasher.Compute(
    "POST", "payments", "tenant-1", "user-9", Encoding.UTF8.GetBytes("{\"amount\":50}"));
```

### 7. Advanced Example
```csharp
using System;
using System.Text;
using EricksonLopez.Idempotency;

IIdempotencyFingerprintGenerator hasher = new IdempotencyFingerprintHasher();
var bytes = Encoding.UTF8.GetBytes("{\"items\":[1,2,3]}");
var digest = hasher.GenerateFingerprint("POST /orders?v=2", "orders", Guid.Empty.ToString(), null, bytes);
```

### 8. Best Practices
- Canonicalize JSON or omit volatile timestamps before hashing payloads if clients retry with re-serialized JSON.

### 9. Performance Profile
`stackalloc` buffer up to `1024` framed bytes (zero intermediate heap allocation); `ArrayPool<byte>.Shared` rent/return for larger payloads.

### 10. Common Errors
- Passing `DateTimeOffset.UtcNow` or random correlation IDs inside `payloadBytes` causes `IdempotencyFingerprintMismatchException` on client retries.

### 11. When to Use
All standard SHA-256 request fingerprinting scenarios.

### 12. When NOT to Use
If you require keyed HMAC-SHA256 or selective JSON field hashing, implement a custom `IIdempotencyFingerprintGenerator`.

---

## `EricksonLopez.Idempotency.IIdempotencyStore` & `ITransactionalIdempotencyStore`

### 1. Signature
```csharp
public interface IIdempotencyStore
{
    Task<IdempotencyClaimResult> TryAcquireAsync(
        Guid tenantId, string scope, IdempotencyKey key, string fingerprint,
        TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default);

    Task<bool> MarkCompletedAsync(
        Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion,
        int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody,
        TimeSpan retentionDuration, CancellationToken cancellationToken = default);

    Task<bool> MarkFailedAsync(
        Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion,
        CancellationToken cancellationToken = default);

    Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default);
}

public interface ITransactionalIdempotencyStore : IIdempotencyStore
{
    Task<IdempotencyClaimResult> TryAcquireAsync(
        Guid tenantId, string scope, IdempotencyKey key, string fingerprint,
        TimeSpan leaseDuration, TimeSpan retentionDuration,
        IDbConnection connection, IDbTransaction? transaction, CancellationToken cancellationToken = default);

    Task<bool> MarkCompletedAsync(
        Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion,
        int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody,
        TimeSpan retentionDuration, IDbConnection connection, IDbTransaction? transaction,
        CancellationToken cancellationToken = default);

    Task<bool> MarkFailedAsync(
        Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion,
        IDbConnection connection, IDbTransaction? transaction, CancellationToken cancellationToken = default);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `tenantId` | `Guid` | Composite primary key tenant partition. | Partitions key uniqueness at storage level. | — |
| `scope` | `string` | Normalized operation scope. | Non-whitespace (`<= 64` chars). | — |
| `key` | `IdempotencyKey` | Validated idempotency key. | Trimmed `1..128` chars. | — |
| `fingerprint` | `string` | 64-char SHA-256 hex fingerprint. | Compared against stored fingerprint to detect key reuse tampering. | — |
| `leaseDuration` / `retentionDuration` | `TimeSpan` | Lease acquisition and completed record retention TTLs. | Positive durations enforced by engine/store. | — |
| `ownerToken` | `Guid` | Ownership fencing token issued by `TryAcquireAsync`. | Must match stored `owner_token` for `MarkCompletedAsync` / `MarkFailedAsync`. | — |
| `concurrencyVersion` | `int` | Monotonic version token issued by `TryAcquireAsync`. | Must match stored `concurrency_version` (`status == 1`) in CAS `UPDATE`. | — |
| `statusCode` / `headers` / `responseBody` | `int` / `IReadOnlyDictionary<string, string[]>` / `ReadOnlyMemory<byte>` | Cached response status, headers, and serialized payload. | Stored atomically upon `MarkCompletedAsync`. | — |
| `connection` | `IDbConnection` | Open ADO.NET connection for transactional store methods. | Must not be `null` (`ArgumentNullException`) and `State == ConnectionState.Open` (`InvalidOperationException`). | — |
| `transaction` | `IDbTransaction?` | Optional active transaction on `connection`. | If non-null, must belong to `connection` (`InvalidOperationException`). | — |
| `utcNow` / `batchSize` | `DateTimeOffset` / `int` | Expiration cutoff and maximum rows purged per batch. | Used by `CleanupExpiredRecordsAsync`. | — |
| `cancellationToken` | `CancellationToken` | Cooperative cancellation token. | Cancels pending DB/Redis operations. | `default` |

### 3. Returns
- `TryAcquireAsync`: `IdempotencyClaimResult` (`Status`, `OwnerToken`, `ConcurrencyVersion`, `CachedResponse`, `ExistingFingerprint`).
- `MarkCompletedAsync` / `MarkFailedAsync`: `true` if fencing tokens and `status == Processing` matched; `false` otherwise.
- `CleanupExpiredRecordsAsync`: Number of expired rows purged (`0` on Redis where TTL eviction is automatic).

### 4. Exceptions & Failure Contracts
- Throws `ArgumentNullException` / `InvalidOperationException` if `connection` is null or not `ConnectionState.Open`.
- Throws `IdempotencyTransientException` (or provider `DbException`) on infrastructure faults rather than masking outages as `InFlightConflict`.

### 5. Remarks
Implemented by `PostgreSqlIdempotencyStore`, `SqlServerIdempotencyStore`, `MySqlIdempotencyStore`, `MariaDbIdempotencyStore`, `OracleIdempotencyStore`, `SqliteIdempotencyStore` (`ITransactionalIdempotencyStore`), and `RedisIdempotencyStore` / `InMemoryIdempotencyStore` (`IIdempotencyStore`).

### 6. Basic Example
```csharp
using System;
using System.Threading.Tasks;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Testing;

IIdempotencyStore store = new InMemoryIdempotencyStore();
var key = new IdempotencyKey("STORE-1");
var claim = await store.TryAcquireAsync(Guid.Empty, "demo", key, "FP", TimeSpan.FromSeconds(30), TimeSpan.FromDays(1));
if (claim.IsAcquired)
{
    await store.MarkCompletedAsync(Guid.Empty, "demo", key, claim.OwnerToken!.Value, claim.ConcurrencyVersion!.Value,
        200, ExecutionResponse.EmptyHeaders, ReadOnlyMemory<byte>.Empty, TimeSpan.FromDays(1));
}
```

### 7. Advanced Example
```csharp
using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Exceptions;

public static class TxHelper
{
    public static async Task CompleteAtomicallyAsync(
        ITransactionalIdempotencyStore txStore, Guid tenantId, string scope, IdempotencyKey key,
        Guid ownerToken, int version, byte[] payload, IDbConnection conn, IDbTransaction tx, CancellationToken ct)
    {
        bool ok = await txStore.MarkCompletedAsync(
            tenantId, scope, key, ownerToken, version, 200, ExecutionResponse.EmptyHeaders,
            payload, TimeSpan.FromDays(7), conn, tx, ct);
        if (!ok)
        {
            throw new IdempotencyLeaseExpiredException(key.Value);
        }
    }
}
```

### 8. Best Practices
- Always check the `bool` return value of `MarkCompletedAsync` and roll back the domain transaction when `false`.

### 9. Performance Profile
Single atomic `INSERT ... ON CONFLICT` / Lua script on cold miss; single `SELECT` on replay.

### 10. Common Errors
- Ignoring a `false` return from `MarkCompletedAsync` allows zombie workers to commit stale side effects.

### 11. When to Use
Implementing custom storage backends or coordinating domain + outbox + idempotency transactions.

### 12. When NOT to Use
Prefer `IdempotencyEngine` for general application orchestration instead of driving `IIdempotencyStore` manually.

---

## `EricksonLopez.Idempotency.MemoryFallbackCache` (`IFallbackCache`)

### 1. Signature
```csharp
public interface IFallbackCache
{
    bool TryGet(string key, [NotNullWhen(true)] out FallbackCacheEntry? entry);
    void Set(string key, FallbackCacheEntry entry, TimeSpan retentionDuration);
    bool TryAcquire(string key, string fingerprint, TimeSpan leaseDuration, out Guid ownerToken);
    void Release(string key, Guid ownerToken);
    void Remove(string key);
    void Clear();
}

public sealed class MemoryFallbackCache : IFallbackCache
{
    public MemoryFallbackCache(TimeProvider? timeProvider = null, int maxCapacity = 10_000);
    public MemoryFallbackCache(IOptions<IdempotencyOptions> options, TimeProvider? timeProvider = null);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `key` | `string` | Composite cache key (`IdempotencyEngine.BuildCompositeCacheKey`). | `TryGet`, `Set`, `TryAcquire` throw `ArgumentNullException`/`ArgumentException` on null/whitespace; `Release`/`Remove` ignore null/whitespace. | — |
| `entry` | `FallbackCacheEntry` | Cached entry containing fingerprint, status, headers, body, and timestamps. | Must not be `null` in `Set` (`ArgumentNullException`). | — |
| `retentionDuration` / `leaseDuration` | `TimeSpan` | TTLs for cached entry retention or fallback in-flight lease. | Values `<= TimeSpan.Zero` fall back to `24h` retention / `30s` lease. | — |
| `fingerprint` | `string` | Request SHA-256 fingerprint stored with fallback lease. | Passed to `TryAcquire`. | — |
| `ownerToken` | `out Guid` / `Guid` | Lease ownership token generated by `TryAcquire` or matched by `Release`. | `Release` ignores `Guid.Empty`. | — |
| `timeProvider` | `TimeProvider?` | Optional clock provider for deterministic TTL checks. | Falls back to `TimeProvider.System` when `null`. | `null` |
| `maxCapacity` | `int` | Maximum entry count before bounded 10% eviction. | Values `<= 0` default to `10_000`. | `10_000` |
| `options` | `IOptions<IdempotencyOptions>` | Configured options supplying `StoreResilience.MaxFallbackCacheEntries`. | Reads `MaxFallbackCacheEntries` or defaults to `10_000`. | — |

### 3. Returns
`bool` for `TryGet`/`TryAcquire` with `out` entry/owner token; `void` for `Set`, `Release`, `Remove`, and `Clear`.

### 4. Exceptions & Failure Contracts
Throws `ArgumentException` on null/whitespace `key` in `TryGet`, `Set`, `TryAcquire`; `Release` and `Remove` safely ignore null/empty keys.

### 5. Remarks
Uses `ConcurrentDictionary` + `System.Threading.Lock` + bounded min-heap (`PriorityQueue<string, long>`) evicting oldest 10% entries without touching the Large Object Heap.

### 6. Basic Example
```csharp
using System;
using EricksonLopez.Idempotency;

IFallbackCache cache = new MemoryFallbackCache();
string key = IdempotencyEngine.BuildCompositeCacheKey(Guid.Empty, "orders", "K-1");
cache.Set(key, new FallbackCacheEntry("FP", 200, ExecutionResponse.EmptyHeaders, ReadOnlyMemory<byte>.Empty,
    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1)), TimeSpan.FromHours(1));
bool hit = cache.TryGet(key, out var entry);
```

### 7. Advanced Example
```csharp
using System;
using EricksonLopez.Idempotency;

var cache = new MemoryFallbackCache(TimeProvider.System, maxCapacity: 2048);
if (cache.TryAcquire("tenant:scope:key", "FP", TimeSpan.FromSeconds(15), out var token))
{
    try { /* perform fallback work */ }
    finally { cache.Release("tenant:scope:key", token); }
}
```

### 8. Best Practices
- Share a deterministic `TimeProvider` between `MemoryFallbackCache` and `IdempotencyEngine` in tests.

### 9. Performance Profile
$O(1)$ lock-free reads in `TryGet`; bounded $O(n \log k)$ eviction only when `_entries.Count >= _maxCapacity`.

### 10. Common Errors
- Using unescaped colon concatenation instead of `IdempotencyEngine.BuildCompositeCacheKey` can collide across scopes containing `':'`.

### 11. When to Use
Resilient per-instance replay buffer when the primary database or Redis store experiences transient downtime.

### 12. When NOT to Use
Do not use `MemoryFallbackCache` as a primary distributed store across multiple instances; use PostgreSQL, SQL Server, or Redis.

---

## `EricksonLopez.Idempotency.SystemTextJsonIdempotencySerializer` & `IdempotencyJsonContext`

### 1. Signature
```csharp
public sealed class SystemTextJsonIdempotencySerializer : IIdempotencySerializer
{
    public JsonSerializerOptions SerializerOptions { get; }
    public SystemTextJsonIdempotencySerializer();
    public SystemTextJsonIdempotencySerializer(JsonSerializerOptions options);
    public static SystemTextJsonIdempotencySerializer Create(IdempotencyOptions? idempotencyOptions);
    public byte[] Serialize<T>(T value);
    public T? Deserialize<T>(ReadOnlyMemory<byte> bytes);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `options` | `JsonSerializerOptions` | Custom `System.Text.Json` options instance. | Must not be `null` (`ArgumentNullException`). | — |
| `idempotencyOptions` | `IdempotencyOptions?` | Options supplying `JsonTypeInfoResolvers` for AOT chains. | Safe when `null` (chains `IdempotencyJsonContext.Default` only under AOT). | — |
| `value` | `T` | Payload instance to serialize to UTF-8 JSON bytes. | Under Native AOT (`!IsReflectionEnabledByDefault`), `T` must be resolvable via registered `IJsonTypeInfoResolver`. | — |
| `bytes` | `ReadOnlyMemory<byte>` | UTF-8 JSON bytes to deserialize into `T?`. | Under Native AOT, `T` must have registered `JsonTypeInfo<T>`. | — |

### 3. Returns
`byte[]` UTF-8 JSON payload from `Serialize<T>`, `T?` from `Deserialize<T>`, and configured instance from `Create`.

### 4. Exceptions & Failure Contracts
- Throws `ArgumentNullException` if `options` constructor receives `null`.
- Throws `NotSupportedException` when `JsonSerializer.IsReflectionEnabledByDefault` is `false` (Native AOT) and `T` lacks a registered `IJsonTypeInfoResolver`.

### 5. Remarks
Always chains `IdempotencyJsonContext.Default` first, then user `JsonTypeInfoResolvers`, and only falls back to reflection when `JsonSerializer.IsReflectionEnabledByDefault == true`.

### 6. Basic Example
```csharp
using EricksonLopez.Idempotency;

var serializer = new SystemTextJsonIdempotencySerializer();
byte[] json = serializer.Serialize("hello");
string? restored = serializer.Deserialize<string>(json);
```

### 7. Advanced Example
```csharp
using System.Text.Json.Serialization;
using EricksonLopez.Idempotency;

[JsonSerializable(typeof(SampleDto))]
internal sealed partial class SampleJsonContext : JsonSerializerContext { }
public sealed record SampleDto(string Id);

public static class SerializerDemo
{
    public static SampleDto? RoundTrip()
    {
        var opts = new IdempotencyOptions();
        opts.JsonTypeInfoResolvers.Add(SampleJsonContext.Default);
        var serializer = SystemTextJsonIdempotencySerializer.Create(opts);
        return serializer.Deserialize<SampleDto>(serializer.Serialize(new SampleDto("A1")));
    }
}
```

### 8. Best Practices
- Always construct via `SystemTextJsonIdempotencySerializer.Create(options)` in AOT-enabled hosts.

### 9. Performance Profile
Zero runtime reflection when `JsonTypeInfo<T>` is provided by source generation.

### 10. Common Errors
- Omitting application DTOs from `IdempotencyOptions.JsonTypeInfoResolvers` triggers `NotSupportedException` in `PublishAot=true` builds.

### 11. When to Use
Default serialization across `IdempotencyEngine`, `IdempotencyPipelineBehavior`, and `IdempotentEndpointFilter`.

### 12. When NOT to Use
Implement a custom `IIdempotencySerializer` if storing binary Protobuf or MessagePack payloads.

---

## `EricksonLopez.Idempotency.IdempotencyDiagnostics`

### 1. Signature
```csharp
public static partial class IdempotencyDiagnostics
{
    public const string ServiceName = "EricksonLopez.Idempotency";
    public const string ServiceVersion = "3.0.0";
    public static readonly ActivitySource ActivitySource;
    public static readonly Meter Meter;
    public static string SanitizeScope(string? scope);
    public static string MaskKey(string? key);
    public static void RecordRequest(string scope);
    public static void RecordDuplicate(string scope);
    public static void RecordReplayed(string scope);
    public static void RecordConflict(string scope);
    public static void RecordExecution(string scope);
    public static void RecordCompleted(string scope);
    public static void RecordFailed(string scope);
    public static void RecordFingerprintMismatch(string scope);
    public static void RecordStoreOutage(string scope);
    public static void RecordLeaseLoss(string scope);
    public static void RecordDuration(double milliseconds, string scope);
    public static void RecordStorageLatency(double milliseconds, string operation);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `scope` | `string?` / `string` | Operation scope tag. | `SanitizeScope` replaces GUIDs, 32-hex IDs, ULIDs, ObjectIds, and numeric path segments with `{id}`, strips query strings, and truncates to `128` chars (`null`/whitespace -> `"/"`). | — |
| `key` | `string?` | Raw idempotency key for log/span display. | `MaskKey` preserves first 2 and last 2 Unicode scalar `Rune`s with `"****"` (`null`/empty -> `""`; `<= 4` runes -> all `'*'`). | — |
| `milliseconds` | `double` | Elapsed operation or storage duration in milliseconds. | Recorded only when the corresponding `Histogram` `.Enabled` is `true`. | — |
| `operation` | `string` | Storage interaction name (e.g., `TryAcquire`, `MarkCompleted`). | Mapped to normalized `storage.operation` tag (`try_acquire`, `mark_completed`, `mark_failed`, `purge_expired`). | — |

### 3. Returns
Sanitized/masked strings (`SanitizeScope`, `MaskKey`) and `void` OpenTelemetry metric recordings.

### 4. Exceptions & Failure Contracts
Never throws on null/empty inputs (`SanitizeScope(null)` returns `"/"`; `MaskKey(null)` returns `string.Empty`).

### 5. Remarks
Guards every counter/histogram write with `.Enabled` checks so unsubscribed meters pay near-zero overhead.

### 6. Basic Example
```csharp
using EricksonLopez.Idempotency;

string masked = IdempotencyDiagnostics.MaskKey("PAY-SECRET-9988");
string safeScope = IdempotencyDiagnostics.SanitizeScope("/api/v1/orders/12345");
```

### 7. Advanced Example
```csharp
using EricksonLopez.Idempotency;

IdempotencyDiagnostics.RecordRequest("/api/v1/payments");
IdempotencyDiagnostics.RecordStorageLatency(1.8, "TryAcquire");
IdempotencyDiagnostics.RecordDuration(14.2, "/api/v1/payments");
```

### 8. Best Practices
- Subscribe via `IdempotencyDiagnostics.ServiceName` in OpenTelemetry `AddSource` and `AddMeter`.

### 9. Performance Profile
Zero-allocation `[GeneratedRegex]` sanitization and BMP fast-path key masking; zero tag allocation when meter listeners are absent.

### 10. Common Errors
- Passing dynamic customer IDs into custom metric tags outside `SanitizeScope` causes metric cardinality explosion.

### 11. When to Use
Built-in OpenTelemetry instrumentation and custom adapter diagnostics.

### 12. When NOT to Use
Do not use `MaskKey` output as a storage key; masked keys are strictly for telemetry display.

---

## `EricksonLopez.Idempotency.ServiceCollectionExtensions`

### 1. Signature
```csharp
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddIdempotencyCore(
        this IServiceCollection services,
        Action<IdempotencyOptions>? configure = null);

    public static IServiceCollection AddIdempotencyCleanupService(
        this IServiceCollection services,
        Action<IdempotencyCleanupOptions>? configure = null);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `services` | `IServiceCollection` | DI service collection to populate. | Must not be `null` (`ArgumentNullException`). | — |
| `configure` | `Action<IdempotencyOptions>?` / `Action<IdempotencyCleanupOptions>?` | Optional configuration delegate. | `AddIdempotencyCore` eagerly invokes `configure` at registration to fail fast on invalid option bounds. | `null` |

### 3. Returns
The same `IServiceCollection` instance for fluent chaining.

### 4. Exceptions & Failure Contracts
Throws `ArgumentNullException` if `services` is `null`; eagerly throws option validation exceptions if `configure` sets invalid bounds.

### 5. Remarks
`AddIdempotencyCore` registers `IValidateOptions<IdempotencyOptions>`, `IdempotencyOptions`, `IIdempotencyPolicy`, `IIdempotencyFingerprintGenerator`, `IIdempotencySerializer`, `IIdempotencyContextAccessor`, `IFallbackCache`, and scoped `IdempotencyEngine` via `TryAdd*`.

### 6. Basic Example
```csharp
using EricksonLopez.Idempotency;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddIdempotencyCore();
```

### 7. Advanced Example
```csharp
using System;
using EricksonLopez.Idempotency;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddIdempotencyCore(o => o.DefaultLeaseDuration = TimeSpan.FromSeconds(45));
services.AddIdempotencyCleanupService(c =>
{
    c.Interval = TimeSpan.FromHours(1);
    c.BatchSize = 500;
    c.MaxBatchesPerCycle = 25;
});
```

### 8. Best Practices
- Register custom `IIdempotencyStore` and optional custom SPIs (`IIdempotencyPolicy`, `IIdempotencySerializer`) cleanly alongside `AddIdempotencyCore`.

### 9. Performance Profile
One-time startup DI registration cost; zero runtime reflection.

### 10. Common Errors
- Registering `AddIdempotencyCleanupService` without registering an `IIdempotencyStore` fails when the background worker resolves `IIdempotencyStore`.

### 11. When to Use
Every host or service using `EricksonLopez.Idempotency`.

### 12. When NOT to Use
When using ASP.NET Core or Mediator, `AddAspNetCoreIdempotency` and `AddMediatorIdempotency` call `AddIdempotencyCore` automatically.

---

## `EricksonLopez.Idempotency.AspNetCore` (`AspNetCoreServiceCollectionExtensions`, `IdempotencyOptionsAspNetCoreExtensions`, `IdempotencyMiddleware`, `IdempotentEndpointFilter`, `IdempotentAttribute`)

### 1. Signature
```csharp
public static class AspNetCoreServiceCollectionExtensions
{
    public static IServiceCollection AddAspNetCoreIdempotency(this IServiceCollection services, Action<IdempotencyOptions>? configure = null);
    public static IApplicationBuilder UseIdempotency(this IApplicationBuilder app);
    public static RouteHandlerBuilder WithIdempotency(this RouteHandlerBuilder builder);
    public static RouteGroupBuilder WithIdempotency(this RouteGroupBuilder builder);
}

public static class IdempotencyOptionsAspNetCoreExtensions
{
    public static IdempotencyOptions UseTenantIdExtractor(this IdempotencyOptions options, Func<HttpContext, Guid> extractor);
}

[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false, Inherited = true)]
public sealed class IdempotentAttribute : Attribute
{
    public string? Scope { get; set; }
    public bool Required { get; set; } = true;
    public int LeaseDurationSeconds { get; set; }
    public int RetentionDurationDays { get; set; }
    public bool Enabled { get; set; } = true;
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `services` | `IServiceCollection` | ASP.NET Core DI container. | Must not be `null` (`ArgumentNullException`). | — |
| `configure` | `Action<IdempotencyOptions>?` | Optional core idempotency options delegate. | Passed through to `AddIdempotencyCore`. | `null` |
| `app` | `IApplicationBuilder` | Middleware pipeline builder. | Must not be `null` (`ArgumentNullException`); place after `UseAuthentication()` / `UseAuthorization()`. | — |
| `builder` | `RouteHandlerBuilder` / `RouteGroupBuilder` | Minimal API route or group builder. | Must not be `null` (`ArgumentNullException`). | — |
| `options` | `IdempotencyOptions` | Options instance extended by `UseTenantIdExtractor`. | Must not be `null` (`ArgumentNullException`). | — |
| `extractor` | `Func<HttpContext, Guid>` | Typed delegate resolving tenant ID from `HttpContext`. | Must not be `null` (`ArgumentNullException`). | — |

### 3. Returns
Fluent builder / options instance (`IServiceCollection`, `IApplicationBuilder`, `RouteHandlerBuilder`, `RouteGroupBuilder`, `IdempotencyOptions`).

### 4. Exceptions & Failure Contracts
- Throws `ArgumentNullException` on null builders or extractor.
- HTTP responses emit RFC 9110 `application/problem+json` for `400` (missing/invalid key), `401` (unresolved tenant when `AllowEmptyTenant == false`), `409` (in-flight conflict or fingerprint mismatch), `413` (oversized request body), and `503` (store outage).

### 5. Remarks
Includes ambient `HttpContext.Items` re-entrancy guard preventing double lease acquisition if both `UseIdempotency()` and `.WithIdempotency()` execute on the same request. Safe HTTP methods (`GET`, `HEAD`, `OPTIONS`, `TRACE`) bypass global middleware unless decorated with `[Idempotent]`.

### 6. Basic Example
```csharp
using EricksonLopez.Idempotency.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

var builder = WebApplication.CreateBuilder();
builder.Services.AddAspNetCoreIdempotency();
```

### 7. Advanced Example
```csharp
using System;
using EricksonLopez.Idempotency.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

var builder = WebApplication.CreateBuilder();
builder.Services.AddAspNetCoreIdempotency(opts =>
{
    opts.UseTenantIdExtractor(ctx =>
        Guid.TryParse(ctx.User.FindFirst("tenant_id")?.Value, out var tid) ? tid : Guid.Empty);
});
var app = builder.Build();
app.UseIdempotency();
app.MapGroup("/api/v1/payments").WithIdempotency()
   .MapPost("/charge", () => Results.Ok())
   .WithMetadata(new IdempotentAttribute { Scope = "payments.charge", LeaseDurationSeconds = 45 });
```

### 8. Best Practices
- Call `app.UseIdempotency()` after `UseAuthentication()` and `UseAuthorization()` so `HttpContext.User` claims are available.

### 9. Performance Profile
`BoundedResponseCaptureStream` enforces `MaxResponseBodySizeBytes` streaming overflow directly to the network socket to prevent LOH exhaustion.

### 10. Common Errors
- Setting `RetentionDurationDays` shorter than `LeaseDurationSeconds` throws `InvalidOperationException` at request time.

### 11. When to Use
Any ASP.NET Core Minimal API or MVC controller endpoint requiring HTTP-level deduplication and response replay.

### 12. When NOT to Use
For non-HTTP queue consumers or internal CQRS handlers, use `IdempotencyPipelineBehavior` or `IdempotencyEngine` directly.

---

## `EricksonLopez.Idempotency.Mediator` (`MediatorServiceCollectionExtensions`, `IIdempotentRequest`, `IdempotencyPipelineBehavior<TRequest, TResponse>`)

### 1. Signature
```csharp
public static class MediatorServiceCollectionExtensions
{
    public static IServiceCollection AddMediatorIdempotency(this IServiceCollection services);
    public static IServiceCollection AddMediatorIdempotency(this IServiceCollection services, Action<IdempotencyOptions>? configure);
}

public interface IIdempotentRequest
{
    IdempotencyKey IdempotencyKey { get; }
    Guid TenantId { get; }
    string? AuthenticatedSubject => null;
    string? Scope => null;
}

public sealed class IdempotencyPipelineBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
{
    public IdempotencyPipelineBehavior(
        IdempotencyEngine engine,
        IIdempotencySerializer serializer,
        IIdempotencyFingerprintGenerator? fingerprintGenerator = null,
        IIdempotencyStore? store = null,
        IIdempotencyPolicy? policy = null,
        IIdempotencyContextAccessor? contextAccessor = null,
        IOptions<IdempotencyOptions>? optionsAccessor = null);

    public IdempotencyPipelineBehavior(
        IIdempotencyStore store,
        IIdempotencySerializer serializer,
        IIdempotencyPolicy policy,
        IIdempotencyContextAccessor? contextAccessor = null);

    public ValueTask<TResponse> Handle<TNext>(TRequest request, TNext next, CancellationToken cancellationToken)
        where TNext : struct, INext<TResponse>;
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `services` | `IServiceCollection` | DI container for Mediator behavior registration. | Must not be `null` (`ArgumentNullException`). | — |
| `configure` | `Action<IdempotencyOptions>?` | Optional core options delegate. | Forwarded to `AddIdempotencyCore`. | `null` |
| `request` | `TRequest` | Incoming Mediator request (`where TRequest : notnull`). | Enforces idempotency only when `request is IIdempotentRequest` with `!IdempotencyKey.IsEmpty`. | — |
| `next` | `TNext` | Struct-constrained `INext<TResponse>` continuation. | Zero-allocation value-type continuation in `EricksonLopez.Mediator`. | — |
| `cancellationToken` | `CancellationToken` | Cooperative cancellation token. | Cancels engine acquisition and handler execution. | — |

### 3. Returns
`IServiceCollection` from DI extensions; `ValueTask<TResponse>` from `Handle<TNext>`.

### 4. Exceptions & Failure Contracts
- Throws `InvalidOperationException` if `TenantId == Guid.Empty` while `AllowEmptyTenant == false`.
- Propagates `IdempotencyConflictException`, `IdempotencyFingerprintMismatchException`, and `IdempotencyLeaseExpiredException` from `IdempotencyEngine.ExecuteAsync<TResponse>`.

### 5. Remarks
Respects `IdempotencyOptions.UseVersionInvariantGenericRequestScopes` for closed generic request types. Native AOT safe.

### 6. Basic Example
```csharp
using System;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Mediator;

public sealed record CreateInvoiceCommand(Guid TenantId, string Key) : IIdempotentRequest
{
    public IdempotencyKey IdempotencyKey => new(Key);
}
```

### 7. Advanced Example
```csharp
using System;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Mediator;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddMediatorIdempotency(opts => opts.UseVersionInvariantGenericRequestScopes = true);
```

### 8. Best Practices
- Override `IIdempotentRequest.Scope` with a stable string when renaming command classes or moving namespaces.

### 9. Performance Profile
Struct `INext<TNext>` avoids delegate closure allocations on the Mediator pipeline path.

### 10. Common Errors
- Forgetting to register `TRequest` and `TResponse` in `IdempotencyOptions.JsonTypeInfoResolvers` when publishing with Native AOT.

### 11. When to Use
Enforcing idempotency at the CQRS application layer across HTTP, gRPC, and messaging transports.

### 12. When NOT to Use
Do not implement `IIdempotentRequest` on read-only queries (`IQuery<T>`); idempotency state tracking is meant for state-mutating commands.

---

## `EricksonLopez.Idempotency.Result` (`IdempotencyErrors`, `IdempotencyResultExtensions`, `ResultJsonConverter`, `ResultValueJsonConverter<TValue>`, `ResultJsonTypeInfoResolver`)

### 1. Signature
```csharp
public static class IdempotencyErrors
{
    public static Error InFlightConflict(string key);
    public static Error FingerprintMismatch(string key);
    public static Error LeaseLost(string key);
    public static Error StoreUnavailable(string key);
    public static Error InvalidKey(string key, string? reason = null);
}

public static class IdempotencyResultExtensions
{
    public static Result<T>? AsErrorResult<T>(this IdempotencyClaimResult claimResult, string key);
    public static EricksonLopez.Result.Result? AsErrorResult(this IdempotencyClaimResult claimResult, string key);
    public static Result<T>? AsErrorResult<T>(this IdempotencyPipelineResult pipelineResult, string? keyOverride = null);
    public static EricksonLopez.Result.Result? AsErrorResult(this IdempotencyPipelineResult pipelineResult, string? keyOverride = null);
}

public sealed class ResultJsonTypeInfoResolver : IJsonTypeInfoResolver
{
    public ResultJsonTypeInfoResolver();
    public ResultJsonTypeInfoResolver AddResult<TValue>();
    public ResultJsonTypeInfoResolver AddResult<TValue>(JsonTypeInfo<TValue> valueTypeInfo);
    public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `key` | `string` | Idempotency key embedded in error descriptions. | Used by `IdempotencyErrors` factories and `IdempotencyClaimResult.AsErrorResult`. | — |
| `reason` | `string?` | Optional validation failure detail for `InvalidKey`. | Appended when non-null/non-whitespace. | `null` |
| `claimResult` | `IdempotencyClaimResult` | Store claim outcome struct. | Maps `InFlightConflict` and `FingerprintMismatch` to typed `Error`; returns `null` otherwise. | — |
| `pipelineResult` | `IdempotencyPipelineResult` | Pipeline execution result class. | Must not be `null` (`ArgumentNullException`). | — |
| `keyOverride` | `string?` | Optional override key string for `AsErrorResult`. | Falls back to `pipelineResult.Key.Value` when `null`. | `null` |
| `valueTypeInfo` | `JsonTypeInfo<TValue>` | Explicit source-generated metadata for `TValue`. | Required in Native AOT if `TValue` is not registered separately in `JsonSerializerOptions`. | — |

### 3. Returns
Structured `Error` instances, nullable `Result` / `Result<T>` failures (`null` when outcome is not a conflict/mismatch), and `JsonTypeInfo?`.

### 4. Exceptions & Failure Contracts
- `AsErrorResult` overloads for `IdempotencyPipelineResult` throw `ArgumentNullException` if `pipelineResult` is `null`.
- `ResultValueJsonConverter<TValue>` throws `NotSupportedException` if `TValue` has no registered `JsonTypeInfo<TValue>`.

### 5. Remarks
Enables 100% reflection-free serialization of `EricksonLopez.Result.Result` and `Result<T>` under `<PublishAot>true</PublishAot>`.

### 6. Basic Example
```csharp
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Result;

var err = IdempotencyErrors.StoreUnavailable("KEY-1");
var pipeline = IdempotencyPipelineResult.FromConflict(new IdempotencyKey("KEY-1"));
var failure = pipeline.AsErrorResult<string>();
```

### 7. Advanced Example
```csharp
using System.Text.Json.Serialization;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Result;

[JsonSerializable(typeof(string))]
internal sealed partial class DemoJsonCtx : JsonSerializerContext { }

public static class ResultAotDemo
{
    public static IdempotencyOptions Configure()
    {
        var opts = new IdempotencyOptions();
        opts.JsonTypeInfoResolvers.Add(DemoJsonCtx.Default);
        opts.JsonTypeInfoResolvers.Add(
            new ResultJsonTypeInfoResolver().AddResult(DemoJsonCtx.Default.String));
        return opts;
    }
}
```

### 8. Best Practices
- Prefer `AddResult(Context.Default.Dto)` over `AddResult<Dto>()` when binding directly to a known `JsonSerializerContext`.

### 9. Performance Profile
Zero reflection via `JsonMetadataServices.CreateValueInfo<T>`; UTF-8 literal property matching (`"isSuccess"u8`).

### 10. Common Errors
- Using `AddResult<T>()` without also adding the `JsonSerializerContext` for `T` to `JsonTypeInfoResolvers`.

### 11. When to Use
Any service returning `Result` / `Result<T>` from idempotent operations or caching `Result<T>` in Native AOT builds.

### 12. When NOT to Use
Do not add `EricksonLopez.Idempotency.Result` to projects that handle conflicts exclusively via HTTP middleware ProblemDetails.

---

## `EricksonLopez.Idempotency.Testing` (`InMemoryIdempotencyStore`)

### 1. Signature
```csharp
public sealed class InMemoryIdempotencyStore : IIdempotencyStore
{
    public InMemoryIdempotencyStore(TimeProvider? timeProvider = null);
    public Task<IdempotencyClaimResult> TryAcquireAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        string fingerprint,
        TimeSpan leaseDuration,
        TimeSpan retentionDuration,
        CancellationToken cancellationToken = default);
    public Task<bool> MarkCompletedAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        Guid ownerToken,
        int concurrencyVersion,
        int statusCode,
        IReadOnlyDictionary<string, string[]> headers,
        ReadOnlyMemory<byte> responseBody,
        TimeSpan retentionDuration,
        CancellationToken cancellationToken = default);
    public Task<bool> MarkFailedAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        Guid ownerToken,
        int concurrencyVersion,
        CancellationToken cancellationToken = default);
    public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default);
    public void Clear();
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `timeProvider` | `TimeProvider?` | Optional clock provider for deterministic lease and retention expiry tests. | Uses `TimeProvider.System` when `null`. | `null` |

### 3. Returns
Task-wrapped `IdempotencyClaimResult`, `bool`, and `int` matching `IIdempotencyStore` semantics.

### 4. Exceptions & Failure Contracts
Throws `OperationCanceledException` when `cancellationToken` is already cancelled; defensively clones headers and body arrays to prevent caller mutation leaks.

### 5. Remarks
Keyed by `(Guid TenantId, string Scope, string Key)` tuple with lock-free CAS `TryAdd`/`TryUpdate` retry loops. Does not implement `ITransactionalIdempotencyStore`.

### 6. Basic Example
```csharp
using EricksonLopez.Idempotency.Testing;

var store = new InMemoryIdempotencyStore();
store.Clear();
```

### 7. Advanced Example
```csharp
using System;
using System.Threading.Tasks;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Testing;

public static async Task VerifyAsync(TimeProvider clock)
{
    var store = new InMemoryIdempotencyStore(clock);
    var claim = await store.TryAcquireAsync(Guid.NewGuid(), "s", new IdempotencyKey("K1"), "FP",
        TimeSpan.FromSeconds(10), TimeSpan.FromDays(1));
    await store.CleanupExpiredRecordsAsync(clock.GetUtcNow().AddDays(2), 100);
}
```

### 8. Best Practices
- Call `Clear()` between unit tests when sharing a store instance.

### 9. Performance Profile
Sub-microsecond in-memory CAS operations; zero I/O.

### 10. Common Errors
- Using `InMemoryIdempotencyStore` in multi-replica production clusters breaks cross-instance deduplication.

### 11. When to Use
Unit tests, integration tests, local development, and executable demonstrations.

### 12. When NOT to Use
Never deploy `InMemoryIdempotencyStore` as a production persistence store across distributed instances.

---

## Relational & Redis Storage Providers (`PostgreSql`, `SqlServer`, `MySql`, `MariaDb`, `Oracle`, `Sqlite`, `Redis`)

### 1. Signature
```csharp
// PostgreSQL (with RLS session context)
public static IServiceCollection AddPostgreSqlIdempotencyStore(this IServiceCollection services, Action<PostgreSqlStorageOptions>? configure = null);
public sealed class PostgreSqlIdempotencyStore : ITransactionalIdempotencyStore { /* 4 ctors */ }
public sealed class PostgreSqlStorageOptions { public void EnsureValid(); /* ... */ }
public sealed class PostgreSqlSessionContext : IPostgreSqlSessionContext { /* SetSessionContextAsync, SetSessionVariablesAsync */ }
public readonly record struct PostgreSqlSessionVariables(string? TenantId = null, string? CompanyId = null, string? Plane = null, IReadOnlyDictionary<string, string?>? AdditionalSettings = null);
public interface IPostgreSqlSessionVariablesProvider { PostgreSqlSessionVariables ResolveSessionVariables(Guid tenantId); }

// SQL Server, MySQL, MariaDB, Oracle, SQLite
public static IServiceCollection AddSqlServerIdempotencyStore(this IServiceCollection services, string connectionString);
public static IServiceCollection AddMySqlIdempotencyStore(this IServiceCollection services);
public static IServiceCollection AddMariaDbIdempotencyStore(this IServiceCollection services);
public static IServiceCollection AddOracleIdempotencyStore(this IServiceCollection services, string connectionString);
public static IServiceCollection AddSqliteIdempotencyStore(this IServiceCollection services, string connectionString);

// Redis
public static IServiceCollection AddRedisIdempotency(this IServiceCollection services, Action<RedisIdempotencyOptions>? configure = null);
public static IServiceCollection AddRedisIdempotency(this IServiceCollection services, string connectionString, Action<RedisIdempotencyOptions>? configure = null);
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `services` | `IServiceCollection` | DI container receiving store registration. | Must not be `null` (`ArgumentNullException`). | — |
| `connectionString` | `string` | ADO.NET or Redis connection string. | Must not be `null` or whitespace (`ArgumentNullException` / `ArgumentException`). | — |
| `configure` | `Action<PostgreSqlStorageOptions>?` / `Action<RedisIdempotencyOptions>?` | Optional provider options callback (PostgreSQL and Redis only). | PostgreSQL validates fail-closed invariants via `EnsureValid()`. | `null` |

### 3. Returns
`IServiceCollection` for fluent DI registration; `ITransactionalIdempotencyStore` (6 SQL providers) or `IIdempotencyStore` (Redis).

### 4. Exceptions & Failure Contracts
- `PostgreSqlStorageOptions.EnsureValid()` and `PostgreSqlStorageOptionsValidator` fail closed (`InvalidOperationException` / `ValidateOptionsResult.Fail`) if `SessionContextIsLocal == false` or GUC setting names are blank.
- SQL/Redis outages propagate as `IdempotencyTransientException` or driver `DbException`/`RedisException` rather than masquerading as `InFlightConflict`.

### 5. Remarks
All 6 relational providers use Pure ADO.NET (zero reflection/Dapper runtime overhead) and enforce `AND status = 1` + `AND concurrency_version = @ExpectedVersion` fencing. PostgreSQL, MySQL, MariaDB, SQLite, and Redis are 100% Native AOT compatible; SQL Server is `Partial` (`EX-AOT-PARTIAL` due to `Microsoft.Data.SqlClient`); Oracle sets `IsAotCompatible=false`. `RedisIdempotencyStore` enforces both `owner` (`OwnerToken`) and hash `ver` (`ConcurrencyVersion`) in Lua while keys remain live within TTL.

### 6. Basic Example
```csharp
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Sqlite;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddIdempotencyCore();
services.AddSqliteIdempotencyStore("Data Source=idempotency.db;");
```

### 7. Advanced Example
```csharp
using System;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

var services = new ServiceCollection();
services.AddSingleton(_ => NpgsqlDataSource.Create("Host=localhost;Database=app;Username=app;Password=secret"));
services.AddIdempotencyCore();
services.AddPostgreSqlIdempotencyStore(pg =>
{
    pg.EnableSessionContextPropagation = true;
    pg.SessionContextIsLocal = true;
    pg.CleanupSessionVariables = new PostgreSqlSessionVariables(Plane: "CONTROL");
    pg.CommandTimeout = TimeSpan.FromSeconds(10);
});
```

### 8. Best Practices
- Use `PostgreSqlIdempotencyStore` as the reference high-throughput ACID provider, and apply `PostgreSqlScripts.CreateTableScript` (or `SqliteScripts.EnableWalPragmaScript` + `CreateTableScript` for SQLite) during schema initialization.
- Keep `SessionContextIsLocal = true` in PostgreSQL to prevent pooled connection RLS context leakage.

### 9. Performance Profile
Pure ADO.NET parameterized SQL (`ON CONFLICT DO NOTHING` / `UPDLOCK, HOLDLOCK` / `INSERT` + duplicate code probe) or single-RTT Redis Lua scripts.

### 10. Common Errors
- Registering `AddPostgreSqlIdempotencyStore()` without registering `NpgsqlDataSource` (or `AddMySqlIdempotencyStore`/`AddMariaDbIdempotencyStore` without `MySqlDataSource`) fails when resolving the store from DI.

### 11. When to Use
Production persistence in single-region or distributed .NET 10 services.

### 12. When NOT to Use
Do not choose `OracleIdempotencyStore` for `<PublishAot>true</PublishAot>` Native AOT deployments, and do not choose `RedisIdempotencyStore` when ACID transactional enlistment (`ITransactionalIdempotencyStore`) is required.

---

## Satellite Options, Cache Entries & Exception Types (`StoreResilienceOptions`, `StoreFailureMode`, `FallbackCacheEntry`, `IdempotencyException`)

### 1. Signature
```csharp
public enum StoreFailureMode
{
    FailClosedGraceful = 0,
    FailOpenWithAudit = 1,
    FallbackCache = 2
}

public sealed class StoreResilienceOptions
{
    public StoreFailureMode Mode { get; set; } = StoreFailureMode.FailClosedGraceful;
    public int StoreUnavailableRetryAfterSeconds { get; set; } = 5;
    public int DefaultInFlightRetryAfterSeconds { get; set; } = 2;
    public bool EnableFallbackCache { get; set; } = true;
    public TimeSpan FallbackCacheRetention { get; set; } = TimeSpan.FromHours(24);
    public int MaxFallbackCacheEntries { get; set; } = 10_000;
}

public sealed record FallbackCacheEntry(
    string Fingerprint,
    int StatusCode,
    IReadOnlyDictionary<string, string[]> Headers,
    ReadOnlyMemory<byte> Body,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset RetentionExpiresAtUtc);

public class IdempotencyException : Exception
{
    public IdempotencyException();
    public IdempotencyException(string message);
    public IdempotencyException(string message, Exception innerException);
}

public sealed class IdempotencyConflictException : IdempotencyException
{
    public string Key { get; }
    public IdempotencyConflictException(string key);
}

public sealed class IdempotencyFingerprintMismatchException : IdempotencyException
{
    public string Key { get; }
    public string? ExpectedFingerprint { get; }
    public string? ActualFingerprint { get; }
    public IdempotencyFingerprintMismatchException(string key, string? expectedFingerprint, string? actualFingerprint);
}

public sealed class IdempotencyLeaseExpiredException : IdempotencyException
{
    public string Key { get; }
    public IdempotencyLeaseExpiredException(string key);
}

public class IdempotencyTransientException : IdempotencyException
{
    public IdempotencyTransientException();
    public IdempotencyTransientException(string message);
    public IdempotencyTransientException(string message, Exception innerException);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `Fingerprint` | `string` | Request SHA-256 fingerprint for `FallbackCacheEntry`. | Must match incoming fingerprint on fallback replay. | — |
| `StatusCode` | `int` | HTTP or protocol status code cached in fallback entry. | Valid response status code. | — |
| `Headers` | `IReadOnlyDictionary<string, string[]>` | Cached safe response headers. | Filtered against `ForbiddenResponseHeaders`. | — |
| `Body` | `ReadOnlyMemory<byte>` | Cached response body payload bytes. | Empty when no body was captured. | — |
| `CreatedAtUtc` / `RetentionExpiresAtUtc` | `DateTimeOffset` | Creation and retention expiration timestamps. | Used for TTL and oldest-10% heap eviction. | — |
| `key` | `string` | Idempotency key associated with conflict, fingerprint mismatch, or lease expiry exception. | Preserved on `Key` property. | — |
| `expectedFingerprint` / `actualFingerprint` | `string?` | Stored vs incoming fingerprint strings on mismatch. | Exposed for diagnostics and ProblemDetails mapping. | — |
| `message` / `innerException` | `string` / `Exception` | Error message and underlying cause on base/transient exceptions. | Standard `Exception` contract. | — |

### 3. Returns
Configured `StoreResilienceOptions`, immutable `FallbackCacheEntry` records, and domain exception instances (`IdempotencyException` hierarchy).

### 4. Exceptions & Failure Contracts
- `IdempotencyOptionsValidator` validates `StoreResilience` bounds (`FallbackCacheRetention > TimeSpan.Zero`, `MaxFallbackCacheEntries > 0`, positive `RetryAfterSeconds`).
- `IdempotencyTransientException` wraps retryable SQL/Redis outages without swallowing infrastructure faults.

### 5. Remarks
All exception types and `FallbackCacheEntry` reside in `EricksonLopez.Idempotency.Abstractions` (exceptions in `EricksonLopez.Idempotency.Exceptions`) with zero external dependencies and full Native AOT compatibility.

### 6. Basic Example
```csharp
using System;
using EricksonLopez.Idempotency;

var resilience = new StoreResilienceOptions
{
    Mode = StoreFailureMode.FallbackCache,
    FallbackCacheRetention = TimeSpan.FromHours(12),
    MaxFallbackCacheEntries = 5_000
};
```

### 7. Advanced Example
```csharp
using System;
using EricksonLopez.Idempotency.Exceptions;

try
{
    throw new IdempotencyLeaseExpiredException("ORD-42");
}
catch (IdempotencyLeaseExpiredException ex)
{
    Console.WriteLine($"Lease lost for key {ex.Key}: {ex.Message}");
}
```

### 8. Best Practices
- Prefer `StoreFailureMode.FailClosedGraceful` for financial mutations and `StoreFailureMode.FallbackCache` only when stale read-heavy replays are acceptable during outages.

### 9. Performance Profile
`FallbackCacheEntry` stores pre-serialized `ReadOnlyMemory<byte>` slices without re-serializing on replay.

### 10. Common Errors
- Catching `IdempotencyConflictException` for `ExecutePipelineAsync`: `ExecutePipelineAsync` returns outcomes via `IdempotencyPipelineResult` rather than throwing conflict/mismatch exceptions.

### 11. When to Use
Configuring store outage failover policies, populating `IFallbackCache`, or catching typed `IdempotencyException` subclasses from `IdempotencyEngine.ExecuteAsync<TResult>`.

### 12. When NOT to Use
When using `EricksonLopez.Idempotency.Result`, prefer `AsErrorResult<T>()` and `IdempotencyErrors` over exception-based control flow.
