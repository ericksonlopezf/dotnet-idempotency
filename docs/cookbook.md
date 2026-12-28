# EricksonLopez.Idempotency — Practical Production Cookbook

<!-- Copyright © Erickson Lopez. MIT License. -->

---

## Overview

This cookbook provides copy-paste, production-grade recipes for integrating and operating `EricksonLopez.Idempotency`. Every recipe adheres strictly to the library's verified public API inventory ([docs/showcase/api-inventory.md](showcase/api-inventory.md)) and idiomatic .NET 10 architecture patterns.

---

## Table of Contents

1. [Recipe 1: Minimal API Payment Endpoint with Idempotency Guard](#recipe-1-minimal-api-payment-endpoint-with-idempotency-guard)
2. [Recipe 2: Clean Architecture CQRS Command with Mediator Pipeline Behavior](#recipe-2-clean-architecture-cqrs-command-with-mediator-pipeline-behavior)
3. [Recipe 3: Atomic Outbox Pattern and Idempotency via `ITransactionalIdempotencyStore`](#recipe-3-atomic-outbox-pattern-and-idempotency-via-itransactionalidempotencystore)
4. [Recipe 4: High-Throughput Redis Caching for Distributed Edge Microservices](#recipe-4-high-throughput-redis-caching-for-distributed-edge-microservices)
5. [Recipe 5: Unit and Integration Testing with `InMemoryIdempotencyStore` and `TimeProvider`](#recipe-5-unit-and-integration-testing-with-inmemoryidempotencystore-and-timeprovider)
6. [Recipe 6: Multi-Tenant Key Isolation with Custom Tenant Extractor](#recipe-6-multi-tenant-key-isolation-with-custom-tenant-extractor)
7. [Recipe 7: Automated Background TTL Retention Cleanup Service](#recipe-7-automated-background-ttl-retention-cleanup-service)
8. [Recipe 8: Custom Idempotency Policy for Business Workflows](#recipe-8-custom-idempotency-policy-for-business-workflows)
9. [Recipe 9: Full OpenTelemetry Tracing and Metrics Instrumentation](#recipe-9-full-opentelemetry-tracing-and-metrics-instrumentation)
10. [Recipe 10: Native AOT Serialization with `JsonSerializerContext` and `ResultJsonTypeInfoResolver`](#recipe-10-native-aot-serialization-with-jsonserializercontext-and-resultjsontypeinforesolver)
11. [Recipe 11: Store Outage Resilience with `StoreResilienceOptions` and `MemoryFallbackCache`](#recipe-11-store-outage-resilience-with-storeresilienceoptions-and-memoryfallbackcache)

---

## Recipe 1: Minimal API Payment Endpoint with Idempotency Guard

### Problem
You need to protect a critical HTTP POST endpoint from duplicate financial charges caused by client retries or network drops.

### Solution
Use `AddAspNetCoreIdempotency()`, register a persistence store (e.g., PostgreSQL), and attach `.WithIdempotency()` with `IdempotentAttribute` metadata to the route handler.

### Complete Code
```csharp
using System;
using System.Threading.Tasks;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.PostgreSql;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<NpgsqlDataSource>(_ =>
    NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("Postgres")!));

builder.Services.AddAspNetCoreIdempotency(options =>
{
    options.HeaderName = "Idempotency-Key";
    options.RequireIdempotencyKey = true;
    options.AllowEmptyTenant = true;
    options.DefaultLeaseDuration = TimeSpan.FromSeconds(30);
    options.DefaultRetentionDuration = TimeSpan.FromDays(7);
    options.CacheOnlySuccessResponses = true;
});
builder.Services.AddPostgreSqlIdempotencyStore();

var app = builder.Build();

app.MapPost("/api/v1/payments", async (PaymentDto request, IPaymentService paymentService) =>
{
    var confirmation = await paymentService.ProcessPaymentAsync(request);
    return Results.Created($"/api/v1/payments/{confirmation.Id}", confirmation);
})
.WithIdempotency()
.WithMetadata(new IdempotentAttribute
{
    Scope = "payments",
    LeaseDurationSeconds = 45,
    RetentionDurationDays = 14,
    Required = true
});

app.Run();

public sealed record PaymentDto(string AccountId, decimal Amount, string Currency);
public sealed record PaymentConfirmation(string Id, decimal Amount, string Status);
public interface IPaymentService
{
    Task<PaymentConfirmation> ProcessPaymentAsync(PaymentDto dto);
}
```

### Explanation
- `WithIdempotency()` attaches `IdempotentEndpointFilter` to that specific Minimal API route.
- The filter validates `Idempotency-Key`, computes a length-prefixed SHA-256 fingerprint across method, path/query, scope, tenant, subject, and body, and acquires an exclusive lease.
- Duplicate calls with identical keys and payloads replay the original status code, sanitized headers, and cached body with `X-Idempotency-Replayed: true`.

### Best Practices
- Always keep `CacheOnlySuccessResponses = true` in production so transient 5xx/4xx errors release the lease (`MarkFailedAsync`) and allow clients to retry safely.
- Keep `ResponseHeadersBlocklist` intact so sensitive headers (`Set-Cookie`, `Authorization`) are never persisted or replayed.

### Common Pitfalls
- Reading `HttpContext.Request.Body` manually in an upstream middleware without `EnableBuffering()` before `IdempotentEndpointFilter` runs will yield an empty request stream for fingerprinting.
- Setting `AllowEmptyTenant = true` on multi-tenant endpoints disables tenant isolation checks; leave it `false` and configure `UseTenantIdExtractor(...)`.

---

## Recipe 2: Clean Architecture CQRS Command with Mediator Pipeline Behavior

### Problem
You want idempotency enforced at the application boundary (CQRS Command Handler) rather than solely at the HTTP layer, ensuring background consumers and gRPC endpoints also benefit.

### Solution
Implement `IIdempotentRequest` on your command and register `AddMediatorIdempotency()`.

### Complete Code
```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Mediator;
using EricksonLopez.Idempotency.PostgreSql;
using EricksonLopez.Mediator;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();

services.AddMediatorIdempotency(options =>
{
    options.UseVersionInvariantGenericRequestScopes = true;
});
services.AddPostgreSqlIdempotencyStore();

public sealed record CreateOrderCommand(
    Guid TenantId,
    string CustomerId,
    decimal TotalAmount,
    string Key) : IIdempotentRequest, IRequest<OrderResponse>
{
    public IdempotencyKey IdempotencyKey => new(Key);
    public string? Scope => "orders.create";
}

public sealed record OrderResponse(string OrderId, string Status);

public sealed class CreateOrderCommandHandler : IRequestHandler<CreateOrderCommand, OrderResponse>
{
    public async ValueTask<OrderResponse> Handle(CreateOrderCommand request, CancellationToken cancellationToken)
    {
        await Task.Delay(50, cancellationToken);
        return new OrderResponse(Guid.NewGuid().ToString("N"), "Confirmed");
    }
}
```

### Explanation
- `IdempotencyPipelineBehavior<TRequest, TResponse>` intercepts commands implementing `IIdempotentRequest` before the inner handler runs.
- It derives the scope from `IIdempotentRequest.Scope` (or `typeof(TRequest)` when `null`), serializes the request, computes the SHA-256 fingerprint, and delegates execution to `IdempotencyEngine.ExecuteAsync<TResponse>`.
- Concurrent in-flight duplicates receive `IdempotencyConflictException`, while completed operations replay the serialized `OrderResponse`.

### Best Practices
- Enable `UseVersionInvariantGenericRequestScopes = true` for new deployments using closed generic commands so assembly version bumps do not alter default scopes.
- Supply an explicit stable `Scope` string on `IIdempotentRequest` when refactoring command class namespaces over time.

### Common Pitfalls
- Returning `Guid.Empty` for `TenantId` while `AllowEmptyTenant` is `false` throws `InvalidOperationException` fail-closed at runtime.
- Passing non-deterministic fields (such as `DateTimeOffset.UtcNow` inside a command constructor) breaks request fingerprinting across client retries.

---

## Recipe 3: Atomic Outbox Pattern and Idempotency via `ITransactionalIdempotencyStore`

### Problem
You need to record domain mutations, write an Outbox message, and mark the idempotency record as `Completed` in a single ACID database transaction to avoid dual-write inconsistencies.

### Solution
Cast `IIdempotencyStore` to `ITransactionalIdempotencyStore` and pass the active `IDbConnection` and `IDbTransaction` to `MarkCompletedAsync`.

### Complete Code
```csharp
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Exceptions;
using Npgsql;

public sealed class OrderCheckoutService
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly IIdempotencyStore _idempotencyStore;
    private readonly IIdempotencySerializer _serializer;

    public OrderCheckoutService(
        NpgsqlDataSource dataSource,
        IIdempotencyStore idempotencyStore,
        IIdempotencySerializer serializer)
    {
        _dataSource = dataSource;
        _idempotencyStore = idempotencyStore;
        _serializer = serializer;
    }

    public async Task<CheckoutResult> CheckoutAsync(
        Guid tenantId,
        IdempotencyKey key,
        string fingerprint,
        CheckoutCommand command,
        CancellationToken cancellationToken)
    {
        var claim = await _idempotencyStore.TryAcquireAsync(
            tenantId, "checkout", key, fingerprint,
            leaseDuration: TimeSpan.FromSeconds(30),
            retentionDuration: TimeSpan.FromDays(7),
            cancellationToken);

        if (claim.IsReplay && claim.CachedResponse is not null)
        {
            return _serializer.Deserialize<CheckoutResult>(claim.CachedResponse.Body)!;
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        try
        {
            var orderId = Guid.NewGuid().ToString("N");
            var result = new CheckoutResult(orderId, command.Amount, "Paid");

            if (_idempotencyStore is ITransactionalIdempotencyStore txStore)
            {
                var bodyBytes = _serializer.Serialize(result);
                var marked = await txStore.MarkCompletedAsync(
                    tenantId, "checkout", key,
                    claim.OwnerToken!.Value,
                    claim.ConcurrencyVersion!.Value,
                    statusCode: 200,
                    headers: ExecutionResponse.EmptyHeaders,
                    responseBody: bodyBytes,
                    retentionDuration: TimeSpan.FromDays(7),
                    connection: connection,
                    transaction: transaction,
                    cancellationToken: cancellationToken);

                if (!marked)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    throw new IdempotencyLeaseExpiredException(key.Value);
                }
            }

            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch (Exception)
        {
            await transaction.RollbackAsync(cancellationToken);
            if (claim.OwnerToken.HasValue && claim.ConcurrencyVersion.HasValue)
            {
                await _idempotencyStore.MarkFailedAsync(
                    tenantId, "checkout", key,
                    claim.OwnerToken.Value,
                    claim.ConcurrencyVersion.Value,
                    CancellationToken.None);
            }
            throw;
        }
    }
}

public sealed record CheckoutCommand(decimal Amount);
public sealed record CheckoutResult(string OrderId, decimal Amount, string Status);
```

### Explanation
- `TryAcquireAsync` runs before the domain transaction starts so the `Processing` lease is immediately visible to concurrent callers.
- `txStore.MarkCompletedAsync(..., connection, transaction)` updates the idempotency row inside the exact ACID transaction holding domain and outbox writes, verifying `(OwnerToken, ConcurrencyVersion, Status == Processing)`.
- If a zombie worker lost its lease, `marked` returns `false` and the entire transaction rolls back cleanly.

### Best Practices
- Always execute `MarkFailedAsync` autonomously outside the rolled-back transaction in the `catch` block so the `Failed` state survives the rollback.
- Check `claim.IsAcquired` and handle `InFlightConflict` / `FingerprintMismatch` explicitly before opening database connections.

### Common Pitfalls
- Passing a closed or `null` `IDbConnection` to `ITransactionalIdempotencyStore` fails closed with an exception; never dispose the connection before `CommitAsync`.
- Assuming `RedisIdempotencyStore` implements `ITransactionalIdempotencyStore`; Redis has no SQL transaction boundary.

---

## Recipe 4: High-Throughput Redis Caching for Distributed Edge Microservices

### Problem
You need high-throughput, sub-millisecond idempotency checks across stateless microservice replicas where relational database write latency is a bottleneck.

### Solution
Use `AddRedisIdempotency()` configured with `StackExchange.Redis` and `RedisIdempotencyOptions`.

### Complete Code
```csharp
using System;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Redis;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

var services = new ServiceCollection();

services.AddSingleton<IConnectionMultiplexer>(_ =>
    ConnectionMultiplexer.Connect("redis-cluster.internal:6379,abortConnect=false"));

services.AddIdempotencyCore(options =>
{
    options.DefaultLeaseDuration = TimeSpan.FromSeconds(15);
    options.DefaultRetentionDuration = TimeSpan.FromHours(24);
});

services.AddRedisIdempotency(options =>
{
    options.KeyPrefix = "api:idemp:";
    options.FailedRecordTtl = TimeSpan.FromMinutes(10);
});
```

### Explanation
- `AddRedisIdempotency` registers `RedisIdempotencyStore` as `IIdempotencyStore`, executing atomic Lua scripts for `TryAcquireAsync`, `MarkCompletedAsync`, and `MarkFailedAsync`.
- Key expiration is handled natively by Redis TTL (`PEXPIRE`), so `CleanupExpiredRecordsAsync` returns `0` without background table scans.
- Serialization of `RedisResponsePayload` uses source-generated `RedisIdempotencyJsonContext` for Native AOT compatibility.

### Best Practices
- Configure `abortConnect=false` on `ConnectionMultiplexer` and pair with `StoreResilienceOptions` (`FallbackCache` or `FailClosedGraceful`) so Redis failovers do not crash host startup.
- Use a distinct `KeyPrefix` per bounded context or environment when sharing a Redis cluster.

### Common Pitfalls
- Using Redis for financial ledgers that require atomic Outbox + Idempotency commits (`ITransactionalIdempotencyStore`); choose PostgreSQL or SQL Server instead.
- Configuring Redis eviction policies such as `allkeys-lru` instead of `noeviction` / `volatile-ttl`, which can prematurely evict active idempotency records before retention expires.

---

## Recipe 5: Unit and Integration Testing with `InMemoryIdempotencyStore` and `TimeProvider`

### Problem
You want deterministic, fast unit tests for lease expiration, zombie stealing, and replay behavior without spinning up Docker database containers or `Task.Delay`.

### Solution
Use `InMemoryIdempotencyStore` from `EricksonLopez.Idempotency.Testing` and inject a custom `TimeProvider`.

### Complete Code
```csharp
using System;
using System.Threading.Tasks;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Testing;

public sealed class ManualClockProvider : TimeProvider
{
    private DateTimeOffset _utcNow;

    public ManualClockProvider(DateTimeOffset startUtc) => _utcNow = startUtc;
    public override DateTimeOffset GetUtcNow() => _utcNow;
    public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
}

public static class LeaseExpirationVerification
{
    public static async Task VerifyStaleLeaseStealingAsync()
    {
        var clock = new ManualClockProvider(DateTimeOffset.UtcNow);
        var store = new InMemoryIdempotencyStore(clock);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("TEST-KEY-001");

        var claim1 = await store.TryAcquireAsync(
            tenantId, "orders", key, "HASH123",
            leaseDuration: TimeSpan.FromSeconds(30),
            retentionDuration: TimeSpan.FromDays(7));

        clock.Advance(TimeSpan.FromSeconds(31));

        var claim2 = await store.TryAcquireAsync(
            tenantId, "orders", key, "HASH123",
            leaseDuration: TimeSpan.FromSeconds(30),
            retentionDuration: TimeSpan.FromDays(7));

        if (claim2.Status != ClaimResultStatus.AcquiredStale || claim2.ConcurrencyVersion != 2)
        {
            throw new InvalidOperationException("Expected stale lease acquisition with incremented version.");
        }

        store.Clear();
    }
}
```

### Explanation
- `InMemoryIdempotencyStore` uses a thread-safe tuple-keyed `ConcurrentDictionary` and evaluates all expiration checks against the injected `TimeProvider`.
- Advancing `clock` by 31 seconds deterministically expires Worker 1's 30-second lease, allowing Worker 2 to acquire `ClaimResultStatus.AcquiredStale` with `ConcurrencyVersion == 2`.
- Calling `store.Clear()` resets all records cleanly between test cases.

### Best Practices
- Always pass a deterministic `TimeProvider` when testing lease expiration, retention expiry, and `CleanupExpiredRecordsAsync`.
- Share the same `TimeProvider` with `MemoryFallbackCache` and `IdempotencyEngine` when testing outage fallback TTLs.

### Common Pitfalls
- Deploying `InMemoryIdempotencyStore` in multi-instance production environments; it is scoped strictly to single-process tests and local development.
- Forgetting to call `store.Clear()` when reusing a singleton `InMemoryIdempotencyStore` across multiple test runs.

---

## Recipe 6: Multi-Tenant Key Isolation with Custom Tenant Extractor

### Problem
In multi-tenant SaaS environments, Tenant A and Tenant B can send identical keys (such as `INV-001`). You must guarantee strict tenant isolation so Tenant A never replays or collides with Tenant B's records.

### Solution
Leave `AllowEmptyTenant = false` (default) and configure `UseTenantIdExtractor()` in `AddAspNetCoreIdempotency`.

### Complete Code
```csharp
using System;
using EricksonLopez.Idempotency.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();

services.AddAspNetCoreIdempotency(options =>
{
    options.AllowEmptyTenant = false;

    options.UseTenantIdExtractor(httpContext =>
    {
        var claim = httpContext.User.FindFirst("tenant_id")?.Value;
        if (claim is not null && Guid.TryParse(claim, out var claimTenantId))
        {
            return claimTenantId;
        }

        if (httpContext.Items.TryGetValue("TenantId", out var item) && item is Guid verifiedTenantId)
        {
            return verifiedTenantId;
        }

        return Guid.Empty;
    });
});
```

### Explanation
- `UseTenantIdExtractor` wires a strongly typed `Func<HttpContext, Guid>` onto `IdempotencyOptions.TenantIdExtractor`.
- Because `AllowEmptyTenant` is `false`, any request resolving `Guid.Empty` fails closed with HTTP `401 Unauthorized` Problem Details before acquiring a store lease.
- Every store key and SHA-256 fingerprint binds `TenantId`, enforcing cryptographic and storage-level tenant isolation.

### Best Practices
- Resolve `TenantId` exclusively from cryptographically verified claims (`ClaimsPrincipal`) or upstream authenticated tenancy middleware (`HttpContext.Items`).
- Place `app.UseIdempotency()` after `app.UseAuthentication()` and `app.UseAuthorization()` so claims are populated before extraction.

### Common Pitfalls
- Trusting unverified client HTTP headers (such as raw `X-Tenant-Id`) enables cross-tenant spoofing or denial-of-service key collisions.
- Registering `UseIdempotency()` before authentication middleware causes `TenantIdExtractor` to observe an anonymous user and return `401`.

---

## Recipe 7: Automated Background TTL Retention Cleanup Service

### Problem
Idempotency records accumulate continuously over days and weeks, consuming storage space and slowing index scans.

### Solution
Register `AddIdempotencyCleanupService()` alongside your persistent `IIdempotencyStore`.

### Complete Code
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
    pg.CleanupSessionVariables = new PostgreSqlSessionVariables(Plane: "CONTROL");
});

services.AddIdempotencyCleanupService(options =>
{
    options.Interval = TimeSpan.FromHours(2);
    options.BatchSize = 1000;
    options.MaxBatchesPerCycle = 50;
});
```

### Explanation
- `AddIdempotencyCleanupService` registers an internal `BackgroundService` that invokes `IIdempotencyStore.CleanupExpiredRecordsAsync` periodically.
- On each cycle, it iteratively drains up to `MaxBatchesPerCycle` batches of `BatchSize` expired records, preventing long-running table locks while keeping retention backlogs bounded.
- When PostgreSQL Row Level Security (RLS) is active, `PostgreSqlStorageOptions.CleanupSessionVariables` propagates an administrative execution plane transaction-locally during cleanup.

### Best Practices
- Tune `BatchSize` (e.g., `500`–`1000`) and `MaxBatchesPerCycle` to keep individual `DELETE` statements fast and lock-free.
- Configure `CleanupSessionVariables` when PostgreSQL RLS policies restrict cross-tenant `DELETE` visibility.

### Common Pitfalls
- Leaving `BatchSize` overly large (`> 50,000`) on busy OLTP tables can trigger lock escalation or replication lag.
- Forgetting to register an `IIdempotencyStore` before host startup causes the cleanup worker to fail resolving the scoped store.

---

## Recipe 8: Custom Idempotency Policy for Business Workflows

### Problem
Specialized workflows require longer execution leases (such as 5 minutes for heavy report generation) or custom HTTP status code caching rules (such as caching only `200` and `201`).

### Solution
Implement `IIdempotencyPolicy` and register it before calling `AddIdempotencyCore()` (or replace the default registration).

### Complete Code
```csharp
using System;
using EricksonLopez.Idempotency;
using Microsoft.Extensions.DependencyInjection;

public sealed class HeavyReportIdempotencyPolicy : IIdempotencyPolicy
{
    public TimeSpan LeaseDuration => TimeSpan.FromMinutes(5);
    public TimeSpan RetentionDuration => TimeSpan.FromDays(30);
    public bool AllowRetryOnFailure => true;

    public bool IsCacheableStatusCode(int statusCode) => statusCode is 200 or 201;
}

public static class PolicyRegistration
{
    public static void Configure(IServiceCollection services)
    {
        services.AddSingleton<IIdempotencyPolicy, HeavyReportIdempotencyPolicy>();
        services.AddIdempotencyCore();
    }
}
```

### Explanation
- `ServiceCollectionExtensions.AddIdempotencyCore` uses `TryAddSingleton<IIdempotencyPolicy, DefaultIdempotencyPolicy>()`, so registering a custom `IIdempotencyPolicy` beforehand (or replacing it cleanly) injects your custom policy into `IdempotencyEngine`.
- `IsCacheableStatusCode` controls whether `IdempotencyEngine` calls `MarkCompletedAsync` or releases the lease via `MarkFailedAsync`.

### Best Practices
- Keep `RetentionDuration >= LeaseDuration` at all times; `IdempotencyEngine` rejects shorter retention values fail-closed.
- Use `AllowRetryOnFailure = false` only for strict single-attempt operations where automated retry after failure must be blocked.

### Common Pitfalls
- Calling `AddIdempotencyCore()` first and then `TryAddSingleton<IIdempotencyPolicy, ...>()` leaves `DefaultIdempotencyPolicy` active because `TryAdd` skips existing registrations.
- Caching `5xx` status codes inside `IsCacheableStatusCode` permanently replays transient errors for the entire retention window.

---

## Recipe 9: Full OpenTelemetry Tracing and Metrics Instrumentation

### Problem
You need production visibility across idempotency hit rates, in-flight conflicts, fingerprint tampering attempts, and database store latencies in OpenTelemetry backends.

### Solution
Subscribe to `IdempotencyDiagnostics.ServiceName` (`"EricksonLopez.Idempotency"`) on both OpenTelemetry TracerProvider and MeterProvider.

### Complete Code
```csharp
using EricksonLopez.Idempotency;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService("PaymentService"))
    .WithTracing(tracing =>
    {
        tracing
            .AddSource(IdempotencyDiagnostics.ServiceName)
            .AddOtlpExporter();
    })
    .WithMetrics(metrics =>
    {
        metrics
            .AddMeter(IdempotencyDiagnostics.ServiceName)
            .AddOtlpExporter();
    });
```

### Explanation
- `IdempotencyDiagnostics.ActivitySource` emits `Idempotency.Execute` spans tagged with `idempotency.scope`, `idempotency.tenant_id`, `idempotency.key` (masked via `MaskKey`), `idempotency.status`, and `idempotency.replayed`.
- `IdempotencyDiagnostics.Meter` emits counters (`idempotency.requests`, `idempotency.duplicates`, `idempotency.replayed`, `idempotency.conflicts`, `idempotency.executions`, `idempotency.completed`, `idempotency.failed`, `idempotency.fingerprint_mismatch`, `idempotency.lease_loss`, `idempotency.store_outage`) and latency histograms (`idempotency.duration`, `idempotency.storage_latency`).
- `IdempotencyDiagnostics.SanitizeScope` replaces GUIDs, ULIDs, and numeric IDs with `{id}` to prevent metric cardinality explosion.

### Best Practices
- Alert on `idempotency.lease_loss` and `idempotency.store_outage` spikes to catch database latency or lease duration under-provisioning early.
- Keep `IdempotencyOptions.EnableSensitiveDataLogging = false` in production so `MaskKey` masks keys in telemetry spans.

### Common Pitfalls
- Hardcoding `"EricksonLopez.Idempotency"` instead of referencing `IdempotencyDiagnostics.ServiceName` risks typos when subscribing to traces and meters.
- Leaving `EnableSensitiveDataLogging = true` in production exposes raw client idempotency keys in trace exporters.

---

## Recipe 10: Native AOT Serialization with `JsonSerializerContext` and `ResultJsonTypeInfoResolver`

### Problem
You are publishing a .NET 10 service with `<PublishAot>true</PublishAot>` where runtime JSON reflection is disabled (`JsonSerializer.IsReflectionEnabledByDefault == false`), and you need to cache DTOs and `Result<T>` responses without `IL2026`/`IL3050` errors.

### Solution
Define a source-generated `JsonSerializerContext`, combine it with `ResultJsonTypeInfoResolver`, and register both in `IdempotencyOptions.JsonTypeInfoResolvers`.

### Complete Code
```csharp
using System;
using System.Text.Json.Serialization;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Result;
using EricksonLopez.Result;
using Microsoft.Extensions.DependencyInjection;

public sealed record OrderReceipt(string OrderId, decimal Total);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(OrderReceipt))]
internal sealed partial class AppIdempotencyJsonContext : JsonSerializerContext
{
}

public static class AotSetup
{
    public static ServiceProvider BuildAotProvider()
    {
        var services = new ServiceCollection();

        services.AddIdempotencyCore(options =>
        {
            options.JsonTypeInfoResolvers.Add(AppIdempotencyJsonContext.Default);

            var resultResolver = new ResultJsonTypeInfoResolver()
                .AddResult(AppIdempotencyJsonContext.Default.OrderReceipt);
            options.JsonTypeInfoResolvers.Add(resultResolver);
        });

        return services.BuildServiceProvider();
    }
}
```

### Explanation
- `SystemTextJsonIdempotencySerializer.Create(options)` chains `IdempotencyJsonContext.Default` with all user-supplied resolvers in `IdempotencyOptions.JsonTypeInfoResolvers`.
- `ResultJsonTypeInfoResolver` provides reflection-free `JsonTypeInfo` metadata for `EricksonLopez.Result.Result` and every registered `Result<TValue>` using `ResultJsonConverter` and `ResultValueJsonConverter<TValue>`.
- When reflection is disabled under Native AOT, unregistered types fail fast with a clear `NotSupportedException`.

### Best Practices
- Use `.AddResult(AppIdempotencyJsonContext.Default.YourDto)` whenever possible so `ResultValueJsonConverter<TValue>` binds directly to the source-generated `JsonTypeInfo<TValue>`.
- Verify Native AOT compatibility in CI with `<PublishAot>true</PublishAot>` smoke builds.

### Common Pitfalls
- Annotating `[JsonSerializable(typeof(Result<OrderReceipt>))]` directly instead of using `ResultJsonTypeInfoResolver` can attempt to access inactive `Value`/`Error` properties during serialization.
- Forgetting to register `AppIdempotencyJsonContext.Default` in `IdempotencyOptions.JsonTypeInfoResolvers` causes `NotSupportedException` under `PublishAot=true`.

---

## Recipe 11: Store Outage Resilience with `StoreResilienceOptions` and `MemoryFallbackCache`

### Problem
A transient primary database outage occurs during peak traffic, and you need predictable failover behavior—either failing closed (`503` + `Retry-After`) while serving cached replays from bounded memory, or failing open for non-critical endpoints.

### Solution
Configure `IdempotencyOptions.StoreResilience` (`StoreFailureMode` + `MemoryFallbackCache` limits) according to endpoint criticality.

### Complete Code
```csharp
using System;
using EricksonLopez.Idempotency;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();

services.AddIdempotencyCore(options =>
{
    options.StoreResilience = new StoreResilienceOptions
    {
        Mode = StoreFailureMode.FallbackCache,
        EnableFallbackCache = true,
        FallbackCacheRetention = TimeSpan.FromHours(12),
        MaxFallbackCacheEntries = 10_000,
        StoreUnavailableRetryAfterSeconds = 5,
        DefaultInFlightRetryAfterSeconds = 2
    };
});
```

### Explanation
- `AddIdempotencyCore` registers `MemoryFallbackCache` as `IFallbackCache`, bounded to `MaxFallbackCacheEntries` using a min-heap eviction strategy that avoids Large Object Heap (LOH) allocations.
- During a primary store outage (`DbException`, `IdempotencyTransientException`, or `TimeoutException`), `IdempotencyEngine` checks `IFallbackCache.TryGet` using `BuildCompositeCacheKey(tenantId, scope, key.Value)` and replays matching entries while still rejecting tampered payloads.
- For missing entries, `FailClosedGraceful` / `FallbackCache` returns `503 Service Unavailable` with jittered `Retry-After`, whereas `FailOpenWithAudit` degrades to unkeyed execution with audit logging.

### Best Practices
- Use `FailClosedGraceful` or `FallbackCache` for financial mutations where duplicate execution is unacceptable.
- Keep `MaxFallbackCacheEntries` bounded (e.g., `10_000`) to cap per-instance memory consumption during extended outages.

### Common Pitfalls
- Using `StoreFailureMode.FailOpenWithAudit` on payment or inventory deduction endpoints allows duplicate side effects whenever the primary database blips.
- Assuming `MemoryFallbackCache` shares state across multiple application instances; it is a per-instance resilience buffer only.
