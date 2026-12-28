# Storage SPI & Multi-Database Persistence

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

---

## 1. Storage SPI Contract: IIdempotencyStore

`IIdempotencyStore` is the pure Service Provider Interface (SPI) governing distributed state coordination:

```csharp
public interface IIdempotencyStore
{
    Task<IdempotencyClaimResult> TryAcquireAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        string fingerprint,
        TimeSpan leaseDuration,
        TimeSpan retentionDuration,
        CancellationToken cancellationToken = default);

    Task<bool> MarkCompletedAsync(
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

    Task<bool> MarkFailedAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        Guid ownerToken,
        int concurrencyVersion,
        CancellationToken cancellationToken = default);

    Task<int> CleanupExpiredRecordsAsync(
        DateTimeOffset utcNow,
        int batchSize,
        CancellationToken cancellationToken = default);
}
```

---

## 2. Storage Dialects Supported in the Ecosystem

| Dialect Project | Underlying Driver | Atomic Insertion Mechanism | Lease Stealing / CAS |
|---|---|---|---|
| `EricksonLopez.Idempotency.PostgreSql` | `Npgsql` | `ON CONFLICT (tenant_id, scope, idempotency_key) DO NOTHING` | `UPDATE ... WHERE concurrency_version = @ExpectedVersion ... RETURNING concurrency_version` |
| `EricksonLopez.Idempotency.SqlServer` | `Microsoft.Data.SqlClient` | `IF NOT EXISTS (... WITH (UPDLOCK, HOLDLOCK)) INSERT ...` | `UPDATE ... WHERE concurrency_version = @ExpectedVersion AND ...` |
| `EricksonLopez.Idempotency.MySql` | `MySqlConnector` | `INSERT INTO ...` (`MySqlException` `1062` unique-key catch) | `UPDATE ... WHERE concurrency_version = @ExpectedVersion AND ...` |
| `EricksonLopez.Idempotency.MariaDb` | `MySqlConnector` | `INSERT INTO ...` (`MySqlException` `1062` unique-key catch, native `UUID`) | `UPDATE ... WHERE concurrency_version = @ExpectedVersion AND ...` |
| `EricksonLopez.Idempotency.Oracle` | `Oracle.ManagedDataAccess.Core` | `INSERT INTO ...` (`ORA-00001` unique-violation catch) | `UPDATE ... WHERE concurrency_version = :ExpectedVersion AND ...` |
| `EricksonLopez.Idempotency.Sqlite` | `Microsoft.Data.Sqlite` | `INSERT INTO ...` (`SqliteException` `1555`/`2067`/`19` unique-constraint catch) | `UPDATE ... WHERE concurrency_version = @ExpectedVersion AND ...` |
| `EricksonLopez.Idempotency.Redis` | `StackExchange.Redis` | Atomic Lua script (`EVAL`) checking hash existence | Atomic Lua CAS verifying owner token, version, and status |
| `EricksonLopez.Idempotency.Testing` | In-Memory Engine | `ConcurrentDictionary.TryAdd` on `(TenantId, Scope, Key)` tuple | `ConcurrentDictionary.TryUpdate` CAS loop |

---

## 3. Redis Semantics & Architectural Tradeoffs

While relational SQL providers use ACID transactions and monotonic `concurrency_version` fencing tokens in table storage, `EricksonLopez.Idempotency.Redis` executes atomic operations via server-side Lua scripts executed over `StackExchange.Redis`.

Key characteristics:
- **Atomicity**: The acquire, complete, and fail transitions run atomically inside Redis single-threaded script execution.
- **Multi-Tenancy**: Keys are formatted as `{prefix}{tenantId:D}:{escapedScope}:{idempotencyKey}` (percent-escaping `:` and `%` in scopes to prevent delimiter collisions) with `PEXPIRE` TTLs mapped to lease and retention durations.
- **Correctness & Failover Boundary**: Redis guarantees atomic single-master claims and state transitions; however, it does not implement `ITransactionalIdempotencyStore`, must run with `maxmemory-policy noeviction` on the idempotency keyspace (LRU eviction would permit duplicate execution), and asynchronous master-to-replica failover in Redis Sentinel/Cluster can lose un-replicated keys. For strict ACID financial guarantees and transactional outbox patterns, use relational providers implementing `ITransactionalIdempotencyStore` (see [ADR-013](adr/adr-013-no-idistributedcache-abstraction.md)).

---

## 4. Database Schema Overview

```sql
CREATE TABLE idempotency_records
(
    id                        UUID                     NOT NULL,
    tenant_id                 UUID                     NOT NULL,
    scope                     VARCHAR(64)              NOT NULL,
    idempotency_key           VARCHAR(128)             NOT NULL,
    fingerprint               VARCHAR(64)              NOT NULL,
    status                    SMALLINT                 NOT NULL,
    owner_token               UUID                     NOT NULL,
    concurrency_version       INT                      NOT NULL,
    response_status_code      INT                      NULL,
    response_headers          JSONB                    NULL,
    response_body             BYTEA                    NULL,
    created_at_utc            TIMESTAMPTZ              NOT NULL,
    lease_expires_at_utc      TIMESTAMPTZ              NOT NULL,
    completed_at_utc          TIMESTAMPTZ              NULL,
    retention_expires_at_utc  TIMESTAMPTZ              NOT NULL,
    CONSTRAINT pk_idempotency_records
        PRIMARY KEY (tenant_id, scope, idempotency_key)
);

CREATE INDEX idx_idempotency_records_retention 
    ON idempotency_records (retention_expires_at_utc)
    WHERE status = 2;
```
