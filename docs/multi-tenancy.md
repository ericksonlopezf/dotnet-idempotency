# Multi-Tenancy Isolation Architecture

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

---

## 1. Multi-Tenant Partitioning

Multi-tenancy is a first-class citizen across all components in `EricksonLopez.Idempotency`.

Every storage operation requires a mandatory `tenantId: Guid`:

```csharp
Task<IdempotencyClaimResult> TryAcquireAsync(
    Guid tenantId,
    string scope,
    IdempotencyKey key,
    string fingerprint,
    TimeSpan leaseDuration,
    TimeSpan retentionDuration,
    CancellationToken cancellationToken = default);
```

In single-tenant deployments, `Guid.Empty` is used as the tenant identifier ONLY when `options.AllowEmptyTenant = true` is explicitly configured (`AllowEmptyTenant` defaults to `false`, rejecting empty tenants with HTTP `401 Unauthorized` in ASP.NET Core and `InvalidOperationException` in Mediator).

---

## 2. Extraction from HTTP Context & Configurable Resolvers

In `EricksonLopez.Idempotency.AspNetCore`, place `app.UseAuthentication()` before `app.UseIdempotency()` so tenant identity is extracted from cryptographically verified principals:

1. **Configurable Extractor**: Via `UseTenantIdExtractor` in `IdempotencyOptions`:
   ```csharp
   builder.Services.AddAspNetCoreIdempotency(options =>
   {
       options.AllowEmptyTenant = false;
       options.UseTenantIdExtractor(httpContext =>
       {
           // Authoritative resolution from authenticated JWT claim or verified tenancy middleware
           var claimVal = httpContext.User.FindFirst("tenant_id")?.Value;
           if (claimVal is not null && Guid.TryParse(claimVal, out var tenantId))
           {
               return tenantId;
           }

           if (httpContext.Items.TryGetValue("TenantId", out var item) && item is Guid verifiedTenantId)
           {
               return verifiedTenantId;
           }

           return Guid.Empty;
       });
   });
   ```

> [!WARNING]
> Do **not** trust raw client-supplied HTTP headers (such as `X-Tenant-ID`) ahead of authenticated JWT claims; an attacker could spoof another tenant's `Guid` to probe or collide keys across tenants.

2. **Default Fallback Resolution**:
   If no custom extractor is configured, the adapter automatically checks:
   - `httpContext.Items["TenantId"]` (set by multi-tenancy middleware).
   - `httpContext.User.FindFirst("tenant_id")` JWT claim.
   - Defaults to `Guid.Empty` if not present.

---

## 3. Database Isolation Guarantees

In all supported storage providers (PostgreSQL, SQL Server, MySQL, MariaDB, Oracle, SQLite), `tenant_id` forms the leading column in the composite primary key index:

```sql
CONSTRAINT pk_idempotency_records PRIMARY KEY (tenant_id, scope, idempotency_key)
```

This guarantees:
- **Zero cross-tenant data leakage**: Records from Tenant A cannot be claimed, viewed, or overwritten by Tenant B even if they supply the same `IdempotencyKey`.
- **Collocated B-Tree Indexing**: Queries are scoped immediately to the tenant partition.
- **PostgreSQL Row-Level Security (RLS) Compatibility**: Integrates cleanly with `tenant_id = current_setting('app.current_tenant_id')::uuid`.
