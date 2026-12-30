# Performance, Low Allocations & High-Throughput Design

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

---

## 1. Performance Directives

`EricksonLopez.Idempotency` is engineered for ultra-high throughput and microsecond latency:

1. **Zero Unnecessary Heap Allocations**:
   - `IdempotencyKey` and `IdempotencyScope` are `readonly record struct` value types.
   - Stack-allocated `Span<byte>` buffers for SHA-256 hash operations.
   - Replay payload bytes stored and returned as `ReadOnlyMemory<byte>`.
2. **Minimal Database Roundtrips**:
   - Atomic `INSERT ... ON CONFLICT` performs claim and detection in a single database roundtrip.
   - Atomic lease stealing via `UPDATE ... RETURNING` updates version in one roundtrip.
3. **No Distributed Lock Overhead**:
   - Uses relational database engine guarantees rather than heavy distributed lock managers (ZooKeeper, Consul).

---

## 2. Benchmark Profiles

*BenchmarkDotNet v0.15.8 on .NET 10.0.14 (X64 RyuJIT x86-64-v2, Intel Core i7-3770 @ 3.40 GHz)*

| Benchmark (`EricksonLopez.Idempotency.Benchmarks`) | Mean | StdDev | Gen0 | Gen1 | Allocated |
|---|---:|---:|---:|---:|---:|
| **`StoreProviderBenchmarks.TryAcquireExistingCompletedKey`** | **400.9 ns** | 13.76 ns | 0.1602 | - | **672 B** |
| **`IdempotencyPipelineBenchmarks.CacheHitPath`** | **1.503 us** | 0.147 us | 0.2174 | - | **912 B** |
| **`FingerprintHasherBenchmarks.ComputeFingerprintSmall` (115 B)** | **1.573 us** | 0.094 us | 0.0362 | - | **152 B** |
| **`StoreProviderBenchmarks.AcquireAndCommitNewKey`** | **3.895 us** | 0.266 us | 0.1450 | 0.0725 | **912 B** |
| **`IdempotencyPipelineBenchmarks.CacheMissFirstExecution`** | **4.895 us** | 0.138 us | 0.3967 | 0.0992 | **2,683 B** |
| **`FingerprintHasherBenchmarks.ComputeFingerprintMedium` (4 KB)** | **10.547 us** | 0.284 us | 0.0305 | - | **152 B** |
| **`FingerprintHasherBenchmarks.ComputeFingerprintLarge` (64 KB)** | **147.261 us** | 4.627 us | - | - | **152 B** |

---

## 3. High-Load Optimization Tips

1. **Connection Pooling**: Use high-capacity connection pools for `NpgsqlDataSource` (e.g. `MaxPoolSize = 100`).
2. **Table Partitioning**: Partition `idempotency_records` when storing >50 million records monthly.
3. **Memory Buffering**: Ensure `EnableBuffering()` on HTTP request streams is recycled efficiently via `RecyclableMemoryStreamManager`.

---

## 4. Reproducing Benchmarks

All benchmarks are located in the `benchmarks/EricksonLopez.Idempotency.Benchmarks/` project.
To reproduce the results from section 2 on your own machine:

```bash
# Run all benchmarks in Release configuration
dotnet run --project benchmarks/EricksonLopez.Idempotency.Benchmarks \
    -c Release \
    -- --filter "*"

# Run only fingerprint benchmarks
dotnet run --project benchmarks/EricksonLopez.Idempotency.Benchmarks \
    -c Release \
    -- --filter "*Fingerprint*"

# Export results as Markdown and HTML
dotnet run --project benchmarks/EricksonLopez.Idempotency.Benchmarks \
    -c Release \
    -- --filter "*" --exporters markdown html
```

> [!NOTE]
> Results will vary based on hardware, OS, and .NET runtime version. The published figures above were obtained
> on `.NET 10.0.14` with `BenchmarkDotNet v0.15.8` on an Intel Core i7-3770 processor (X64 RyuJIT x86-64-v2; `benchmarks/results/baseline.json`).
> A subsequent CI snapshot (`benchmarks/results/EricksonLopez.Idempotency.Benchmarks.FingerprintHasherBenchmarks-report-github.md`, `.NET 10.0.16` / `.NET SDK 11.0.101`, AMD EPYC 9V45) recorded `ComputeFingerprintSmall = NA` (`DefaultJob` run issue), so `baseline.json` remains the reference steady-state baseline.
> Database integration benchmarks and container tests run via Testcontainers in `tests/EricksonLopez.Idempotency.IntegrationTests/`.
