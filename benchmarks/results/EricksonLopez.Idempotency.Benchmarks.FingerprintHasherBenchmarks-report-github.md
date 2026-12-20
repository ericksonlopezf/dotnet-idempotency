```

BenchmarkDotNet v0.15.8, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
Intel Xeon 6975P-C 3.90GHz, 1 CPU, 4 logical and 2 physical cores
.NET SDK 11.0.101
  [Host] : .NET 10.0.16 (10.0.16, 10.0.1626.57010), X64 RyuJIT x86-64-v4


```
| Method                  | Mean | Error | Ratio | RatioSD | Alloc Ratio |
|------------------------ |-----:|------:|------:|--------:|------------:|
| ComputeFingerprintSmall |   NA |    NA |     ? |       ? |           ? |

Benchmarks with issues:
  FingerprintHasherBenchmarks.ComputeFingerprintSmall: DefaultJob
