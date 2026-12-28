# ADR-014: Pure .NET 10 LTS Target Framework Policy (`net10.0`) and Legacy Down-Level Rejection

## Status
Accepted

## Date
2026-12-20

**Status**: Accepted (Permanent Policy — v3.0.0 Baseline)  
**Date**: 2026-12-20  
**Author**: Erickson Lopez  
**Deciders**: Architecture Team  
**Tags**: target-framework, net10, lts, csharp-14, native-aot, backwards-compatibility

---

## Context

Enterprise evaluators and ecosystem consumers require deterministic clarity regarding the runtime baseline for `EricksonLopez.Idempotency`:

1. `.NET Standard 2.0` / `.NET Framework 4.8` — requested for legacy interoperability.
2. Pre-`.NET 10` runtimes — superseded down-level runtimes requiring conditional compilation (`#if`) and polyfills.
3. `.NET 10 LTS` (`net10.0`) — modern Long-Term Support runtime baseline across the `EricksonLopez.*` ecosystem.

The architectural motivations and tradeoffs are:
- Maintaining down-level multi-targeting introduces `#if` preprocessor branching, dead polyfill paths, slower build/pack pipelines, and restrictions on modern runtime primitives (`System.Threading.Lock`, `Convert.ToHexStringLower`, C# 14).
- `EricksonLopez.Idempotency` prioritizes **100% Native AOT compatibility, zero reflection, zero `#if` pollution, and uncompromising low-allocation execution**.

---

## Decision

1. **Pure `.NET 10 LTS` Single-TFM Baseline**: Starting in `v3.0.0`, `EricksonLopez.Idempotency` targets **`net10.0`** exclusively across all 13 published NuGet packages (`Directory.Build.props`, pinned via `global.json` to SDK `10.0.100` with `LangVersion=14.0` and `AnalysisLevel=10.0-recommended`).
2. **Permanent Rejection of Down-Level Multi-Targeting**: Multi-targeting for `.NET Standard 2.0`, `.NET Framework`, and pre-`.NET 10` runtimes is **strictly rejected** for runtime libraries (with `netstandard2.0` permitted exclusively in Roslyn analyzer/generator projects where required by compiler hosts).

---

## Reasoning

### 1. First-Class Native AOT, Trimming, and Runtime Primitives

Targeting pure `net10.0` unlocks modern BCL primitives without conditional compilation:

| Platform Target | Support Status in `EricksonLopez.Idempotency` v3.0+ | Native AOT Status |
|---|---|---|
| `.NET Standard 2.0` (Runtime Libraries) | ❌ REJECTED | NOT SUPPORTED |
| `.NET Framework 4.8` | ❌ REJECTED | NOT SUPPORTED |
| Pre-`.NET 10` Runtimes | ❌ SUPERSEDED (Dropped in v3.0.0) | Superseded |
| `.NET 10 LTS` (`net10.0`) | ✅ EXCLUSIVE TARGET (`net10.0`) | First-class, Full Ecosystem |

### 2. Zero Preprocessor Pollution & High-Performance BCL Primitives

`EricksonLopez.Idempotency` leverages pure `.NET 10` and C# 14 capabilities directly:

- `System.Text.Json` compile-time Source Generators (`IdempotencyJsonContext`) and reflection-free `JsonMetadataServices`.
- `SHA256.HashData` with `stackalloc` `Span<byte>` buffers and single-pass `Convert.ToHexStringLower`.
- `System.Threading.Lock` (`Lock.EnterScope()`) in `MemoryFallbackCache` eliminating object-header monitor inflation.
- `[LoggerMessage]` and `[GeneratedRegex]` compile-time source generators.

---

## Consequences

- **Positive**: Zero `#if` preprocessor branches in `src/`, smaller NuGet packages (`lib/net10.0` only), faster CI/pack verification, and full access to `.NET 10 LTS` performance improvements through November 2028.
- **Positive**: Zero compromise on Native AOT, trimming safety, and low-allocation execution.
- **Negative**: Applications remaining on older runtimes must remain on `2.x` until upgrading to `.NET 10 LTS`.

---

## Alternatives Considered

| Alternative | Verdict |
|---|---|
| `.NET Standard 2.0` targeting | REJECTED — Incompatible with Native AOT, Spans, and STJ source generators |
| Multi-targeting pre-`.NET 10` frameworks | SUPERSEDED IN v3.0.0 — Eliminated to remove `#if` branching and align with ecosystem-wide `.NET 10 LTS` convergence |
| Pure `.NET 10 LTS` (`net10.0`) | ACCEPTED — Aligns with ecosystem LTS baseline, C# 14, and Native AOT guarantees |

---

## References

- ADR-010: Native AOT Source Generators Strategy
- ADR-012: No Newtonsoft.Json Support
- `Directory.Build.props` — `<TargetFramework>net10.0</TargetFramework>`
- `global.json` — `10.0.100` (`latestFeature`)
- [.NET Support Policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core)
