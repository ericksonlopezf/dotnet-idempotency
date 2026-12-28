# NuGet Packages & Ecosystem Matrix

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

---

## 1. Package Catalog & Dependency Graph

`EricksonLopez.Idempotency` publishes 13 modular NuGet packages designed around Clean Architecture and the Single Responsibility Principle:

```mermaid
graph TD
    Abstractions["EricksonLopez.Idempotency.Abstractions (SPI / Value Objects / Contracts)"]
    Core["EricksonLopez.Idempotency (Engine / OTel / STJ Serializer)"]
    Testing["EricksonLopez.Idempotency.Testing (InMemory Store Double)"]
    Result["EricksonLopez.Idempotency.Result (Result Monad Adapter)"]
    AspNetCore["EricksonLopez.Idempotency.AspNetCore (Middleware and Minimal API Filters)"]
    Mediator["EricksonLopez.Idempotency.Mediator (Pipeline Behavior)"]
    PostgreSql["EricksonLopez.Idempotency.PostgreSql (Npgsql Pure ADO.NET)"]
    SqlServer["EricksonLopez.Idempotency.SqlServer (SqlClient Pure ADO.NET)"]
    MySql["EricksonLopez.Idempotency.MySql (MySqlConnector Pure ADO.NET)"]
    MariaDb["EricksonLopez.Idempotency.MariaDb (MySqlConnector Pure ADO.NET)"]
    Oracle["EricksonLopez.Idempotency.Oracle (ODP.NET Pure ADO.NET)"]
    Sqlite["EricksonLopez.Idempotency.Sqlite (Microsoft.Data.Sqlite Pure ADO.NET)"]
    Redis["EricksonLopez.Idempotency.Redis (StackExchange.Redis + Lua)"]

    Core --> Abstractions
    Testing --> Abstractions
    Result --> Abstractions
    AspNetCore --> Core
    Mediator --> Core
    PostgreSql --> Abstractions
    SqlServer --> Abstractions
    MySql --> Abstractions
    MariaDb --> Abstractions
    Oracle --> Abstractions
    Sqlite --> Abstractions
    Redis --> Abstractions
```

---

## 2. Package Specifications

All packages target pure `.NET 10 LTS` (`net10.0`):

| Package Name | Target Framework | Project / NuGet Dependencies | Purpose |
|---|---|---|---|
| [`EricksonLopez.Idempotency.Abstractions`](../src/EricksonLopez.Idempotency.Abstractions/EricksonLopez.Idempotency.Abstractions.csproj) | `net10.0` | None (0 external dependencies) | SPI contracts (`IIdempotencyStore`, `ITransactionalIdempotencyStore`), Value Objects (`IdempotencyKey`, `IdempotencyScope`), Enums, Models. |
| [`EricksonLopez.Idempotency`](../src/EricksonLopez.Idempotency/EricksonLopez.Idempotency.csproj) | `net10.0` | `Abstractions`, `Microsoft.Extensions.DependencyInjection.Abstractions`, `Microsoft.Extensions.Hosting.Abstractions`, `Microsoft.Extensions.Logging.Abstractions`, `OpenTelemetry.Api` | Central `IdempotencyEngine`, `IdempotencyFingerprintHasher`, Source-generated `SystemTextJsonIdempotencySerializer`, `IdempotencyDiagnostics`. |
| [`EricksonLopez.Idempotency.AspNetCore`](../src/EricksonLopez.Idempotency.AspNetCore/EricksonLopez.Idempotency.AspNetCore.csproj) | `net10.0` | `Abstractions`, `Core`, `Microsoft.AspNetCore.App` | `IdempotentEndpointFilter`, `IdempotencyMiddleware`, `[Idempotent]` attribute, `.WithIdempotency()`. |
| [`EricksonLopez.Idempotency.Mediator`](../src/EricksonLopez.Idempotency.Mediator/EricksonLopez.Idempotency.Mediator.csproj) | `net10.0` | `Abstractions`, `Core`, `EricksonLopez.Mediator` | `IIdempotentRequest`, `IdempotencyPipelineBehavior<TRequest, TResponse>`. |
| [`EricksonLopez.Idempotency.Result`](../src/EricksonLopez.Idempotency.Result/EricksonLopez.Idempotency.Result.csproj) | `net10.0` | `Abstractions`, `EricksonLopez.Result` | `IdempotencyErrors` domain error factories, `AsErrorResult<T>()`, and `ResultJsonTypeInfoResolver`. |
| [`EricksonLopez.Idempotency.Testing`](../src/EricksonLopez.Idempotency.Testing/EricksonLopez.Idempotency.Testing.csproj) | `net10.0` | `Abstractions` | `InMemoryIdempotencyStore` for fast unit tests and development. |
| [`EricksonLopez.Idempotency.PostgreSql`](../src/EricksonLopez.Idempotency.PostgreSql/EricksonLopez.Idempotency.PostgreSql.csproj) | `net10.0` | `Abstractions`, `Npgsql`, `Microsoft.Extensions.DependencyInjection.Abstractions`, `Microsoft.Extensions.Options` | PostgreSQL Pure ADO.NET storage adapter using `ON CONFLICT DO NOTHING`, RLS context, and `ITransactionalIdempotencyStore`. |
| [`EricksonLopez.Idempotency.SqlServer`](../src/EricksonLopez.Idempotency.SqlServer/EricksonLopez.Idempotency.SqlServer.csproj) | `net10.0` | `Abstractions`, `Microsoft.Data.SqlClient`, `Microsoft.Extensions.DependencyInjection.Abstractions` | SQL Server Pure ADO.NET storage adapter using `IF NOT EXISTS ... WITH (UPDLOCK, HOLDLOCK)` and `ITransactionalIdempotencyStore`. |
| [`EricksonLopez.Idempotency.MySql`](../src/EricksonLopez.Idempotency.MySql/EricksonLopez.Idempotency.MySql.csproj) | `net10.0` | `Abstractions`, `MySqlConnector`, `Microsoft.Extensions.DependencyInjection.Abstractions` | MySQL Pure ADO.NET storage adapter using `INSERT INTO` (`1062` unique-key catch) + CAS `UPDATE` and `ITransactionalIdempotencyStore`. |
| [`EricksonLopez.Idempotency.MariaDb`](../src/EricksonLopez.Idempotency.MariaDb/EricksonLopez.Idempotency.MariaDb.csproj) | `net10.0` | `Abstractions`, `MySqlConnector`, `Microsoft.Extensions.DependencyInjection.Abstractions` | MariaDB Pure ADO.NET storage adapter using native `UUID`, `INSERT INTO` (`1062` unique-key catch) + CAS `UPDATE`, and `ITransactionalIdempotencyStore`. |
| [`EricksonLopez.Idempotency.Oracle`](../src/EricksonLopez.Idempotency.Oracle/EricksonLopez.Idempotency.Oracle.csproj) | `net10.0` | `Abstractions`, `Oracle.ManagedDataAccess.Core`, `System.Security.Cryptography.Pkcs`, `Microsoft.Extensions.DependencyInjection.Abstractions` | Oracle Database Pure ADO.NET storage adapter using `INSERT INTO` (`ORA-00001` unique-violation catch) + CAS `UPDATE` and `ITransactionalIdempotencyStore`. |
| [`EricksonLopez.Idempotency.Sqlite`](../src/EricksonLopez.Idempotency.Sqlite/EricksonLopez.Idempotency.Sqlite.csproj) | `net10.0` | `Abstractions`, `Microsoft.Data.Sqlite`, `Microsoft.Extensions.DependencyInjection.Abstractions` | SQLite embedded Pure ADO.NET storage adapter using `INSERT INTO` (`1555`/`2067`/`19` constraint catch) + CAS `UPDATE` and `ITransactionalIdempotencyStore`. |
| [`EricksonLopez.Idempotency.Redis`](../src/EricksonLopez.Idempotency.Redis/EricksonLopez.Idempotency.Redis.csproj) | `net10.0` | `Abstractions`, `StackExchange.Redis`, `Microsoft.Extensions.DependencyInjection.Abstractions` | Redis storage adapter using atomic Lua scripts for key acquisition and CAS state transitions. |

---

## 3. Native AOT & Trimming Compatibility Matrix

| Package | Native AOT Supported | Trimming Safe | Reflection Used | Notes |
|---|---|---|---|---|
| `Abstractions` | ✔ Yes | ✔ Yes | 0 | Pure value objects & interfaces. |
| `Core` | ✔ Yes | ✔ Yes | 0 | Source-generated `System.Text.Json` context. |
| `AspNetCore` | ✔ Yes | ✔ Yes | 0 | Minimal API endpoint filters & buffer streams. |
| `Mediator` | ✔ Yes | ✔ Yes | 0 | Scoped `sealed class` behavior with struct `INext<TResponse>` continuation. |
| `Result` | ✔ Yes | ✔ Yes | 0 | Pure domain error factories. |
| `Testing` | ✔ Yes | ✔ Yes | 0 | Thread-safe `ConcurrentDictionary`. |
| `PostgreSql` | ✔ Yes | ✔ Yes | 0 | Pure ADO.NET parameterized queries with Npgsql. |
| `SqlServer` | ⚠️ Partial (`EX-AOT-PARTIAL`) | ✔ Yes | Upstream | Pure ADO.NET over `Microsoft.Data.SqlClient` (`IsAotCompatible=true`; excluded from `AotSmokeTest` due to driver trimming paths). |
| `MySql` | ✔ Yes | ✔ Yes | 0 | Pure ADO.NET parameterized queries with MySqlConnector. |
| `MariaDb` | ✔ Yes | ✔ Yes | 0 | Pure ADO.NET parameterized queries with MySqlConnector. |
| `Oracle` | ⚠️ No | ⚠️ No | High | `Oracle.ManagedDataAccess.Core` uses reflection internally (`IsAotCompatible=false`). |
| `Sqlite` | ✔ Yes | ✔ Yes | 0 | Pure ADO.NET parameterized queries with Microsoft.Data.Sqlite. |
| `Redis` | ✔ Yes | ✔ Yes | 0 | `StackExchange.Redis` 3.x with atomic Lua scripts. |
