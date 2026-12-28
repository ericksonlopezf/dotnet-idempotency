# Integration with EricksonLopez.Mediator

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

---

## 1. Scoped Pipeline Behavior with Struct Continuation

`EricksonLopez.Idempotency.Mediator` integrates with `EricksonLopez.Mediator` via a Scoped `sealed class` pipeline behavior (`TryAddScoped`) utilizing zero-allocation `where TNext : struct, INext<TResponse>` Mediator continuations:

```csharp
public sealed class IdempotencyPipelineBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
```

> **Note:** The behavior serializes `TRequest` via `IIdempotencySerializer` to compute the fingerprint on each invocation when `request is IIdempotentRequest` with a non-empty `IdempotencyKey`.
> This introduces a heap allocation proportional to the size of the request payload, while the Mediator continuation itself uses the value-type `where TNext : struct, INext<TResponse>` constraint (`IdempotencyPipelineBehavior` is a Scoped `sealed class`).

Commands that require idempotency implement the `IIdempotentRequest` interface:

```csharp
public interface IIdempotentRequest
{
    /// <summary>
    /// Gets the unique idempotency key associated with this request.
    /// </summary>
    IdempotencyKey IdempotencyKey { get; }

    /// <summary>
    /// Gets the tenant identifier for this request (or Guid.Empty in single-tenant systems).
    /// </summary>
    Guid TenantId { get; }
}
```

---

## 2. Modeling Idempotent Commands

```csharp
public sealed record CreatePaymentCommand(
    IdempotencyKey IdempotencyKey,
    Guid TenantId,
    Guid CustomerId,
    decimal Amount,
    string Currency) : IRequest<PaymentResponse>, IIdempotentRequest;
```

---

## 3. Pipeline Execution Flow

```mermaid
sequenceDiagram
    autonumber
    actor Caller
    participant Mediator as "IMediator"
    participant Behavior as "IdempotencyPipelineBehavior"
    participant Store as "IIdempotencyStore"
    participant Handler as "PaymentCommandHandler"

    Caller->>Mediator: "Send(CreatePaymentCommand)"
    Mediator->>Behavior: "Handle(command, next)"
    Behavior->>Store: "TryAcquireAsync(TenantId, Scope, Key, Fingerprint)"

    alt "Cached / Previously Succeeded"
        Store-->>Behavior: "ClaimStatus = CompletedReplay (CachedResponse)"
        Behavior-->>Caller: "Deserialized PaymentResponse (Cached)"
    else "In-Flight Conflict"
        Store-->>Behavior: "ClaimStatus = InFlightConflict"
        Behavior-->>Caller: "throws IdempotencyConflictException"
    else "Fingerprint Mismatch"
        Store-->>Behavior: "ClaimStatus = FingerprintMismatch"
        Behavior-->>Caller: "throws IdempotencyFingerprintMismatchException"
    else "Key Claim Acquired"
        Store-->>Behavior: "ClaimStatus = AcquiredNew"
        Behavior->>Handler: "next.InvokeAsync()"
        Handler->>Handler: "Execute Payment Domain Logic and Commit DB"
        Handler-->>Behavior: "PaymentResponse"
        Behavior->>Store: "MarkCompletedAsync(OwnerToken, Version, StatusCode, Headers, SerializedBody)"
        Behavior-->>Caller: "PaymentResponse"
    end
```

---

## 4. Service Registration

```csharp
services.AddMediator(cfg =>
{
    cfg.RegisterServicesFromAssembly(typeof(CreatePaymentCommand).Assembly);
});
services.AddMediatorIdempotency();
```
