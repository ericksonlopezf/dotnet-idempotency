# Asynchronous Messaging & At-Least-Once Delivery

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

---

## 1. At-Least-Once Delivery & Competing Consumer Hazards

Modern message brokers (Kafka, RabbitMQ, Azure Service Bus, Amazon SQS) operate under **at-least-once delivery** guarantees. In distributed microservices, network timeouts, broker ack drops, consumer rebalances, or consumer crash-restarts inevitably lead to redelivered messages:

```text
┌─────────────────┐       Deliver MessageId: "MSG-100"       ┌──────────────────┐
│                 ├─────────────────────────────────────────►│  Consumer Pod A  │
│                 │                                          │  (Executes OK)   │
│                 │◄─── Network Partition (ACK Lost!) ───────┤  (Crash / Drops) │
│ Message Broker  │                                          └──────────────────┘
│ (RabbitMQ / ASB)│
│                 │       Redeliver MessageId: "MSG-100"     ┌──────────────────┐
│                 ├─────────────────────────────────────────►│  Consumer Pod B  │
│                 │                                          │ (Duplicate Run!) │
└─────────────────┘                                          └──────────────────┘
```

Without an architectural idempotency barrier, consuming the duplicate message causes duplicate shipments, double billing, or corrupted domain state.

---

## 2. The Dual-Write Hazard in Asynchronous Consumers

When a message consumer attempts naive deduplication (e.g. checking a cache or writing to a separate store after committing the business transaction), it falls victim to the **dual-write problem**:

1. **False Execution / Duplicate Charge**: The domain transaction commits, but the consumer crashes before acknowledging or updating the deduplication store. The message is re-delivered, and the consumer processes the charge again.
2. **False Completion / Ghost Acknowledgement**: The deduplication record is written first, but the database transaction rolls back. A retry occurs, detects the deduplication record, and skips the operation—losing the business update forever.

---

## 3. Direct Message Consumer Pattern with `IdempotencyEngine`

For operations that communicate with external non-transactional downstream APIs (e.g. third-party fulfillment services), use `IdempotencyEngine` to guard execution:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Idempotency;

public sealed class ShippingNotificationConsumer
{
    private readonly IdempotencyEngine _engine;
    private readonly IShippingGateway _shippingGateway;

    public ShippingNotificationConsumer(IdempotencyEngine engine, IShippingGateway shippingGateway)
    {
        _engine = engine;
        _shippingGateway = shippingGateway;
    }

    public async Task ConsumeAsync(MessageEnvelope<ShipmentDispatchedEvent> envelope, CancellationToken cancellationToken)
    {
        var key = new IdempotencyKey(envelope.MessageId);
        var fingerprint = IdempotencyFingerprintHasher.Compute(
            "Consume",
            "ShippingNotification",
            envelope.TenantId.ToString(),
            null,
            envelope.RawPayloadBytes);

        var pipelineResult = await _engine.ExecutePipelineAsync(
            tenantId: envelope.TenantId,
            scope: "ShippingConsumer",
            key: key,
            fingerprint: fingerprint,
            leaseDuration: TimeSpan.FromSeconds(30),
            retentionDuration: TimeSpan.FromDays(7),
            executionDelegate: async _ =>
            {
                await _shippingGateway.NotifyCourierAsync(envelope.Message.TrackingNumber, cancellationToken);
                return new ExecutionResponse(200);
            },
            cancellationToken: cancellationToken);

        if (pipelineResult.IsReplay)
        {
            // Message was previously processed; acknowledge safely to broker
            return;
        }
    }
}

public sealed record MessageEnvelope<T>(Guid TenantId, string MessageId, byte[] RawPayloadBytes, T Message);
public sealed record ShipmentDispatchedEvent(string TrackingNumber);
public interface IShippingGateway { Task NotifyCourierAsync(string trackingNumber, CancellationToken ct); }
```

---

## 4. Atomic Transactional Consumer Pattern with `ITransactionalIdempotencyStore`

When the consumer mutates internal database state and publishes domain/integration events, use `ITransactionalIdempotencyStore` (implemented by PostgreSQL, SQL Server, MySQL, MariaDB, Oracle, and SQLite providers). This ensures that **message deduplication, domain mutation, and the Transactional Outbox commit in a single ACID transaction**:

```csharp
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Exceptions;

public sealed class ProcessPaymentConsumer
{
    private readonly ITransactionalIdempotencyStore _idempotencyStore;
    private readonly DbDataSource _dataSource; // NpgsqlDataSource, SqlConnection, etc.

    public ProcessPaymentConsumer(
        ITransactionalIdempotencyStore idempotencyStore,
        DbDataSource dataSource)
    {
        _idempotencyStore = idempotencyStore;
        _dataSource = dataSource;
    }

    public async Task ProcessAsync(MessageEnvelope<OrderPaymentCommand> envelope, CancellationToken cancellationToken)
    {
        var key = new IdempotencyKey(envelope.MessageId);
        var fingerprint = IdempotencyFingerprintHasher.Compute(
            "Consume",
            "ProcessPayment",
            envelope.TenantId.ToString(),
            null,
            envelope.RawPayloadBytes);

        // 1. Acquire lease outside transaction
        var claim = await _idempotencyStore.TryAcquireAsync(
            tenantId: envelope.TenantId,
            scope: "Payments",
            key: key,
            fingerprint: fingerprint,
            leaseDuration: TimeSpan.FromSeconds(30),
            retentionDuration: TimeSpan.FromDays(7),
            cancellationToken: cancellationToken);

        if (claim.Status == ClaimResultStatus.FingerprintMismatch)
        {
            throw new IdempotencyFingerprintMismatchException(key.Value, claim.ExistingFingerprint ?? string.Empty, fingerprint);
        }

        if (claim.IsReplay)
        {
            // Already processed and committed earlier. Safe broker ACK!
            return;
        }

        if (!claim.IsAcquired)
        {
            // Another worker currently holds active lease. Throw to trigger broker redelivery with backoff.
            throw new IdempotencyConflictException(key.Value);
        }

        // 2. Open connection and begin single atomic ACID transaction
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        try
        {
            // 3. Perform domain state mutation via Pure ADO.NET on the shared DbConnection + DbTransaction
            await using (var updateCmd = connection.CreateCommand())
            {
                updateCmd.Transaction = transaction;
                updateCmd.CommandText = "UPDATE orders SET payment_status = 'Captured', updated_at_utc = @Now WHERE order_id = @OrderId AND tenant_id = @TenantId";
                var pNow = updateCmd.CreateParameter(); pNow.ParameterName = "@Now"; pNow.Value = DateTimeOffset.UtcNow; updateCmd.Parameters.Add(pNow);
                var pOrd = updateCmd.CreateParameter(); pOrd.ParameterName = "@OrderId"; pOrd.Value = envelope.Message.OrderId; updateCmd.Parameters.Add(pOrd);
                var pTen = updateCmd.CreateParameter(); pTen.ParameterName = "@TenantId"; pTen.Value = envelope.TenantId; updateCmd.Parameters.Add(pTen);
                await updateCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            // 4. Stage Outbox event for downstream publication in the SAME transaction
            await using (var outboxCmd = connection.CreateCommand())
            {
                outboxCmd.Transaction = transaction;
                outboxCmd.CommandText = "INSERT INTO outbox_messages (id, tenant_id, event_type, payload, created_at_utc) VALUES (@Id, @TenantId, @EventType, @Payload, @CreatedAtUtc)";
                var pId = outboxCmd.CreateParameter(); pId.ParameterName = "@Id"; pId.Value = Guid.NewGuid(); outboxCmd.Parameters.Add(pId);
                var pTen = outboxCmd.CreateParameter(); pTen.ParameterName = "@TenantId"; pTen.Value = envelope.TenantId; outboxCmd.Parameters.Add(pTen);
                var pEvt = outboxCmd.CreateParameter(); pEvt.ParameterName = "@EventType"; pEvt.Value = "OrderPaymentCapturedEvent"; outboxCmd.Parameters.Add(pEvt);
                var pPay = outboxCmd.CreateParameter(); pPay.ParameterName = "@Payload"; pPay.Value = JsonSerializer.Serialize(new { envelope.Message.OrderId, envelope.Message.Amount }); outboxCmd.Parameters.Add(pPay);
                var pNow = outboxCmd.CreateParameter(); pNow.ParameterName = "@CreatedAtUtc"; pNow.Value = DateTimeOffset.UtcNow; outboxCmd.Parameters.Add(pNow);
                await outboxCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            // 5. Mark idempotency record COMPLETED within the SAME database transaction
            var marked = await _idempotencyStore.MarkCompletedAsync(
                tenantId: envelope.TenantId,
                scope: "Payments",
                key: key,
                ownerToken: claim.OwnerToken!.Value,
                concurrencyVersion: claim.ConcurrencyVersion!.Value,
                statusCode: 200,
                headers: new Dictionary<string, string[]>(),
                responseBody: ReadOnlyMemory<byte>.Empty,
                retentionDuration: TimeSpan.FromDays(7),
                connection: connection,
                transaction: transaction,
                cancellationToken: cancellationToken);

            if (!marked)
            {
                throw new IdempotencyLeaseExpiredException(key.Value);
            }

            // 6. Commit all operations atomically
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);

            // Mark lease failed so subsequent retries are immediate
            await _idempotencyStore.MarkFailedAsync(
                tenantId: envelope.TenantId,
                scope: "Payments",
                key: key,
                ownerToken: claim.OwnerToken!.Value,
                concurrencyVersion: claim.ConcurrencyVersion!.Value,
                cancellationToken: CancellationToken.None);

            throw;
        }
    }
}

public sealed record OrderPaymentCommand(string OrderId, decimal Amount);
```

---

## 5. MassTransit Consumer Integration Pattern

When integrating with [MassTransit](https://masstransit.io), encapsulate the idempotency claim inside a custom `IFilter<ConsumeContext<T>>` or directly in the consumer:

```csharp
using System;
using System.Threading.Tasks;
using EricksonLopez.Idempotency;
using MassTransit;

public sealed class MassTransitIdempotencyFilter<T> : IFilter<ConsumeContext<T>>
    where T : class
{
    private readonly IIdempotencyStore _store;

    public MassTransitIdempotencyFilter(IIdempotencyStore store)
    {
        _store = store;
    }

    public async Task Send(ConsumeContext<T> context, IPipe<ConsumeContext<T>> next)
    {
        var messageId = context.MessageId?.ToString() ?? Guid.NewGuid().ToString("N");
        var key = new IdempotencyKey(messageId);
        var tenantId = context.Headers.Get<Guid?>("TenantId") ?? Guid.Empty;

        var fingerprint = IdempotencyFingerprintHasher.Compute(
            "MassTransit",
            typeof(T).Name,
            tenantId.ToString(),
            null,
            System.Text.Encoding.UTF8.GetBytes(messageId));

        var claim = await _store.TryAcquireAsync(
            tenantId: tenantId,
            scope: typeof(T).Name,
            key: key,
            fingerprint: fingerprint,
            leaseDuration: TimeSpan.FromSeconds(45),
            retentionDuration: TimeSpan.FromDays(7),
            cancellationToken: context.CancellationToken);

        if (claim.IsReplay)
        {
            // Already processed; short-circuit pipeline to acknowledge message
            return;
        }

        if (!claim.IsAcquired)
        {
            // In-flight by competing instance; defer processing with retry
            throw new EricksonLopez.Idempotency.Exceptions.IdempotencyConflictException(key.Value);
        }

        try
        {
            await next.Send(context);

            var marked = await _store.MarkCompletedAsync(
                tenantId: tenantId,
                scope: typeof(T).Name,
                key: key,
                ownerToken: claim.OwnerToken!.Value,
                concurrencyVersion: claim.ConcurrencyVersion!.Value,
                statusCode: 200,
                headers: new System.Collections.Generic.Dictionary<string, string[]>(),
                responseBody: ReadOnlyMemory<byte>.Empty,
                retentionDuration: TimeSpan.FromDays(7),
                cancellationToken: context.CancellationToken);

            if (!marked)
            {
                throw new EricksonLopez.Idempotency.Exceptions.IdempotencyLeaseExpiredException(key.Value);
            }
        }
        catch
        {
            await _store.MarkFailedAsync(
                tenantId: tenantId,
                scope: typeof(T).Name,
                key: key,
                ownerToken: claim.OwnerToken!.Value,
                concurrencyVersion: claim.ConcurrencyVersion!.Value,
                cancellationToken: System.Threading.CancellationToken.None);

            throw;
        }
    }

    public void Probe(ProbeContext context) => context.CreateFilterScope("idempotency");
}
```

---

## 6. Wolverine Message Handler Integration Pattern

For [Wolverine](https://wolverine.netlify.app) message pipelines, middleware methods intercept the command or message context:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Idempotency;

public static class WolverineIdempotencyMiddleware
{
    public static async Task<HandlerContinuation> BeforeAsync(
        IIdempotencyStore store,
        IdempotentMessage message,
        CancellationToken cancellationToken)
    {
        var key = new IdempotencyKey(message.MessageId);
        var claim = await store.TryAcquireAsync(
            tenantId: message.TenantId,
            scope: "Wolverine",
            key: key,
            fingerprint: message.ComputeFingerprint(),
            leaseDuration: TimeSpan.FromSeconds(30),
            retentionDuration: TimeSpan.FromDays(7),
            cancellationToken: cancellationToken);

        if (claim.IsReplay)
        {
            // Stop handler execution and acknowledge message
            return HandlerContinuation.Stop;
        }

        if (!claim.IsAcquired)
        {
            // Triggers Wolverine retry policy with jitter
            throw new EricksonLopez.Idempotency.Exceptions.IdempotencyConflictException(key.Value);
        }

        return HandlerContinuation.Continue;
    }
}

public enum HandlerContinuation { Continue, Stop }
public abstract record IdempotentMessage(Guid TenantId, string MessageId)
{
    public abstract string ComputeFingerprint();
}
```

---

## 7. Poison Messages & Lease Expiration Mechanics

1. **Worker Crash Recovery**: If a consumer crashes while processing a message, its lease expires after `leaseDuration` (e.g. 30 seconds). When the broker redelivers the unacknowledged message to another consumer pod, `TryAcquireAsync` detects that `lease_expires_at_utc < @Now` and safely steals the lease, incrementing `concurrency_version`.
2. **Zombie Prevention**: If the crashed worker resumes unexpectedly, any attempt to commit via `MarkCompletedAsync` fails because its cached `concurrency_version` does not match the database.
3. **Dead Letter Queue (DLQ)**: If a message repeatedly fails business validation, `MarkFailedAsync` releases the lease, and the broker's retry limit routes the message to the DLQ.

---

## Related References

- [Transactional Store Participation](transaction-integration.md)
- [Lease Ownership & Fencing Tokens](leases.md)
- [Formal State Machine](state-machine.md)
- [ADR-011: Transactional Store Participation](adr/adr-011-transactional-store-participation.md)
