# Best Practices Guide: EricksonLopez.Idempotency

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

---

## 1. Key Generation & Client Contracts

1. **Use High-Entropy Deterministic or UUIDv7 Keys**:
   - Clients should generate a unique `IdempotencyKey` (1–128 printable ASCII characters) per logical business operation (e.g., `IdempotencyKey.Create(Guid.CreateVersion7().ToString("D"))` or a deterministic composite business key such as `"order-checkout-88219"`).
   - Never generate a new key on a retry of the same logical operation; always reuse the original key when retrying after a network timeout or HTTP 5xx/409 response.

2. **Enforce Mandatory Keys on Financial & State-Mutating Endpoints**:
   - Set `IdempotencyOptions.RequireIdempotencyKey = true` (or `[Idempotent(Required = true)]`) on payment, transfer, order creation, and provisioning endpoints so accidental unkeyed requests are rejected immediately.

3. **Partition Every Operation by `TenantId` and `IdempotencyScope`**:
   - Always resolve the authenticated `TenantId` via `options.UseTenantIdExtractor(...)` and keep `AllowEmptyTenant = false` in multi-tenant production environments.
   - Assign explicit logical scopes (`[Idempotent(Scope = "payments.charge")]` or `IdempotencyScope.CreateNormalized(...)`) so keys cannot collide across unrelated bounded contexts.

---

## 2. Atomic Persistence & Transactional Outbox Integration

1. **Prefer `ITransactionalIdempotencyStore` for Relational Databases**:
   - When using PostgreSQL (`PostgreSqlIdempotencyStore`), SQL Server (`SqlServerIdempotencyStore`), MySQL (`MySqlIdempotencyStore`), MariaDB (`MariaDbIdempotencyStore`), Oracle (`OracleIdempotencyStore`), or SQLite (`SqliteIdempotencyStore`), enlist `MarkCompletedAsync` in the same database transaction as your domain aggregate write and Outbox message insertion.
   - Propagate the active connection and transaction via `IdempotencyContext.WithTransaction(connection, transaction)` or `IdempotencyContext.WithTransaction(transactionContext)`.

```csharp
await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

await orderRepository.InsertAsync(order, connection, transaction, cancellationToken);
await outboxWriter.EnqueueAsync(orderCreatedEvent, connection, transaction, cancellationToken);

if (store is ITransactionalIdempotencyStore transactionalStore)
{
    bool completed = await transactionalStore.MarkCompletedAsync(
        tenantId,
        scope,
        key,
        claim.OwnerToken!.Value,
        claim.ConcurrencyVersion!.Value,
        statusCode: 201,
        headers: ExecutionResponse.EmptyHeaders,
        body: serializedResponse,
        retentionDuration: TimeSpan.FromDays(7),
        connection: connection,
        transaction: transaction,
        cancellationToken: cancellationToken);

    if (!completed)
    {
        await transaction.RollbackAsync(cancellationToken);
        throw new IdempotencyLeaseExpiredException(key.Value);
    }
}

await transaction.CommitAsync(cancellationToken);
```

2. **Always Validate Fencing Tokens (`OwnerToken` + `ConcurrencyVersion`)**:
   - Never bypass the boolean return value of `MarkCompletedAsync`. If `MarkCompletedAsync` returns `false`, the worker's lease expired and another worker stole the lease (`ClaimResultStatus.AcquiredStale`); you must roll back the local transaction immediately to prevent split-brain side effects.

---

## 3. Lease Duration, Retention, and Failure Policies

1. **Calibrate `DefaultLeaseDuration` Against p99 Latency**:
   - Set `DefaultLeaseDuration` to at least $3 \times \text{p99}$ handler execution time (default `30s`).
   - If `DefaultLeaseDuration` is too short, slow executions will lose their lease mid-flight (`IdempotencyLeaseExpiredException`). If it is too long, crashed workers will block retries (`ClaimResultStatus.InFlightConflict`) until the lease expires.

2. **Cache Only Successful Outcomes (`CacheOnlySuccessResponses = true`)**:
   - Keep `CacheOnlySuccessResponses = true` (default) and `DefaultIdempotencyPolicy.AllowRetryOnFailure = true` so that transient 5xx failures or validation errors call `MarkFailedAsync`, releasing the lease and allowing the client to retry with the same key.

3. **Choose the Appropriate `StoreFailureMode`**:
   - Use `StoreFailureMode.FailClosedGraceful` (default) for financial, billing, and inventory mutations where duplicate execution during a store outage is unacceptable.
   - Use `StoreFailureMode.FailOpenWithAudit` only for low-risk operations where availability takes precedence over strict deduplication during store outages.

---

## 4. Security, Privacy, and Memory Safety

1. **Never Persist Sensitive or Hop-by-Hop Response Headers**:
   - Rely on `IdempotencyOptions.ForbiddenResponseHeaders` and `IdempotencyOptions.ResponseHeadersBlocklist` to ensure `Set-Cookie`, `Authorization`, `X-Api-Key`, and W3C trace headers (`traceparent`, `tracestate`) are never written to storage or replayed across sessions.
   - Use `IdempotencyOptions.ResponseHeadersAllowlist` when strict explicit allowlisting is desired (any header in `ForbiddenResponseHeaders` is rejected by `IdempotencyOptionsValidator`).

2. **Keep `EnableSensitiveDataLogging = false` in Production**:
   - By default, `IdempotencyDiagnostics.MaskKey` masks idempotency keys in logs and telemetry traces (`"PA****88"`). Never enable `EnableSensitiveDataLogging` in production environments where keys may contain customer identifiers.

3. **Bound Request and Response Buffer Sizes**:
   - Configure `MaxRequestBodySizeBytes` and `MaxResponseBodySizeBytes` (default `1 MiB`) to protect the process from `OutOfMemoryException` under large payload attacks.

4. **Run Periodic TTL Cleanup**:
   - Always register `services.AddIdempotencyCleanupService(...)` in production to purge expired records in bounded batches (`BatchSize = 500`) without table locks.
