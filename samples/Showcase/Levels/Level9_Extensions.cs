// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading.Tasks;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.MariaDb;
using EricksonLopez.Idempotency.Mediator;
using EricksonLopez.Idempotency.MySql;
using EricksonLopez.Idempotency.Oracle;
using EricksonLopez.Idempotency.PostgreSql;
using EricksonLopez.Idempotency.Redis;
using EricksonLopez.Idempotency.Sqlite;
using EricksonLopez.Idempotency.SqlServer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace EricksonLopez.Idempotency.Showcase.Levels;

public sealed class Level9Extensions : ILevel
{
    public string Name => "Level 9 — Multi-Database Persistence Adapters";

    public string Description => "Configuring all relational and Redis persistence providers via DI extension methods. All providers shown as code examples (real connections require external infrastructure).";

    public async Task ExecuteAsync()
    {
        Console.WriteLine("Available Storage Providers in EricksonLopez.Idempotency:\n");

        // 1. PostgreSQL
        Console.WriteLine("1. PostgreSQL (Npgsql, Pure ADO.NET) — EricksonLopez.Idempotency.PostgreSql:");
        Console.WriteLine(@"
   // NpgsqlDataSource must be registered first (e.g., via Npgsql.DependencyInjection):
   builder.Services.AddNpgsqlDataSource(""Host=localhost;Database=mydb;Username=app;Password=secret"");

   // Then register the idempotency store (takes NpgsqlDataSource from DI):
   services.AddIdempotencyCore(options => { ... });
   services.AddPostgreSqlIdempotencyStore();

   Strategy: INSERT INTO idempotency_records (...) ON CONFLICT (tenant_id, scope, idempotency_key) DO NOTHING
   Implements: ITransactionalIdempotencyStore (supports shared IDbConnection + IDbTransaction)
");

        // 2. SQL Server
        Console.WriteLine("2. SQL Server (Microsoft.Data.SqlClient, Pure ADO.NET) — EricksonLopez.Idempotency.SqlServer:");
        Console.WriteLine(@"
   services.AddSqlServerIdempotencyStore(connectionString);

   Strategy: IF NOT EXISTS (SELECT 1 FROM idempotency_records WITH (UPDLOCK, HOLDLOCK) ...) INSERT ...
             (XACT_ABORT-safe concurrency probe + CAS UPDATE)
   Implements: ITransactionalIdempotencyStore
");

        // 3. MySQL
        Console.WriteLine("3. MySQL (MySqlConnector, Pure ADO.NET) — EricksonLopez.Idempotency.MySql:");
        Console.WriteLine(@"
   // MySqlDataSource must be registered first:
   services.AddSingleton(_ => new MySqlDataSourceBuilder(""Server=localhost;Database=mydb;Uid=app;Pwd=secret;"").Build());

   // Then register the idempotency store (takes MySqlDataSource from DI):
   services.AddMySqlIdempotencyStore();

   Strategy: INSERT INTO idempotency_records (...) + duplicate-key 1062 probe + versioned CAS UPDATE
   Implements: ITransactionalIdempotencyStore
");

        // 4. MariaDB
        Console.WriteLine("4. MariaDB (MySqlConnector, Pure ADO.NET) — EricksonLopez.Idempotency.MariaDb:");
        Console.WriteLine(@"
   // MySqlDataSource must be registered first (MariaDB uses MySqlConnector driver):
   services.AddSingleton(_ => new MySqlDataSourceBuilder(""Server=localhost;Database=mydb;Uid=app;Pwd=secret;"").Build());

   // Then register the idempotency store (takes MySqlDataSource from DI):
   services.AddMariaDbIdempotencyStore();

   Strategy: INSERT INTO idempotency_records (...) + duplicate-key 1062 probe + versioned CAS UPDATE
   Implements: ITransactionalIdempotencyStore
");

        // 5. SQLite
        Console.WriteLine("5. SQLite (Microsoft.Data.Sqlite, Pure ADO.NET) — EricksonLopez.Idempotency.Sqlite:");
        Console.WriteLine(@"
   services.AddSqliteIdempotencyStore(connectionString);

   Strategy: INSERT INTO idempotency_records (...) + primary-key conflict probe + versioned CAS UPDATE
   Implements: ITransactionalIdempotencyStore
   Note: Ideal for local development, integration tests, and embedded scenarios.
");

        // 6. Oracle
        Console.WriteLine("6. Oracle (Oracle.ManagedDataAccess.Core, Pure ADO.NET) — EricksonLopez.Idempotency.Oracle:");
        Console.WriteLine(@"
   services.AddOracleIdempotencyStore(connectionString);

   Strategy: INSERT INTO idempotency_records (...) + ORA-00001 conflict probe + versioned CAS UPDATE
   Implements: ITransactionalIdempotencyStore (JIT/Server runtime; Native AOT excluded due to ODP.NET driver reflection)
");

        // 7. Redis
        Console.WriteLine("7. Redis (StackExchange.Redis + Lua Scripts) — EricksonLopez.Idempotency.Redis:");
        Console.WriteLine(@"
   // Option A: provide connection string directly (registers IConnectionMultiplexer internally)
   services.AddRedisIdempotency(""localhost:6379"", options =>
   {
       options.KeyPrefix = ""idemp:"";
   });

   // Option B: register IConnectionMultiplexer externally and share it
   services.AddSingleton<IConnectionMultiplexer>(_ =>
       ConnectionMultiplexer.Connect(""localhost:6379""));
   services.AddRedisIdempotency(options =>
   {
       options.KeyPrefix = ""idemp:"";
   });

   Strategy: Atomic Lua scripts for TryAcquire, MarkCompleted, MarkFailed, Cleanup.
             Fencing token = INCR counter on Redis key.
   Note: Does NOT implement ITransactionalIdempotencyStore (Redis has no SQL transactions).
         Use for high-throughput, low-latency scenarios where SQL databases are a bottleneck.
");

        // 8. ITransactionalIdempotencyStore — atomic participation
        Console.WriteLine("8. ITransactionalIdempotencyStore — atomic Outbox coordination:");
        Console.WriteLine(@"
   // Pattern: check at runtime before calling transactional overload
   if (store is ITransactionalIdempotencyStore txStore)
   {
       // MarkCompletedAsync overload with IDbConnection + IDbTransaction:
       await txStore.MarkCompletedAsync(
           tenantId, scope, key, ownerToken, concurrencyVersion,
           statusCode, headers, responseBody, retentionDuration,
           connection, transaction, cancellationToken);

       // MarkFailedAsync overload with IDbConnection + IDbTransaction:
       await txStore.MarkFailedAsync(
           tenantId, scope, key, ownerToken, concurrencyVersion,
           connection, transaction, cancellationToken);
   }

   // Supported stores: PostgreSql, SqlServer, MySql, MariaDb, Sqlite, Oracle.
   // NOT supported: Redis (no SQL transaction boundary).
");

        // 9. InMemoryIdempotencyStore — for testing
        Console.WriteLine("9. InMemoryIdempotencyStore (Testing package) — unit tests and local development:");
        Console.WriteLine(@"
   // Install: EricksonLopez.Idempotency.Testing
   var store = new InMemoryIdempotencyStore();
   // or with deterministic TimeProvider:
   var store = new InMemoryIdempotencyStore(fakeTimeProvider);

   // Reset state between test cases:
   store.Clear();

   // Does NOT implement ITransactionalIdempotencyStore.
   // Does NOT persist across process restarts.
");

        // 10. Live Executable Verification of All Adapters & Pipeline Extensions
        Console.WriteLine("\n10. Live Executable Verification of Storage & Pipeline Registrations:");
        var testServices = new ServiceCollection();
        testServices.AddPostgreSqlIdempotencyStore();
        testServices.AddSqlServerIdempotencyStore("Server=localhost;Database=test;Trusted_Connection=True;");
        testServices.AddMySqlIdempotencyStore();
        testServices.AddMariaDbIdempotencyStore();
        testServices.AddSqliteIdempotencyStore("Data Source=test.db;");
        testServices.AddOracleIdempotencyStore("Data Source=localhost:1521/XEPDB1;User Id=system;Password=oracle;");
        testServices.AddRedisIdempotency("localhost:6379");
        testServices.AddMediatorIdempotency();
        testServices.AddAspNetCoreIdempotency(opt =>
        {
            opt.UseTenantIdExtractor(httpContext => Guid.Parse("11111111-1111-1111-1111-111111111111"));
        });
        Console.WriteLine("    -> All 7 storage providers, Mediator, and ASP.NET Core DI extensions registered successfully.");

        // ASP.NET Core Pipeline & Minimal API RouteBuilder verification
        var appBuilder = WebApplication.CreateBuilder();
        var app = appBuilder.Build();
        app.UseIdempotency();
        app.MapPost("/api/orders", () => "OK").WithIdempotency();
        Console.WriteLine("    -> UseIdempotency and MapPost(...).WithIdempotency() endpoint configured.");

        // IdempotencyMiddleware InvokeAsync execution
        var middleware = new IdempotencyMiddleware(_ => Task.CompletedTask);
        var defaultContext = new DefaultHttpContext();
        var mockStore = new EricksonLopez.Idempotency.Testing.InMemoryIdempotencyStore();
        var optionsAccessor = Microsoft.Extensions.Options.Options.Create(new IdempotencyOptions { Enabled = false });
        await middleware.InvokeAsync(defaultContext, mockStore, optionsAccessor);
        Console.WriteLine("    -> IdempotencyMiddleware.InvokeAsync executed with pass-through verification.");

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\n[SUCCESS] All persistence adapter configurations demonstrated.");
        Console.ResetColor();
    }
}
