# Level 11: Comprehensive Public API Coverage Gate

<!-- Copyright © Erickson Lopez. MIT License. -->

---

## 1. Overview

Level 11 (`samples/Showcase/Levels/Level11_ApiCoverageGate.cs`) serves as the executable verification gate ensuring **100.00% AST and semantic coverage** across all 13 packages in `EricksonLopez.Idempotency`. It demonstrates every remaining overload, constructor, options property, Native AOT `JsonSerializerContext` integration, outage fallback cache lifecycle, PostgreSQL Row Level Security (RLS) session context, and live transactional execution against an in-memory SQLite database.

---

## 2. Native AOT `JsonSerializerContext` & `ResultJsonTypeInfoResolver`

Source-generated serialization (`samples/Showcase/Support/ShowcaseJsonContext.cs`) avoids runtime reflection in `<PublishAot>true</PublishAot>` deployments:

```csharp
using System;
using System.Text.Json.Serialization;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Result;
using EricksonLopez.Result;

var aotOptions = new IdempotencyOptions
{
    AllowEmptyTenant = false,
    UseVersionInvariantGenericRequestScopes = true
};
aotOptions.ResponseHeadersAllowlist.Add("Content-Type");
aotOptions.JsonTypeInfoResolvers.Add(ShowcaseJsonContext.Default);

var resultResolver = new ResultJsonTypeInfoResolver()
    .AddResult<AotPaymentConfirmation>()
    .AddResult(ShowcaseJsonContext.Default.AotInvoiceReceipt);
aotOptions.JsonTypeInfoResolvers.Add(resultResolver);

var serializer = SystemTextJsonIdempotencySerializer.Create(aotOptions);
var resolvedInfo = resultResolver.GetTypeInfo(typeof(Result<AotInvoiceReceipt>), serializer.SerializerOptions);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AotInvoiceReceipt))]
[JsonSerializable(typeof(AotPaymentConfirmation))]
internal sealed partial class ShowcaseJsonContext : JsonSerializerContext { }
```

---

## 3. Non-Generic & Pipeline `AsErrorResult` Overloads

`IdempotencyResultExtensions` provides both generic (`Result<T>`) and non-generic (`Result`) overloads for both `IdempotencyClaimResult` and `IdempotencyPipelineResult`:

```csharp
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Result;

var claim = new IdempotencyClaimResult(ClaimResultStatus.FingerprintMismatch, null, null, null, "fp-recorded");
var claimError = claim.AsErrorResult("GATE-KEY-1");

var pipeline = IdempotencyPipelineResult.FromConflict(new IdempotencyKey("GATE-KEY-2"));
var genericError = pipeline.AsErrorResult<AotInvoiceReceipt>();
var nonGenericError = pipeline.AsErrorResult();
```

---

## 4. `MemoryFallbackCache` (`IFallbackCache`) & Store Outage Resilience

`MemoryFallbackCache` and `StoreResilienceOptions` (`FailClosedGraceful`, `FailOpenWithAudit`, `FallbackCache`) guard availability when primary storage encounters transient failures:

```csharp
using System;
using System.Text;
using EricksonLopez.Idempotency;

IFallbackCache fallback = new MemoryFallbackCache(TimeProvider.System, maxCapacity: 256);
var compositeKey = IdempotencyEngine.BuildCompositeCacheKey(tenantId, "billing/invoices:v1", "FB-KEY-001");

fallback.TryAcquire(compositeKey, fingerprint, TimeSpan.FromSeconds(15), out var ownerToken);
fallback.Set(compositeKey, new FallbackCacheEntry(
    fingerprint, 200, ExecutionResponse.EmptyHeaders,
    Encoding.UTF8.GetBytes("{\"status\":\"cached\"}"),
    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1)), TimeSpan.FromHours(1));
fallback.TryGet(compositeKey, out var entry);
fallback.Release(compositeKey, ownerToken);
fallback.Remove(compositeKey);
fallback.Clear();
```

---

## 5. PostgreSQL RLS Context, Provider Constructors & Live SQLite Transaction

Level 11 validates:
- `PostgreSqlStorageOptions.EnsureValid()`, `PostgreSqlStorageOptionsValidator`, `PostgreSqlSessionVariables`, `PostgreSqlSessionContext` (`SetSessionContextAsync` and `SetSessionVariablesAsync`), and `IPostgreSqlSessionVariablesProvider`.
- All provider constructors, `CreateTableScript` / `EnableWalPragmaScript` DDL constants, and provider `IdempotencyTransientException` constructors across PostgreSQL, SQL Server, MySQL, MariaDB, Oracle, SQLite, and Redis.
- End-to-end live execution on `SqliteIdempotencyStore` using `Mode=Memory;Cache=Shared`, acquiring a lease inside an `IDbTransaction`, completing via `ITransactionalIdempotencyStore.MarkCompletedAsync`, replaying from SQLite, and purging expired records via `CleanupExpiredRecordsAsync`.

---

## 6. Running Level 11

```powershell
dotnet run --project samples/Showcase/EricksonLopez.Idempotency.Showcase.csproj -c Release -- --all
```
