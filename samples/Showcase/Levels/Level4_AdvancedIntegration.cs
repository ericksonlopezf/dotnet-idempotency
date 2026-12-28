// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Mediator;
using EricksonLopez.Idempotency.Result;
using EricksonLopez.Idempotency.Testing;
using EricksonLopez.Mediator;
using EricksonLopez.Result;
using Microsoft.Extensions.Logging.Abstractions;

namespace EricksonLopez.Idempotency.Showcase.Levels;

public sealed class Level4AdvancedIntegration : ILevel
{
    public string Name => "Level 4 — Advanced Ecosystem Integration (Result & Mediator)";

    public string Description => "IdempotencyErrors (all factories), AsErrorResult<T>(), IdempotencyPipelineBehavior, ITransactionalIdempotencyStore atomic Outbox pattern.";

    public async Task ExecuteAsync()
    {
        // 1. IdempotencyErrors — all three factory methods
        Console.WriteLine("1. EricksonLopez.Result — IdempotencyErrors factory methods:");

        var conflictError = IdempotencyErrors.InFlightConflict("TX-001");
        var mismatchError = IdempotencyErrors.FingerprintMismatch("TX-001");
        var leaseLostError = IdempotencyErrors.LeaseLost("TX-001");
        var storeUnavailableError = IdempotencyErrors.StoreUnavailable("TX-001");
        var invalidKeyError = IdempotencyErrors.InvalidKey("TX-001", "must not contain control characters");

        Console.WriteLine($" -> InFlightConflict:    Code='{conflictError.Code}', Type={conflictError.Type}");
        Console.WriteLine($" -> FingerprintMismatch: Code='{mismatchError.Code}', Type={mismatchError.Type}");
        Console.WriteLine($" -> LeaseLost:           Code='{leaseLostError.Code}', Type={leaseLostError.Type}");
        Console.WriteLine($" -> StoreUnavailable:    Code='{storeUnavailableError.Code}', Type={storeUnavailableError.Type}");
        Console.WriteLine($" -> InvalidKey:          Code='{invalidKeyError.Code}', Type={invalidKeyError.Type}");

        // 2. AsErrorResult<T>() — IdempotencyClaimResult extension
        Console.WriteLine("\n2. IdempotencyResultExtensions.AsErrorResult<T>() — mapping claim results to Result<T>:");

        var store0 = new InMemoryIdempotencyStore();
        var key0 = new IdempotencyKey("RESULT-KEY-001");
        var fp0 = IdempotencyFingerprintHasher.Compute("POST", "scope0", Guid.Empty.ToString(), null, System.Text.Encoding.UTF8.GetBytes("{\"x\":1}"));

        // Acquire once
        _ = await store0.TryAcquireAsync(Guid.Empty, "scope0", key0, fp0, TimeSpan.FromSeconds(30), TimeSpan.FromDays(7));

        // Simulate fingerprint mismatch
        var mismatchedFp = IdempotencyFingerprintHasher.Compute("POST", "scope0", Guid.Empty.ToString(), null, System.Text.Encoding.UTF8.GetBytes("{\"x\":999}"));
        var mismatchClaim = await store0.TryAcquireAsync(Guid.Empty, "scope0", key0, mismatchedFp, TimeSpan.FromSeconds(30), TimeSpan.FromDays(7));

        var errorResult = mismatchClaim.AsErrorResult<TransferFundsResult>("RESULT-KEY-001");
        Console.WriteLine($" -> AsErrorResult on FingerprintMismatch: IsFailure={errorResult?.IsFailure}, Error={errorResult?.Error.Code}");

        // Simulate in-flight conflict: two concurrent acquires
        var store1 = new InMemoryIdempotencyStore();
        var key1 = new IdempotencyKey("RESULT-KEY-002");
        var fp1 = IdempotencyFingerprintHasher.Compute("POST", "scope1", Guid.Empty.ToString(), null, System.Text.Encoding.UTF8.GetBytes("{\"y\":1}"));
        _ = await store1.TryAcquireAsync(Guid.Empty, "scope1", key1, fp1, TimeSpan.FromSeconds(30), TimeSpan.FromDays(7));
        var conflictClaim = await store1.TryAcquireAsync(Guid.Empty, "scope1", key1, fp1, TimeSpan.FromSeconds(30), TimeSpan.FromDays(7));

        var conflictResult = conflictClaim.AsErrorResult<TransferFundsResult>("RESULT-KEY-002");
        Console.WriteLine($" -> AsErrorResult on InFlightConflict:   IsFailure={conflictResult?.IsFailure}, Error={conflictResult?.Error.Code}");

        // 3. IdempotencyPipelineBehavior
        Console.WriteLine("\n3. EricksonLopez.Mediator IdempotencyPipelineBehavior<TRequest, TResponse>:");

        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions();
        var policy = new DefaultIdempotencyPolicy(options);
        var serializer = new SystemTextJsonIdempotencySerializer();

        var pipelineBehavior = new IdempotencyPipelineBehavior<TransferFundsCommand, TransferFundsResult>(
            store, serializer, policy);

        int handlerInvocations = 0;
        var nextDelegate = new TransferNext(() =>
        {
            handlerInvocations++;
            return new TransferFundsResult("TX-MEDIATOR-1", 250.00m);
        });

        var command = new TransferFundsCommand("ACC-1", "ACC-2", 250.00m, "MEDIATOR-KEY-777");

        Console.WriteLine(" -> Sending TransferFundsCommand through Mediator pipeline (Call 1)...");
        var res1 = await pipelineBehavior.Handle(command, nextDelegate, CancellationToken.None);
        Console.WriteLine($"    TransactionId: {res1.TransactionId}, Handler Invocations: {handlerInvocations}");

        Console.WriteLine(" -> Sending TransferFundsCommand through Mediator pipeline (Call 2 - Replay)...");
        var res2 = await pipelineBehavior.Handle(command, nextDelegate, CancellationToken.None);
        Console.WriteLine($"    TransactionId: {res2.TransactionId}, Handler Invocations: {handlerInvocations}");

        if (handlerInvocations == 1)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine(" -> [SUCCESS] Mediator pipeline guaranteed single-execution!");
            Console.ResetColor();
        }

        // 4. AddMediatorIdempotency() — DI registration
        Console.WriteLine("\n4. AddMediatorIdempotency() — how to register via DI:");
        Console.WriteLine(@"
   services.AddMediatorIdempotency();
   // Internally: services.AddIdempotencyCore()
   //             services.TryAddScoped(typeof(IPipelineBehavior<,>),
   //                                   typeof(IdempotencyPipelineBehavior<,>));
   //
   // All commands implementing IIdempotentRequest are automatically guarded.
");

        // 5. ITransactionalIdempotencyStore — atomic Outbox pattern
        Console.WriteLine("5. ITransactionalIdempotencyStore — atomic Outbox + Idempotency pattern:");
        Console.WriteLine(@"
   // Sequence: BEGIN TX → Domain Mutation → Outbox Event → MarkCompleted → COMMIT TX

   await using var conn = await dataSource.OpenConnectionAsync(ct);
   await using var tx = await conn.BeginTransactionAsync(ct);

   // 1. Domain operation (e.g. Insert order)
   await domainRepository.SaveAsync(order, conn, tx, ct);

   // 2. Outbox event (dual-write prevention)
   await outboxWriter.WriteAsync(orderPlacedEvent, conn, tx, ct);

   // 3. Mark idempotency as completed within the SAME transaction AND verify fencing return:
   if (store is ITransactionalIdempotencyStore txStore)
   {
       var committed = await txStore.MarkCompletedAsync(
           tenantId, scope, key, ownerToken, version,
           statusCode, headers, body, retention,
           conn, tx, ct);
       if (!committed)
       {
           await tx.RollbackAsync(ct);
           throw new IdempotencyLeaseExpiredException(key.Value);
       }
   }

   await tx.CommitAsync(ct);

   // Supported in all 6 relational providers: PostgreSqlIdempotencyStore, SqlServerIdempotencyStore,
   // OracleIdempotencyStore, MySqlIdempotencyStore, MariaDbIdempotencyStore, and SqliteIdempotencyStore.
");

        // 6. Unified Pipeline Execution (ExecutePipelineAsync & IdempotencyPipelineResult)
        Console.WriteLine("6. IdempotencyEngine.ExecutePipelineAsync & IdempotencyPipelineResult factories:");
        var pipelineEngine = new IdempotencyEngine(
            store, policy, serializer, new AsyncLocalIdempotencyContextAccessor(), NullLogger<IdempotencyEngine>.Instance);
        var pipelineKey = new IdempotencyKey("PIPELINE-KEY-001");
        var pipelineFp = IdempotencyFingerprintHasher.Compute("POST", "pipeline-scope", Guid.Empty.ToString(), null, System.Text.Encoding.UTF8.GetBytes("{\"op\":1}"));

        var pipelineResult = await pipelineEngine.ExecutePipelineAsync(
            Guid.Empty,
            "pipeline-scope",
            pipelineKey,
            pipelineFp,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            _ => Task.FromResult(new ExecutionResponse(200, null, System.Text.Encoding.UTF8.GetBytes("{\"ok\":true}"))));

        var sampleExecResponse = new ExecutionResponse(201);
        var resExecuted = IdempotencyPipelineResult.FromExecuted(sampleExecResponse, pipelineKey);
        var resUncached = IdempotencyPipelineResult.FromUncached(new ExecutionResponse(500), pipelineKey);
        var resReplay = IdempotencyPipelineResult.FromReplay(null, pipelineKey);
        var resConflict = IdempotencyPipelineResult.FromConflict(pipelineKey);
        var resMismatch = IdempotencyPipelineResult.FromFingerprintMismatch(pipelineKey, "fp-a", "fp-b");
        Console.WriteLine($" -> ExecutePipelineAsync Outcome: {pipelineResult.Outcome} (IsSuccess={pipelineResult.IsSuccess})");
        Console.WriteLine($" -> Factories: FromExecuted={resExecuted.Outcome}, FromUncached={resUncached.Outcome}, FromReplay={resReplay.Outcome}, FromConflict={resConflict.Outcome}, FromFingerprintMismatch={resMismatch.Outcome}");

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("[SUCCESS] All Level 4 integrations demonstrated.");
        Console.ResetColor();
    }

    public readonly struct TransferNext : INext<TransferFundsResult>
    {
        private readonly Func<TransferFundsResult> _handler;

        public TransferNext(Func<TransferFundsResult> handler)
        {
            _handler = handler;
        }

        public ValueTask<TransferFundsResult> InvokeAsync() => new ValueTask<TransferFundsResult>(_handler());
    }

    public sealed record TransferFundsCommand(string FromAccount, string ToAccount, decimal Amount, string Key) : IIdempotentRequest
    {
        public IdempotencyKey IdempotencyKey => new IdempotencyKey(Key);

        public Guid TenantId => Guid.Empty;
    }

    public sealed record TransferFundsResult(string TransactionId, decimal Amount);
}
