# Response Capturing & Replay Mechanics

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

---

## 1. Response Replay Fundamentals

When an operation with an existing completed key is received, the system bypasses the business handler and replays the cached output.

To ensure client fidelity, the cached response captures:
1. **HTTP Status Code**: (e.g. `200 OK`, `201 Created`, `400 Bad Request`).
2. **Response Headers**: (e.g. `Content-Type`, `Location`, `ETag`).
3. **Response Body**: Serialized bytes stored as `ReadOnlyMemory<byte>`.
4. **Replay Header**: `X-Idempotency-Replayed: true` is attached to inform the caller that the result was served from cache.

---

## 2. In-Memory Stream Interception in ASP.NET Core

In `IdempotencyMiddleware` and `IdempotentEndpointFilter`, response capturing is bounded by `IdempotencyOptions.MaxResponseBodySizeBytes` using `BoundedResponseCaptureStream`. Once buffered writes exceed the limit, `BoundedResponseCaptureStream` flushes the buffer to the underlying `HttpResponse.Body`, clears internal memory, and streams remaining bytes directly in pass-through mode (skipping body caching to prevent LOH/OOM pressure):

```csharp
var originalBodyStream = context.Response.Body;
await using var capturedStream = new BoundedResponseCaptureStream(
    originalBodyStream,
    options.MaxResponseBodySizeBytes);
context.Response.Body = capturedStream;

try
{
    await _next(context).ConfigureAwait(false);
    await capturedStream.FlushToTargetAsync(context.RequestAborted).ConfigureAwait(false);

    if (!capturedStream.LimitExceeded)
    {
        var responseBytes = capturedStream.GetCapturedMemory();
        var headersToPersist = context.Response.Headers
            .Where(h => !h.Key.StartsWith(':') && options.IsHeaderCacheable(h.Key))
            .ToDictionary(h => h.Key, h => h.Value.Select(v => v ?? string.Empty).ToArray());

        await store.MarkCompletedAsync(
            tenantId,
            scope,
            key,
            claim.OwnerToken!.Value,
            claim.ConcurrencyVersion!.Value,
            context.Response.StatusCode,
            headersToPersist,
            responseBytes,
            retentionDuration,
            CancellationToken.None).ConfigureAwait(false);
    }
}
finally
{
    context.Response.Body = originalBodyStream;
}
```

---

## 3. Storage Safety and Size Limits

- Hop-by-hop headers (such as `Transfer-Encoding`, `Connection`) and HTTP/2 pseudo-headers are stripped before persistence.
- Large payload streaming operations can bypass body caching via policy configuration to conserve database storage.
