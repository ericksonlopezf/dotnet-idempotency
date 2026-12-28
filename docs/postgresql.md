# PostgreSQL Persistence Architecture (Pure ADO.NET & Npgsql)

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

---

## 1. PostgreSQL Schema Definition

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

-- Partial index for high-speed retention cleanup
CREATE INDEX idx_idempotency_records_retention 
    ON idempotency_records (retention_expires_at_utc)
    WHERE status = 2;
```

---

## 2. High-Throughput Pure ADO.NET Parameterized Queries

`PostgreSqlIdempotencyStore` uses Pure ADO.NET (`NpgsqlCommand` / `NpgsqlDataReader`) over `NpgsqlDataSource` with strict parameterization and database-authoritative `clock_timestamp()` timestamps to eliminate reflection and client clock skew:

```csharp
private const string InsertCommandSql = """
    INSERT INTO idempotency_records (
        id, tenant_id, scope, idempotency_key, fingerprint, status,
        owner_token, concurrency_version, created_at_utc, lease_expires_at_utc, retention_expires_at_utc
    )
    VALUES (
        @Id, @TenantId, @Scope, @Key, @Fingerprint, 1,
        @OwnerToken, 1,
        clock_timestamp(),
        clock_timestamp() + (@LeaseDurationMs * INTERVAL '1 millisecond'),
        clock_timestamp() + (@RetentionDurationSeconds * INTERVAL '1 second')
    )
    ON CONFLICT (tenant_id, scope, idempotency_key) DO NOTHING;
    """;
```

---

## 3. High-Performance Batch Cleanup via Partial Index CTE

To avoid table locks and vacuum bloat during periodic purging of expired `Completed` records:

```sql
WITH expired AS (
    SELECT id FROM idempotency_records
    WHERE status = 2 AND retention_expires_at_utc < clock_timestamp()
    LIMIT @BatchSize
)
DELETE FROM idempotency_records
USING expired
WHERE idempotency_records.id = expired.id;
```

---

## 4. PostgreSQL Row-Level Security (RLS)

The table includes `tenant_id UUID NOT NULL` in the composite primary key, enabling direct compatibility with PostgreSQL Row-Level Security:

```sql
ALTER TABLE idempotency_records ENABLE ROW LEVEL SECURITY;

CREATE POLICY tenant_isolation_policy ON idempotency_records
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::UUID);
```

When `PostgreSqlSessionContext` propagates session variables, `set_config` is strictly executed with `is_local = true` inside an active `DbTransaction`, guaranteeing that pooled `NpgsqlDataSource` connections never leak tenant session state across requests.
