# Native AOT & Trimming Compatibility

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

---

## 1. Native AOT & Trimming Mandate

`EricksonLopez.Idempotency` is designed with **Native AOT Compatibility** as a core architectural constraint on `.NET 10 LTS` (`net10.0`): 11 of 13 packages are `Full` Native AOT compatible, `EricksonLopez.Idempotency.SqlServer` is `Partial` (`EX-AOT-PARTIAL`), and `EricksonLopez.Idempotency.Oracle` is `Incompatible` (`IsAotCompatible=false`).

In `Directory.Build.props`:

```xml
<PropertyGroup>
  <IsAotCompatible>true</IsAotCompatible>
  <EnableTrimAnalyzer>true</EnableTrimAnalyzer>
  <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
</PropertyGroup>
```

---

## 2. Zero Reflection & Source Generated JSON Contexts

Dynamic reflection during runtime serialization causes Native AOT trimming crashes.

To guarantee trimming safety, `SystemTextJsonIdempotencySerializer` and `AspNetCore` adapters use `System.Text.Json.Serialization.JsonSerializerContext`:

```csharp
[JsonSourceGenerationOptions(
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Dictionary<string, string[]>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string[]>))]
[JsonSerializable(typeof(IdempotencyProblemDetails))]
public sealed partial class IdempotencyJsonContext : JsonSerializerContext
{
}
```

> [!IMPORTANT]
> **Consumer Type Registration**: `SystemTextJsonIdempotencySerializer` guards `DefaultJsonTypeInfoResolver` strictly behind `JsonSerializer.IsReflectionEnabledByDefault`, so reflection metadata resolvers are **never instantiated** under `PublishAot=true`. In AOT-published applications, consumer types serialized through `IdempotencyEngine.ExecuteAsync<TResult>` **must be registered** in a source-generated `JsonSerializerContext` added to `IdempotencyOptions.JsonTypeInfoResolvers` (and `ResultJsonTypeInfoResolver` when wrapping payloads in `Result<T>`). The library's own internal types are 100% AOT-safe out of the box.

---

## 3. AOT Provider Compatibility Matrix

Not all storage providers are equally AOT-compatible. The following table summarizes the compatibility
status:

| Package | Native AOT Compatible | Notes |
|---|---|---|
| `EricksonLopez.Idempotency.Abstractions` | ✅ Yes | Pure contracts, value objects, and source-generated `IdempotencyJsonContext` |
| `EricksonLopez.Idempotency` (core) | ✅ Yes | Zero reflection in AOT (`JsonSerializer.IsReflectionEnabledByDefault` guard) |
| `EricksonLopez.Idempotency.AspNetCore` | ✅ Yes | Zero reflection, source-generated JSON & `JsonTypeInfo` streaming |
| `EricksonLopez.Idempotency.Mediator` | ✅ Yes | Zero reflection, Scoped `sealed class` behavior with struct `INext<TResponse>` continuation |
| `EricksonLopez.Idempotency.Result` | ✅ Yes | Reflection-free `ResultJsonTypeInfoResolver` via `JsonMetadataServices` |
| `EricksonLopez.Idempotency.PostgreSql` | ✅ Yes | Pure ADO.NET over Npgsql `11.0.0` |
| `EricksonLopez.Idempotency.SqlServer` | ⚠️ Partial (`EX-AOT-PARTIAL`) | Pure ADO.NET over `Microsoft.Data.SqlClient 7.1.0` (`IsAotCompatible=true` in MSBuild; excluded from `AotSmokeTest` due to driver trimming/AOT reflection fallback paths) |
| `EricksonLopez.Idempotency.Sqlite` | ✅ Yes | Pure ADO.NET over Microsoft.Data.Sqlite `11.0.1` |
| `EricksonLopez.Idempotency.MySql` | ✅ Yes | Pure ADO.NET over MySqlConnector `3.1.0` |
| `EricksonLopez.Idempotency.MariaDb` | ✅ Yes | Pure ADO.NET over MySqlConnector `3.1.0` |
| `EricksonLopez.Idempotency.Redis` | ✅ Yes | Atomic Lua + source-generated `RedisIdempotencyJsonContext` |
| `EricksonLopez.Idempotency.Oracle` | ⚠️ **NO** | `<IsAotCompatible>false</IsAotCompatible>` because `Oracle.ManagedDataAccess.Core` uses runtime reflection internally |
| `EricksonLopez.Idempotency.Testing` | ✅ Yes | In-memory tuple dictionary, no native dependencies |

> [!WARNING]
> **Oracle AOT Limitation**: `EricksonLopez.Idempotency.Oracle` is **not Native AOT compatible** because
> `Oracle.ManagedDataAccess.Core` uses reflection internally. Do NOT use this package in applications
> published with `PublishAot=true`. For Oracle databases in AOT environments, track
> [Oracle issue tracker](https://github.com/oracle/dotnet-db-samples) for future AOT support.

---

## 4. AOT Compilation Verification

To publish and test Native AOT compilation:

```bash
dotnet publish tests/EricksonLopez.Idempotency.AotSmokeTest/EricksonLopez.Idempotency.AotSmokeTest.csproj \
    -c Release \
    -r win-x64
```
Expected output: **0 Trimming Warnings, 0 AOT Compatibility Warnings.**

> [!NOTE]
> Do not include the Oracle provider project in AOT publish commands.
> The AOT Smoke Test (`tests/EricksonLopez.Idempotency.AotSmokeTest/`) specifically excludes the Oracle provider to maintain a green AOT baseline.
