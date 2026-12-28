// Copyright © Erickson Lopez. MIT License.
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EricksonLopez.Idempotency.Tests;

/// <summary>
/// Empirical challenge suite for Milestone 3 (R4: Persistence, Native AOT Pure ADO.NET, Transactions & Resilience).
/// Adversarially stress-tests memory allocations, IncrementalHash thread-static reuse, ArrayPool buffer return,
/// AsyncLocal context lifecycle & leak prevention, and TransactionScope suppression under concurrency.
/// </summary>
public sealed class ChallengerM3AdversarialTests
{
    #region Reference Oracle

    private static string OracleHash(
        string operationName,
        string scope,
        string tenantId,
        string? authenticatedSubject,
        byte[] payloadBytes)
    {
        using var ms = new MemoryStream();
        void WriteString(string? val)
        {
            Span<byte> len = stackalloc byte[sizeof(int)];
            if (val is null)
            {
                BinaryPrimitives.WriteInt32LittleEndian(len, -1);
                ms.Write(len);
                return;
            }
            var bytes = Encoding.UTF8.GetBytes(val);
            BinaryPrimitives.WriteInt32LittleEndian(len, bytes.Length);
            ms.Write(len);
            ms.Write(bytes);
        }

        WriteString(operationName);
        WriteString(scope);
        WriteString(tenantId);
        WriteString(authenticatedSubject);

        Span<byte> payloadLen = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(payloadLen, payloadBytes.Length);
        ms.Write(payloadLen);
        if (payloadBytes.Length > 0)
        {
            ms.Write(payloadBytes);
        }

        var hash = SHA256.HashData(ms.ToArray());
        return Convert.ToHexString(hash);
    }

    #endregion

    #region Challenge Group 1: Memory & Allocation Invariants

    [Fact]
    public void Challenge1_IncrementalHash_HotPath_AllocatesZeroBytesBeyondReturnString()
    {
        var op = "POST /api/v1/payments";
        var scope = "payments";
        var tenant = Guid.NewGuid().ToString();
        var subject = "user-financial-1234";
        var body = "{\"amount\": 199.99, \"currency\": \"USD\", \"recipient\": \"acct_98765\"}"u8.ToArray();

        // 1. Warm up the current thread to initialize ThreadStatic IncrementalHash and JIT
        for (var i = 0; i < 100; i++)
        {
            _ = IdempotencyFingerprintHasher.Compute(op, scope, tenant, subject, body);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // 2. Measure allocations over 10,000 hot-path iterations
        const int iterations = 10_000;
        var startAllocatedBytes = GC.GetAllocatedBytesForCurrentThread();

        for (var i = 0; i < iterations; i++)
        {
            _ = IdempotencyFingerprintHasher.Compute(op, scope, tenant, subject, body);
        }

        var endAllocatedBytes = GC.GetAllocatedBytesForCurrentThread();
        var totalAllocated = endAllocatedBytes - startAllocatedBytes;
        var bytesPerCall = (double)totalAllocated / iterations;

        // In 64-bit .NET runtime, a 64-character string requires exactly 152 bytes:
        // (Header: 8 bytes, MT: 8 bytes, Length: 4 bytes, Chars: 128 bytes, NullTerm: 2 bytes, Padding: 2 bytes = 152 bytes).
        // Assert that per-call allocation strictly does not exceed 160 bytes, proving zero IncrementalHash or buffer allocations!
        bytesPerCall.Should().BeLessThanOrEqualTo(160,
            $"Hot path must only allocate the 64-character return string (~152 bytes). Observed: {bytesPerCall:F1} bytes/call.");
    }

    [Fact]
    public void Challenge2_ArrayPool_LargeStringsExceedingStackalloc_ReusesBuffersWithoutMemoryLeak()
    {
        // Construct inputs well exceeding the 256-byte stackalloc limit to trigger ArrayPool<byte>.Shared.Rent
        var largeOp = new string('O', 4_000);
        var largeScope = new string('S', 6_000);
        var largeTenant = new string('T', 8_000);
        var largeSubject = new string('U', 10_000);
        var largeBody = Encoding.UTF8.GetBytes(new string('B', 30_000));

        var expectedHash = OracleHash(largeOp, largeScope, largeTenant, largeSubject, largeBody);
        var actualHash = IdempotencyFingerprintHasher.Compute(largeOp, largeScope, largeTenant, largeSubject, largeBody);
        actualHash.Should().Be(expectedHash, "Fingerprint for oversized inputs must match independent reference oracle");

        // Execute 2,000 iterations. If ArrayPool rented buffers were leaked, memory would grow by >100 MB.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var memBefore = GC.GetTotalMemory(true);

        for (var i = 0; i < 2_000; i++)
        {
            var h = IdempotencyFingerprintHasher.Compute(largeOp, largeScope, largeTenant, largeSubject, largeBody);
            h.Should().Be(expectedHash);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var memAfter = GC.GetTotalMemory(true);
        var growthMb = (memAfter - memBefore) / (1024.0 * 1024.0);

        growthMb.Should().BeLessThan(8.0, "ArrayPool buffers must be properly returned to pool in finally block, avoiding memory growth.");
    }

    [Fact]
    public void Challenge3_IncrementalHash_MultiThreadedStress_DeterministicAndNoCrossThreadInterference()
    {
        const int threadCount = 20;
        const int iterationsPerThread = 1_000;
        var exceptions = new ConcurrentBag<Exception>();

        Parallel.For(0, threadCount, threadIndex =>
        {
            try
            {
                var op = $"OP-{threadIndex}";
                var scope = $"scope-{threadIndex}";
                var tenant = $"tenant-{threadIndex}";
                var subject = $"user-{threadIndex}";
                var payload = Encoding.UTF8.GetBytes($"thread-payload-{threadIndex}");

                var expectedHash = OracleHash(op, scope, tenant, subject, payload);

                for (var i = 0; i < iterationsPerThread; i++)
                {
                    var computed = IdempotencyFingerprintHasher.Compute(op, scope, tenant, subject, payload);
                    if (computed != expectedHash)
                    {
                        throw new InvalidOperationException(
                            $"Cross-thread interference detected on thread {threadIndex} iter {i}: got {computed}, expected {expectedHash}");
                    }
                }
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        });

        exceptions.Should().BeEmpty("All concurrent threads must maintain isolated ThreadStatic IncrementalHash states without corruption");
    }

    #endregion

    #region Challenge Group 2: AsyncLocal Context Lifecycle & Leak Prevention

    [Fact]
    public async Task Challenge4_AsyncLocal_ExecutionContextDoesNotRetainReferencesAfterPipelineCompletion()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions();
        var policy = new DefaultIdempotencyPolicy(options);
        var serializer = new SystemTextJsonIdempotencySerializer();
        var accessor = new AsyncLocalIdempotencyContextAccessor();
        var engine = new IdempotencyEngine(store, policy, serializer, accessor, NullLogger<IdempotencyEngine>.Instance);

        var tenantId = Guid.NewGuid();
        var scope = "orders";
        var key = new IdempotencyKey("k-async-lifecycle");
        var headers = new Dictionary<string, string[]>();
        var body = "success-body"u8.ToArray();

        accessor.IdempotencyContext.Should().BeNull();

        IdempotencyContext? observedInside = null;

        var result = await engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            "fp-async",
            TimeSpan.FromMinutes(1),
            TimeSpan.FromDays(1),
            ctx =>
            {
                observedInside = accessor.IdempotencyContext;
                return Task.FromResult(new ExecutionResponse(200, headers, body));
            });

        result.Outcome.Should().Be(IdempotencyPipelineOutcome.Executed);
        observedInside.Should().NotBeNull();
        observedInside!.TenantId.Should().Be(tenantId);
        observedInside.Key.Should().Be(key);

        // Core assertion: Accessor context MUST be null after pipeline completion
        accessor.IdempotencyContext.Should().BeNull("AsyncLocal context must be cleared to prevent memory leaks and context bleeding");
    }

    [Fact]
    public async Task Challenge5_AsyncLocal_ExecutionContextClearedEvenWhenDelegateThrows()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions();
        var policy = new DefaultIdempotencyPolicy(options);
        var serializer = new SystemTextJsonIdempotencySerializer();
        var accessor = new AsyncLocalIdempotencyContextAccessor();
        var engine = new IdempotencyEngine(store, policy, serializer, accessor, NullLogger<IdempotencyEngine>.Instance);

        var tenantId = Guid.NewGuid();
        var scope = "orders-fail";
        var key = new IdempotencyKey("k-async-throw");

        accessor.IdempotencyContext.Should().BeNull();

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            "fp-throw",
            TimeSpan.FromMinutes(1),
            TimeSpan.FromDays(1),
            ctx => throw new InvalidOperationException("Business failure simulation")));

        accessor.IdempotencyContext.Should().BeNull("AsyncLocal context must be cleared in finally even on unhandled exception");
    }

    [Fact]
    public async Task Challenge6_AsyncLocal_UnkeyedExecution_ClearsContextInFinally()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions();
        var policy = new DefaultIdempotencyPolicy(options);
        var serializer = new SystemTextJsonIdempotencySerializer();
        var accessor = new AsyncLocalIdempotencyContextAccessor();
        var engine = new IdempotencyEngine(store, policy, serializer, accessor, NullLogger<IdempotencyEngine>.Instance);

        accessor.IdempotencyContext.Should().BeNull();

        var result = await engine.ExecutePipelineAsync(
            Guid.NewGuid(),
            "unkeyed-scope",
            IdempotencyKey.Empty,
            "fp-none",
            TimeSpan.FromMinutes(1),
            TimeSpan.FromDays(1),
            ctx => Task.FromResult(new ExecutionResponse(200, new Dictionary<string, string[]>(), "unkeyed"u8.ToArray())));

        result.Outcome.Should().Be(IdempotencyPipelineOutcome.Executed);
        accessor.IdempotencyContext.Should().BeNull("Unkeyed execution must clear AsyncLocal context in finally block");
    }

    [Fact]
    public async Task Challenge7_AsyncLocal_Concurrent100Pipelines_NoContextLeakOrCrosstalk()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions();
        var policy = new DefaultIdempotencyPolicy(options);
        var serializer = new SystemTextJsonIdempotencySerializer();
        var accessor = new AsyncLocalIdempotencyContextAccessor();
        var engine = new IdempotencyEngine(store, policy, serializer, accessor, NullLogger<IdempotencyEngine>.Instance);

        var tasks = Enumerable.Range(0, 100).Select(async i =>
        {
            var tenantId = Guid.NewGuid();
            var key = new IdempotencyKey($"conc-key-{i}");
            var scope = $"scope-{i}";

            var res = await engine.ExecutePipelineAsync(
                tenantId,
                scope,
                key,
                $"fp-{i}",
                TimeSpan.FromMinutes(1),
                TimeSpan.FromDays(1),
                async ctx =>
                {
                    // Check context immediately
                    var current = accessor.IdempotencyContext;
                    current.Should().NotBeNull();
                    current!.TenantId.Should().Be(tenantId);
                    current.Key.Should().Be(key);

                    // Force asynchronous context transitions across threadpool threads
                    await Task.Yield();
                    await Task.Delay(Random.Shared.Next(1, 10));

                    // Check context after async yield
                    var currentAfter = accessor.IdempotencyContext;
                    currentAfter.Should().NotBeNull();
                    currentAfter!.TenantId.Should().Be(tenantId);
                    currentAfter.Key.Should().Be(key);

                    return new ExecutionResponse(200, new Dictionary<string, string[]>(), "ok"u8.ToArray());
                });

            res.Outcome.Should().Be(IdempotencyPipelineOutcome.Executed);
            accessor.IdempotencyContext.Should().BeNull("Caller context must see null context upon pipeline completion");
        });

        await Task.WhenAll(tasks);
        accessor.IdempotencyContext.Should().BeNull();
    }

    [Fact]
    public async Task Challenge8_AsyncLocal_SpawnedChildTask_CannotAccessContextAfterParentFinishes()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions();
        var policy = new DefaultIdempotencyPolicy(options);
        var serializer = new SystemTextJsonIdempotencySerializer();
        var accessor = new AsyncLocalIdempotencyContextAccessor();
        var engine = new IdempotencyEngine(store, policy, serializer, accessor, NullLogger<IdempotencyEngine>.Instance);

        Task<IdempotencyContext?>? backgroundTask = null;

        var result = await engine.ExecutePipelineAsync(
            Guid.NewGuid(),
            "bg-scope",
            new IdempotencyKey("bg-key"),
            "fp-bg",
            TimeSpan.FromMinutes(1),
            TimeSpan.FromDays(1),
            ctx =>
            {
                backgroundTask = Task.Run(async () =>
                {
                    // Wait for parent pipeline to finish and execute its finally block
                    await Task.Delay(50);
                    return accessor.IdempotencyContext;
                });

                return Task.FromResult(new ExecutionResponse(200, new Dictionary<string, string[]>(), "ok"u8.ToArray()));
            });

        result.Outcome.Should().Be(IdempotencyPipelineOutcome.Executed);
        accessor.IdempotencyContext.Should().BeNull();

        var childObservedContext = await backgroundTask!;
        childObservedContext.Should().BeNull(
            "Setting holder.Context = null prevents spawned child tasks from observing stale context even if holding AsyncLocal reference");
    }

    #endregion

    #region Challenge Group 3: TransactionScopeHelper Suppression Under Concurrency

    [Fact]
    public async Task Challenge9_TransactionScopeHelper_SuppressesAmbientTransaction_Across50ConcurrentTasks()
    {
        var tasks = Enumerable.Range(0, 50).Select(async i =>
        {
            using var scope = new TransactionScope(TransactionScopeOption.Required, TransactionScopeAsyncFlowOption.Enabled);
            Transaction.Current.Should().NotBeNull();

            var wasSuppressed = false;
            Func<CancellationToken, Task<DummyDbConnection>> openFunc = async ct =>
            {
                await Task.Yield();
                wasSuppressed = Transaction.Current is null;
                return new DummyDbConnection();
            };
            var conn = await TransactionScopeHelper.OpenAutonomousConnectionAsync(openFunc);

            wasSuppressed.Should().BeTrue("TransactionScopeHelper must suppress Transaction.Current during connection opening");
            Transaction.Current.Should().NotBeNull("Outer TransactionScope Transaction.Current must be restored upon completion");
            conn.Should().NotBeNull();
        });

        await Task.WhenAll(tasks);
    }

    #endregion

    #region Helpers

    private sealed class DummyDbConnection : DbConnection
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "dummy";
        public override string DataSource => "dummy";
        public override string ServerVersion => "1.0";
        public override ConnectionState State => ConnectionState.Open;

        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => null!;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbCommand CreateDbCommand() => null!;
    }

    #endregion
}
