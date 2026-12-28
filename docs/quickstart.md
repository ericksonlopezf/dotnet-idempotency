# Quickstart — EricksonLopez.Idempotency

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

Get started with **EricksonLopez.Idempotency** in under 3 minutes. Protect HTTP endpoints and asynchronous command handlers against duplicate processing, double-charges, and retry storms.

---

## 1. Installation

Install the core, ASP.NET Core adapter, and your chosen storage provider:

```bash
dotnet add package EricksonLopez.Idempotency
dotnet add package EricksonLopez.Idempotency.AspNetCore
dotnet add package EricksonLopez.Idempotency.PostgreSql
```

---

## 2. Register Idempotency Services & Protect Minimal API Endpoints

In `Program.cs`, register `NpgsqlDataSource`, the PostgreSQL store, and `AddAspNetCoreIdempotency`:

```csharp
using System;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.PostgreSql;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

// 1. Register NpgsqlDataSource and Pure ADO.NET PostgreSQL Idempotency Store
builder.Services.AddSingleton<NpgsqlDataSource>(_ =>
    NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("Postgres")!));
builder.Services.AddPostgreSqlIdempotencyStore();

// 2. Configure ASP.NET Core Idempotency
builder.Services.AddAspNetCoreIdempotency(options =>
{
    options.RequireIdempotencyKey = true;
    options.AllowEmptyTenant = true; // Set false (default) in multi-tenant production apps using JWT tenant_id claims
    options.DefaultLeaseDuration = TimeSpan.FromSeconds(30);
    options.DefaultRetentionDuration = TimeSpan.FromHours(24);
});

var app = builder.Build();

// Place UseAuthentication() / UseAuthorization() BEFORE UseIdempotency() in authenticated apps
app.MapPost("/api/v1/payments", (PaymentRequest request) =>
{
    // Execute payment logic safely (at-most-once side effects within retention window)
    return Results.Ok(new PaymentResponse(request.OrderId, "Processed"));
})
.WithIdempotency();

app.Run();

public sealed record PaymentRequest(Guid OrderId, decimal Amount);
public sealed record PaymentResponse(Guid OrderId, string Status);
```

When clients provide the `Idempotency-Key` HTTP header:
- **First Call**: Request executes normally, caching the `2xx` status code, allowed headers, and response body.
- **Concurrent In-Flight Call**: Returns HTTP `409 Conflict` with `Retry-After` (request is currently in progress).
- **Tampered Payload Reuse**: Returns HTTP `409 Conflict` without `Retry-After` (`Idempotency Key Conflict`).
- **Subsequent Duplicate Call**: Returns the deterministically cached response (`X-Idempotency-Replayed: true`) without re-executing business logic.
