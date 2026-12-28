# Observability, OpenTelemetry & Distributed Tracing

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

---

## 1. OpenTelemetry Instruments

`EricksonLopez.Idempotency` is fully instrumented out of the box with OpenTelemetry Semantic Conventions using .NET `ActivitySource` and `Meter`.

- **ActivitySource Name**: `EricksonLopez.Idempotency`
- **Meter Name**: `EricksonLopez.Idempotency`

---

## 2. Metric Instruments

| Metric Name | Type | Unit | Description | Tags |
|---|---|---|---|---|
| `idempotency.requests` | Counter | `{request}` | Total idempotent operations processed. | `scope` |
| `idempotency.duplicates` | Counter | `{duplicate}` | Total duplicate requests detected. | `scope` |
| `idempotency.replayed` | Counter | `{replay}` | Total cached responses served. | `scope` |
| `idempotency.conflicts` | Counter | `{conflict}` | Total concurrent in-flight collisions. | `scope` |
| `idempotency.executions` | Counter | `{execution}` | Total original business executions. | `scope` |
| `idempotency.completed` | Counter | `{completed}` | Total operations successfully saved. | `scope` |
| `idempotency.failed` | Counter | `{failed}` | Total operations marked failed. | `scope` |
| `idempotency.fingerprint_mismatch` | Counter | `{mismatch}` | Total key reuse payload collisions. | `scope` |
| `idempotency.lease_loss` | Counter | `{lease_loss}` | Total completions rejected because the execution lease was lost or stolen. | `scope` |
| `idempotency.store_outage` | Counter | `{outage}` | Total primary idempotency store outages encountered. | `scope` |
| `idempotency.duration` | Histogram | `ms` | End-to-end operation execution duration. | `scope` |
| `idempotency.storage_latency` | Histogram | `ms` | Store interaction latency (`try_acquire`, `mark_completed`, `mark_failed`). | `operation` |

---

## 3. Distributed Tracing Spans

Every idempotent execution generates structured OpenTelemetry spans:

```text
Span: Idempotency.Execute
 ├── Tag: idempotency.scope = "payments"
 ├── Tag: idempotency.tenant_id = "3fa85f64-5717-4562-b3fc-2c963f66afa6"
 ├── Tag: idempotency.key = "PAY-***988" (masked by default unless EnableSensitiveDataLogging = true)
 ├── Tag: idempotency.status = "completed" / "replayed" / "conflict" / "fingerprint_mismatch" / "failed"
 ├── Tag: idempotency.replayed = true / false
 ├── Tag: http.status_code = 200
 └── Status: Ok / Error
```

---

## 4. OpenTelemetry Registration

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddSource("EricksonLopez.Idempotency")
        .AddOtlpExporter())
    .WithMetrics(metrics => metrics
        .AddMeter("EricksonLopez.Idempotency")
        .AddOtlpExporter());
```

---

## 5. Consumer-Callable Metric Methods

`IdempotencyDiagnostics` exposes two public methods intended for use by **custom store adapter authors**
and **application-level orchestrators** that bypass `IdempotencyEngine`:

```csharp
IdempotencyDiagnostics.RecordDuration(double milliseconds, string scope);
IdempotencyDiagnostics.RecordStorageLatency(double milliseconds, string operation);
```

> [!NOTE]
> When using `IdempotencyEngine`, `IdempotencyMiddleware`, or `IdempotentEndpointFilter`, all metrics
> (requests, replayed, duplicates, conflicts, executions, completed, failed, fingerprint mismatches, and execution durations)
> are emitted automatically with their corresponding `scope` tag.
>
> `RecordDuration` and `RecordStorageLatency` remain publicly accessible as additional instrumentation hooks
> for custom store adapters, outbox coordinators, and external pipeline handlers.
