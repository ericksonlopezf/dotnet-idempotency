// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace EricksonLopez.Idempotency.Benchmarks;

[MemoryDiagnoser]
public class ColdAndConcurrentBenchmarks
{
    public sealed class PaymentResponse
    {
        public string PaymentId { get; set; } = "pay-001";

        public decimal Amount { get; set; } = 250.00m;

        public string Status { get; set; } = "Completed";
    }

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly string _scope = "Checkouts";
    private readonly string _fingerprint = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";
    private InMemoryIdempotencyStore _sharedStore = null!;
    private IdempotencyEngine _sharedEngine = null!;
    private long _counter;

    /// <summary>
    /// Initializes shared in-memory stores and default idempotency engine configurations.
    /// </summary>
    [GlobalSetup]
    public void Setup()
    {
        _sharedStore = new InMemoryIdempotencyStore();
        var serializer = new SystemTextJsonIdempotencySerializer();
        var options = new IdempotencyOptions();
        var policy = new DefaultIdempotencyPolicy(options);
        var accessor = new AsyncLocalIdempotencyContextAccessor();
        var logger = NullLogger<IdempotencyEngine>.Instance;
        _sharedEngine = new IdempotencyEngine(_sharedStore, policy, serializer, accessor, logger);
    }

    [Benchmark]
    public async Task<PaymentResponse> ColdStartFreshEngineFirstRequest()
    {
        var store = new InMemoryIdempotencyStore();
        var serializer = new SystemTextJsonIdempotencySerializer();
        var options = new IdempotencyOptions();
        var policy = new DefaultIdempotencyPolicy(options);
        var accessor = new AsyncLocalIdempotencyContextAccessor();
        var logger = NullLogger<IdempotencyEngine>.Instance;
        var engine = new IdempotencyEngine(store, policy, serializer, accessor, logger);

        long id = Interlocked.Increment(ref _counter);
        var key = new IdempotencyKey($"cold-key-{id}");
        return await engine.ExecuteAsync(
            _tenantId,
            _scope,
            key,
            _fingerprint,
            ct => Task.FromResult(new PaymentResponse()),
            CancellationToken.None);
    }

    [Benchmark(Baseline = true)]
    public async Task<PaymentResponse> WarmPipelineSingleExecution()
    {
        long id = Interlocked.Increment(ref _counter);
        var key = new IdempotencyKey($"warm-key-{id}");
        return await _sharedEngine.ExecuteAsync(
            _tenantId,
            _scope,
            key,
            _fingerprint,
            ct => Task.FromResult(new PaymentResponse()),
            CancellationToken.None);
    }

    [Benchmark]
    public async Task<int> ConcurrentSameKeyContention10()
    {
        long id = Interlocked.Increment(ref _counter);
        var key = new IdempotencyKey($"contended-key-{id}");

        int winnerCount = 0;
        int conflictCount = 0;

        var tasks = new Task[10];
        for (int i = 0; i < 10; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                try
                {
                    await _sharedEngine.ExecuteAsync(
                        _tenantId,
                        _scope,
                        key,
                        _fingerprint,
                        async ct =>
                        {
                            await Task.Yield();
                            return new PaymentResponse();
                        },
                        CancellationToken.None);
                    Interlocked.Increment(ref winnerCount);
                }
                catch (IdempotencyConflictException)
                {
                    Interlocked.Increment(ref conflictCount);
                }
            });
        }

        await Task.WhenAll(tasks);
        return winnerCount;
    }

    [Benchmark]
    public async Task<int> ConcurrentUniqueKeys10()
    {
        var tasks = new Task[10];
        for (int i = 0; i < 10; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                long id = Interlocked.Increment(ref _counter);
                var key = new IdempotencyKey($"concurrent-unique-{id}");
                await _sharedEngine.ExecuteAsync(
                    _tenantId,
                    _scope,
                    key,
                    _fingerprint,
                    ct => Task.FromResult(new PaymentResponse()),
                    CancellationToken.None);
            });
        }

        await Task.WhenAll(tasks);
        return tasks.Length;
    }
}
