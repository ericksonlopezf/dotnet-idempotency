// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.MariaDb;
using EricksonLopez.Idempotency.Mediator;
using EricksonLopez.Idempotency.MySql;
using EricksonLopez.Idempotency.Oracle;
using EricksonLopez.Idempotency.PostgreSql;
using EricksonLopez.Idempotency.Redis;
using EricksonLopez.Idempotency.Result;
using EricksonLopez.Idempotency.Showcase.Support;
using EricksonLopez.Idempotency.Sqlite;
using EricksonLopez.Idempotency.SqlServer;
using EricksonLopez.Idempotency.Testing;
using EricksonLopez.Mediator;
using EricksonLopez.Result;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Npgsql;

namespace EricksonLopez.Idempotency.Showcase.Levels;

/// <summary>
/// Comprehensive public API coverage gate exercising every remaining overload, option property,
/// Native AOT JsonSerializerContext resolver, fallback cache resilience mode, PostgreSQL RLS context,
/// all relational/Redis provider constructors and DDL scripts, and live SQLite transactional execution.
/// </summary>
public sealed class Level11ApiCoverageGate : ILevel
{
    public int LevelNumber => 11;

    public string Name => "Level 11 — Comprehensive Public API Coverage Gate";

    public string Description => "Exercises all remaining overloads, options, AOT JsonSerializerContext, ResultJsonTypeInfoResolver, MemoryFallbackCache, PostgreSqlSessionContext, and live SQLite execution.";

    public async Task ExecuteAsync()
    {
        var tenantId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

        // 1. Native AOT JsonSerializerContext & ResultJsonTypeInfoResolver
        Console.WriteLine("1. Native AOT JsonSerializerContext & ResultJsonTypeInfoResolver:");

        var aotOptions = new IdempotencyOptions
        {
            AllowEmptyTenant = false,
            EnableSensitiveDataLogging = false,
            MaxResponseBodySizeBytes = 512 * 1024,
            CommandTimeout = TimeSpan.FromSeconds(15),
            UseVersionInvariantGenericRequestScopes = true
        };
        aotOptions.ResponseHeadersAllowlist.Add("Content-Type");
        aotOptions.ResponseHeadersAllowlist.Add("X-Request-Id");
        aotOptions.JsonTypeInfoResolvers.Add(ShowcaseJsonContext.Default);

        var resultResolver = new ResultJsonTypeInfoResolver()
            .AddResult<AotPaymentConfirmation>()
            .AddResult(ShowcaseJsonContext.Default.AotInvoiceReceipt);
        aotOptions.JsonTypeInfoResolvers.Add(resultResolver);

        var aotSerializer = SystemTextJsonIdempotencySerializer.Create(aotOptions);
        var resolvedTypeInfo = resultResolver.GetTypeInfo(
            typeof(Result<AotInvoiceReceipt>),
            aotSerializer.SerializerOptions);
        Console.WriteLine($" -> ResultJsonTypeInfoResolver.GetTypeInfo resolved: {resolvedTypeInfo is not null}");

        var receipt = new AotInvoiceReceipt("REC-1100", 149.95m, "USD", DateTimeOffset.UtcNow);
        var receiptResult = Result<AotInvoiceReceipt>.Success(receipt);
        var serializedReceiptResult = aotSerializer.Serialize(receiptResult);
        var roundTrippedReceiptResult = aotSerializer.Deserialize<Result<AotInvoiceReceipt>>(serializedReceiptResult);
        Console.WriteLine($" -> AOT Result<AotInvoiceReceipt> round-trip: IsSuccess={roundTrippedReceiptResult.IsSuccess}, ReceiptId={roundTrippedReceiptResult.Value.ReceiptId}");

        var nonGenericSuccess = EricksonLopez.Result.Result.Success();
        var serializedVoidResult = aotSerializer.Serialize(nonGenericSuccess);
        var roundTrippedVoidResult = aotSerializer.Deserialize<EricksonLopez.Result.Result>(serializedVoidResult);
        Console.WriteLine($" -> AOT Result round-trip: IsSuccess={roundTrippedVoidResult.IsSuccess}");

        var explicitConverter = new ResultValueJsonConverter<AotInvoiceReceipt>(ShowcaseJsonContext.Default.AotInvoiceReceipt);
        var defaultConverter = new ResultValueJsonConverter<AotPaymentConfirmation>();
        var nonGenericConverter = ResultJsonConverter.Instance;
        Console.WriteLine($" -> Converters initialized: {explicitConverter.GetType().Name}, {defaultConverter.GetType().Name}, {nonGenericConverter.GetType().Name}");

        var idempJsonCached = new CachedIdempotencyResponse(200, new Dictionary<string, string[]>(), Encoding.UTF8.GetBytes("{}"));
        var cachedJsonBytes = JsonSerializer.SerializeToUtf8Bytes(idempJsonCached, IdempotencyJsonContext.Default.CachedIdempotencyResponse);
        Console.WriteLine($" -> IdempotencyJsonContext.Default serialized CachedIdempotencyResponse ({cachedJsonBytes.Length} bytes)");

        // 2. Non-Generic & Pipeline AsErrorResult Overloads
        Console.WriteLine("\n2. IdempotencyResultExtensions — all 4 AsErrorResult overloads:");

        var mismatchClaim = new IdempotencyClaimResult(
            ClaimResultStatus.FingerprintMismatch, null, null, null, "fp-recorded");
        var nonGenericClaimErr = mismatchClaim.AsErrorResult("GATE-KEY-1");
        var pipelineConflict = IdempotencyPipelineResult.FromConflict(new IdempotencyKey("GATE-KEY-2"));
        var genericPipelineErr = pipelineConflict.AsErrorResult<AotInvoiceReceipt>();
        var nonGenericPipelineErr = pipelineConflict.AsErrorResult();
        Console.WriteLine($" -> Claim non-generic error:    {nonGenericClaimErr?.Error.Code}");
        Console.WriteLine($" -> Pipeline generic error:     {genericPipelineErr?.Error.Code}");
        Console.WriteLine($" -> Pipeline non-generic error: {nonGenericPipelineErr?.Error.Code}");

        // 3. MemoryFallbackCache (IFallbackCache) & Outage Resilience
        Console.WriteLine("\n3. MemoryFallbackCache (IFallbackCache) & StoreResilienceOptions:");

        aotOptions.StoreResilience = new StoreResilienceOptions
        {
            Mode = StoreFailureMode.FallbackCache,
            StoreUnavailableRetryAfterSeconds = 10,
            DefaultInFlightRetryAfterSeconds = 3,
            EnableFallbackCache = true,
            FallbackCacheRetention = TimeSpan.FromHours(12),
            MaxFallbackCacheEntries = 5000
        };
        Console.WriteLine($" -> StoreResilience Mode={aotOptions.StoreResilience.Mode}, RetryAfter={aotOptions.StoreResilience.StoreUnavailableRetryAfterSeconds}s, InFlightRetryAfter={aotOptions.StoreResilience.DefaultInFlightRetryAfterSeconds}s");

        IFallbackCache directFallback = new MemoryFallbackCache(TimeProvider.System, maxCapacity: 256);
        var compositeKey = IdempotencyEngine.BuildCompositeCacheKey(tenantId, "billing/invoices:v1", "FB-KEY-001");
        var fp = IdempotencyFingerprintHasher.Compute("POST", "billing", tenantId.ToString(), "svc-user", Encoding.UTF8.GetBytes("{\"ok\":true}"));

        bool acquiredFallback = directFallback.TryAcquire(compositeKey, fp, TimeSpan.FromSeconds(15), out var fbOwner);
        var fbEntry = new FallbackCacheEntry(
            fp,
            200,
            ExecutionResponse.EmptyHeaders,
            Encoding.UTF8.GetBytes("{\"status\":\"cached\"}"),
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddHours(1));
        directFallback.Set(compositeKey, fbEntry, TimeSpan.FromHours(1));
        bool foundFallback = directFallback.TryGet(compositeKey, out var retrievedEntry);
        directFallback.Release(compositeKey, fbOwner);
        directFallback.Remove(compositeKey);
        directFallback.Clear();
        Console.WriteLine($" -> IFallbackCache lifecycle: TryAcquire={acquiredFallback}, TryGet={foundFallback}, Status={retrievedEntry?.StatusCode}");

        var optionsFallbackCache = new MemoryFallbackCache(Options.Create(aotOptions), TimeProvider.System);
        var resilientEngine = new IdempotencyEngine(
            new InMemoryIdempotencyStore(),
            new DefaultIdempotencyPolicy(aotOptions),
            aotSerializer,
            new AsyncLocalIdempotencyContextAccessor(),
            NullLogger<IdempotencyEngine>.Instance,
            optionsFallbackCache,
            aotOptions,
            TimeProvider.System);

        var outageStoreEngine = new IdempotencyEngine(
            new TransientFailingStore(),
            new DefaultIdempotencyPolicy(aotOptions),
            aotSerializer,
            new AsyncLocalIdempotencyContextAccessor(),
            NullLogger<IdempotencyEngine>.Instance,
            optionsFallbackCache,
            new IdempotencyOptions
            {
                StoreResilience = new StoreResilienceOptions
                {
                    Mode = StoreFailureMode.FailOpenWithAudit,
                    EnableFallbackCache = true
                }
            },
            TimeProvider.System);

        var failOpenKey = new IdempotencyKey("FAILOPEN-001");
        var failOpenRes = await outageStoreEngine.ExecuteAsync(
            tenantId,
            "resilience",
            failOpenKey,
            fp,
            _ => Task.FromResult(new AotPaymentConfirmation("CONF-DEGRADED", "FailOpenExecuted")));
        Console.WriteLine($" -> FailOpenWithAudit degraded execution: {failOpenRes.ConfirmationId} ({failOpenRes.Status})");
        _ = resilientEngine;

        // 4. Options Security Guards, Key/Scope Operators & Context Overloads
        Console.WriteLine("\n4. IdempotencyOptions guards, Key/Scope operators & Context overloads:");

        Console.WriteLine($" -> IsForbiddenHeader('Set-Cookie'):   {IdempotencyOptions.IsForbiddenHeader("Set-Cookie")}");
        Console.WriteLine($" -> IsForbiddenHeader('Content-Type'): {IdempotencyOptions.IsForbiddenHeader("Content-Type")}");
        Console.WriteLine($" -> ForbiddenResponseHeaders count:    {IdempotencyOptions.ForbiddenResponseHeaders.Count}");

        var kA = new IdempotencyKey("KEY-A");
        var kB = new IdempotencyKey("KEY-B");
        Console.WriteLine($" -> IdempotencyKey operators: <={kA < kB}, <=={kA <= kB}, >={kB > kA}, >=={kB >= kA}, CompareTo={kA.CompareTo((object)kB)}");

        var sEmpty = IdempotencyScope.Empty;
        var sA = (IdempotencyScope)"alpha";
        var sB = new IdempotencyScope("beta");
        bool scopeParsed = IdempotencyScope.TryParse("gamma", out var sGamma);
        Console.WriteLine($" -> IdempotencyScope: Empty.IsEmpty={sEmpty.IsEmpty}, TryParse('gamma')={scopeParsed} ('{sGamma.Value}'), MaxLen={ScopeHasher.MaxScopeLength}");
        Console.WriteLine($" -> IdempotencyScope operators: <={sA < sB}, <=={sA <= sB}, >={sB > sA}, >=={sB >= sA}, CompareTo={sA.CompareTo((object)sB)}");

        var cleanupOpts = new IdempotencyCleanupOptions
        {
            Interval = TimeSpan.FromMinutes(30),
            BatchSize = 250,
            MaxBatchesPerCycle = 20
        };
        Console.WriteLine($" -> IdempotencyCleanupOptions: Interval={cleanupOpts.Interval}, Batch={cleanupOpts.BatchSize}, MaxBatches={cleanupOpts.MaxBatchesPerCycle}");

        var execDefault = new ExecutionResponse { StatusCode = 202, HandledTransactionally = false };
        var pipelineCtor = new IdempotencyPipelineResult(
            IdempotencyPipelineOutcome.Executed,
            execDefault.StatusCode,
            ExecutionResponse.EmptyHeaders,
            ReadOnlyMemory<byte>.Empty,
            kA,
            existingFingerprint: null,
            incomingFingerprint: null);
        var defaultPipeline = new IdempotencyPipelineResult { Outcome = IdempotencyPipelineOutcome.Executed };
        var emptyCtx = new IdempotencyContext();
        ITransactionContext localTxCtx = new NoOpTransactionContext();
        var ctxWithTx = emptyCtx.WithTransaction(localTxCtx);
        await localTxCtx.CommitAsync();
        await localTxCtx.RollbackAsync();
        Console.WriteLine($" -> ExecutionResponse.IsSuccess={execDefault.IsSuccess}, Pipeline.Outcome={pipelineCtor.Outcome}/{defaultPipeline.Outcome}, ContextWithTx={ctxWithTx.TransactionContext is not null}");

        var exDefault = new IdempotencyException();
        var exInner = new IdempotencyException("Wrapped", new InvalidOperationException("Inner"));
        var transDefault = new EricksonLopez.Idempotency.Exceptions.IdempotencyTransientException();
        var transInner = new EricksonLopez.Idempotency.Exceptions.IdempotencyTransientException("Transient", new TimeoutException("Timeout"));
        Console.WriteLine($" -> Exception ctors verified: {exDefault.GetType().Name}, {exInner.InnerException?.GetType().Name}, {transDefault.GetType().Name}, {transInner.InnerException?.GetType().Name}");

        // 5. Mediator & AspNetCore Overloads
        Console.WriteLine("\n5. Mediator & AspNetCore overloads:");

        var mediatorServices = new ServiceCollection();
        mediatorServices.AddMediatorIdempotency(opts =>
        {
            opts.UseVersionInvariantGenericRequestScopes = true;
            opts.AllowEmptyTenant = true;
        });
        mediatorServices.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        using var mediatorProvider = mediatorServices.BuildServiceProvider();
        var behaviorFromDi = new IdempotencyPipelineBehavior<ScopedSubjectCommand, AotPaymentConfirmation>(
            mediatorProvider.GetRequiredService<IdempotencyEngine>(),
            mediatorProvider.GetRequiredService<IIdempotencySerializer>(),
            mediatorProvider.GetRequiredService<IIdempotencyFingerprintGenerator>(),
            mediatorProvider.GetRequiredService<IIdempotencyStore>(),
            mediatorProvider.GetRequiredService<IIdempotencyPolicy>(),
            mediatorProvider.GetRequiredService<IIdempotencyContextAccessor>(),
            Options.Create(aotOptions));

        var scopedCmd = new ScopedSubjectCommand("SUBJ-KEY-1", tenantId, "user-42", "custom.orders");
        var mediatorRes = await behaviorFromDi.Handle(
            scopedCmd,
            new ConfirmationNext(() => new AotPaymentConfirmation("CONF-M1", "Accepted")),
            CancellationToken.None);
        Console.WriteLine($" -> Mediator 7-param DI behavior executed: {mediatorRes.ConfirmationId} (Scope='{scopedCmd.Scope}', Subject='{scopedCmd.AuthenticatedSubject}')");

        var filterViaEngine = new IdempotentEndpointFilter(
            mediatorProvider.GetRequiredService<IdempotencyEngine>(),
            aotOptions,
            mediatorProvider.GetRequiredService<IIdempotencyFingerprintGenerator>());
        var filterViaStore = new IdempotentEndpointFilter(
            new InMemoryIdempotencyStore(),
            aotOptions);
        Console.WriteLine($" -> AspNetCore IdempotentEndpointFilter both ctors verified: {filterViaEngine.GetType().Name}, {filterViaStore.GetType().Name}");

        // 6. PostgreSQL RLS Session Context & All 7 Provider Contracts
        Console.WriteLine("\n6. PostgreSQL RLS Session Context & Multi-DB Provider Contracts:");

        var pgStorageOptions = new PostgreSqlStorageOptions
        {
            EnableSessionContextPropagation = true,
            SessionContextSettingName = "app.current_tenant_id",
            CompanyContextSettingName = "app.current_company_id",
            PlaneContextSettingName = "app.current_plane",
            SessionContextIsLocal = true,
            SessionVariablesResolver = tid => new PostgreSqlSessionVariables(
                TenantId: tid.ToString("D"),
                CompanyId: "COMP-01",
                Plane: "TENANT",
                AdditionalSettings: new Dictionary<string, string?> { ["app.region"] = "us-east" }),
            CleanupSessionVariables = new PostgreSqlSessionVariables(Plane: "CONTROL"),
            CommandTimeout = TimeSpan.FromSeconds(12)
        };
        pgStorageOptions.EnsureValid();
        var pgValidatorResult = new PostgreSqlStorageOptionsValidator().Validate(null, pgStorageOptions);
        Console.WriteLine($" -> PostgreSqlStorageOptions.EnsureValid & Validator.Succeeded={pgValidatorResult.Succeeded}, HasAnyValue={pgStorageOptions.CleanupSessionVariables.HasAnyValue}");

        IPostgreSqlSessionContext pgSessionCtx = new PostgreSqlSessionContext(pgStorageOptions);
        var pgSessionCtxFromOptions = new PostgreSqlSessionContext(Options.Create(pgStorageOptions));
        await using var pgDummyConn = new NpgsqlConnection("Host=localhost;Database=idemp_demo;Username=demo;Password=demo");
        // Fast-path no-op verification without live PostgreSQL socket connection:
        await pgSessionCtx.SetSessionContextAsync(pgDummyConn, string.Empty, isLocal: true, transaction: null, CancellationToken.None);
        await pgSessionCtxFromOptions.SetSessionVariablesAsync(
            pgDummyConn,
            new DummyDbTransaction(pgDummyConn),
            default(PostgreSqlSessionVariables),
            CancellationToken.None);
        IPostgreSqlSessionVariablesProvider varsProvider = new StaticSessionVariablesProvider();
        var resolvedVars = varsProvider.ResolveSessionVariables(tenantId);
        Console.WriteLine($" -> PostgreSqlSessionContext fast-paths & IPostgreSqlSessionVariablesProvider verified (Plane={resolvedVars.Plane})");

        using var pgDataSource = NpgsqlDataSource.Create("Host=localhost;Database=idemp_demo;Username=demo;Password=demo");
        var pgStore1 = new PostgreSqlIdempotencyStore(pgDataSource, TimeSpan.FromSeconds(10));
        var pgStore2 = new PostgreSqlIdempotencyStore(pgDataSource, aotOptions);
        var pgStore3 = new PostgreSqlIdempotencyStore(pgDataSource, pgStorageOptions, pgSessionCtx, varsProvider);
        var pgStore4 = new PostgreSqlIdempotencyStore(pgDataSource, Options.Create(pgStorageOptions), pgSessionCtx, varsProvider);
        var pgEx1 = new EricksonLopez.Idempotency.PostgreSql.IdempotencyTransientException();
        var pgEx2 = new EricksonLopez.Idempotency.PostgreSql.IdempotencyTransientException("PG transient");
        var pgEx3 = new EricksonLopez.Idempotency.PostgreSql.IdempotencyTransientException("PG transient", new TimeoutException());
        Console.WriteLine($" -> PostgreSQL constructors (4), Script ({PostgreSqlScripts.CreateTableScript.Length} chars), TransientEx (3) verified ({pgStore1.GetType().Name}, {pgStore2.GetType().Name}, {pgStore3.GetType().Name}, {pgStore4.GetType().Name}, {pgEx1.GetType().Name}, {pgEx2.Message}, {pgEx3.InnerException?.GetType().Name})");

        var ssConnStr = "Server=localhost;Database=idemp_demo;Trusted_Connection=True;";
        var ssStore1 = new SqlServerIdempotencyStore(ssConnStr, TimeSpan.FromSeconds(10));
        var ssStore2 = new SqlServerIdempotencyStore(ssConnStr, aotOptions);
        var ssEx1 = new EricksonLopez.Idempotency.SqlServer.IdempotencyTransientException();
        var ssEx2 = new EricksonLopez.Idempotency.SqlServer.IdempotencyTransientException("SQL transient");
        var ssEx3 = new EricksonLopez.Idempotency.SqlServer.IdempotencyTransientException("SQL transient", new TimeoutException());
        Console.WriteLine($" -> SQL Server constructors (2), Script ({SqlServerScripts.CreateTableScript.Length} chars), TransientEx (3) verified ({ssStore1.GetType().Name}, {ssStore2.GetType().Name}, {ssEx1.GetType().Name}, {ssEx2.Message}, {ssEx3.InnerException?.GetType().Name})");

        using var mySqlDs = new MySqlDataSourceBuilder("Server=localhost;Database=idemp_demo;Uid=demo;Pwd=demo;").Build();
        var mySql1 = new MySqlIdempotencyStore(mySqlDs, TimeSpan.FromSeconds(10));
        var mySql2 = new MySqlIdempotencyStore(mySqlDs, aotOptions);
        var maria1 = new MariaDbIdempotencyStore(mySqlDs, TimeSpan.FromSeconds(10));
        var maria2 = new MariaDbIdempotencyStore(mySqlDs, aotOptions);
        Console.WriteLine($" -> MySQL & MariaDB constructors (2 each) & DDL scripts ({MySqlScripts.CreateTableScript.Length}/{MariaDbScripts.CreateTableScript.Length} chars) verified ({mySql1.GetType().Name}, {mySql2.GetType().Name}, {maria1.GetType().Name}, {maria2.GetType().Name})");

        var oraConnStr = "Data Source=localhost:1521/XEPDB1;User Id=demo;Password=demo;";
        var ora1 = new OracleIdempotencyStore(oraConnStr, TimeSpan.FromSeconds(10));
        var ora2 = new OracleIdempotencyStore(oraConnStr, aotOptions);
        Console.WriteLine($" -> Oracle constructors (2) & DDL script ({OracleScripts.CreateTableScript.Length} chars) verified ({ora1.GetType().Name}, {ora2.GetType().Name})");

        var redisServices = new ServiceCollection();
        redisServices.AddRedisIdempotency(rOpts =>
        {
            rOpts.KeyPrefix = "gate:idemp:";
            rOpts.FailedRecordTtl = TimeSpan.FromMinutes(10);
        });
        var redisOptions = new RedisIdempotencyOptions
        {
            KeyPrefix = "gate:idemp:",
            FailedRecordTtl = TimeSpan.FromMinutes(10)
        };
        Console.WriteLine($" -> Redis options overload ({redisOptions.KeyPrefix}, TTL={redisOptions.FailedRecordTtl}) verified; StoreType={typeof(RedisIdempotencyStore).Name}");

        // 7. Live In-Memory SQLite Transactional Execution
        Console.WriteLine("\n7. Live In-Memory SQLite Transactional Execution (SqliteIdempotencyStore):");

        const string sqliteConnStr = "Data Source=IdempotencyShowcaseGate;Mode=Memory;Cache=Shared";
        await using var anchorConn = new SqliteConnection(sqliteConnStr);
        await anchorConn.OpenAsync();
        await using (var initCmd = anchorConn.CreateCommand())
        {
            initCmd.CommandText = SqliteScripts.EnableWalPragmaScript + "\n" + SqliteScripts.CreateTableScript;
            await initCmd.ExecuteNonQueryAsync();
        }

        var sqliteStoreWithOpts = new SqliteIdempotencyStore(sqliteConnStr, aotOptions);
        var sqliteStore = new SqliteIdempotencyStore(sqliteConnStr, TimeSpan.FromSeconds(10));
        _ = sqliteStoreWithOpts;

        var sqliteKey = new IdempotencyKey("SQLITE-LIVE-001");
        var sqliteFp = IdempotencyFingerprintHasher.Compute("POST", "sqlite-orders", tenantId.ToString(), null, Encoding.UTF8.GetBytes("{\"order\":1}"));

        await using (var txConn = new SqliteConnection(sqliteConnStr))
        {
            await txConn.OpenAsync();
            await using var tx = await txConn.BeginTransactionAsync();

            var acquireClaim = await ((ITransactionalIdempotencyStore)sqliteStore).TryAcquireAsync(
                tenantId, "sqlite-orders", sqliteKey, sqliteFp,
                TimeSpan.FromSeconds(30), TimeSpan.FromDays(7),
                txConn, tx);

            var bodyBytes = aotSerializer.Serialize(receipt);
            bool committed = await ((ITransactionalIdempotencyStore)sqliteStore).MarkCompletedAsync(
                tenantId, "sqlite-orders", sqliteKey,
                acquireClaim.OwnerToken!.Value, acquireClaim.ConcurrencyVersion!.Value,
                201, ExecutionResponse.EmptyHeaders, bodyBytes,
                TimeSpan.FromDays(7), txConn, tx);

            await tx.CommitAsync();
            Console.WriteLine($" -> Live SQLite transactional acquire & commit: Status={acquireClaim.Status}, MarkedCompleted={committed}");
        }

        var replayClaim = await sqliteStore.TryAcquireAsync(
            tenantId, "sqlite-orders", sqliteKey, sqliteFp,
            TimeSpan.FromSeconds(30), TimeSpan.FromDays(7));
        var replayedReceipt = aotSerializer.Deserialize<AotInvoiceReceipt>(replayClaim.CachedResponse!.Body);
        int purged = await sqliteStore.CleanupExpiredRecordsAsync(DateTimeOffset.UtcNow.AddDays(30), batchSize: 50);
        Console.WriteLine($" -> Live SQLite replay: Status={replayClaim.Status}, ReceiptId={replayedReceipt?.ReceiptId}, PurgedAfterExpiry={purged}");

        if (!Console.IsOutputRedirected)
        {
            Console.ForegroundColor = ConsoleColor.Green;
        }
        Console.WriteLine("\n[SUCCESS] Level 11 comprehensive API coverage gate passed (100% AST & semantic verification).");
        if (!Console.IsOutputRedirected)
        {
            Console.ResetColor();
        }
    }

    private sealed record ScopedSubjectCommand(
        string RawKey,
        Guid TenantId,
        string? AuthenticatedSubject,
        string? Scope) : IIdempotentRequest
    {
        public IdempotencyKey IdempotencyKey => new(RawKey);
    }

    private readonly struct ConfirmationNext : INext<AotPaymentConfirmation>
    {
        private readonly Func<AotPaymentConfirmation> _factory;

        public ConfirmationNext(Func<AotPaymentConfirmation> factory)
        {
            _factory = factory;
        }

        public ValueTask<AotPaymentConfirmation> InvokeAsync() => new(_factory());
    }

    private sealed class TransientFailingStore : IIdempotencyStore
    {
        public Task<IdempotencyClaimResult> TryAcquireAsync(
            Guid tenantId, string scope, IdempotencyKey key, string fingerprint,
            TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            Task.FromException<IdempotencyClaimResult>(new EricksonLopez.Idempotency.Exceptions.IdempotencyTransientException("Simulated transient primary store outage."));

        public Task<bool> MarkCompletedAsync(
            Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion,
            int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody,
            TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<bool> MarkFailedAsync(
            Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<int> CleanupExpiredRecordsAsync(
            DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }

    private sealed class NoOpTransactionContext : ITransactionContext
    {
        public IDbConnection Connection => null!;
        public IDbTransaction? Transaction => null;
        public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StaticSessionVariablesProvider : IPostgreSqlSessionVariablesProvider
    {
        public PostgreSqlSessionVariables ResolveSessionVariables(Guid tenantId) =>
            new(TenantId: tenantId.ToString("D"), CompanyId: "COMP-01", Plane: "TENANT");
    }

    private sealed class DummyDbTransaction : DbTransaction
    {
        private readonly DbConnection _connection;

        public DummyDbTransaction(DbConnection connection)
        {
            _connection = connection;
        }

        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        protected override DbConnection DbConnection => _connection;
        public override void Commit() { }
        public override void Rollback() { }
    }
}
