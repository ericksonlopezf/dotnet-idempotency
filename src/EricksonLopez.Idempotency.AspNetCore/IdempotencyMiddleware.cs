// Copyright © Erickson Lopez. MIT License.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Idempotency.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EricksonLopez.Idempotency.AspNetCore;

/// <summary>
/// Provides ASP.NET Core middleware that intercepts incoming HTTP requests to enforce idempotency semantics
/// by delegating execution, state machine transitions, locking, and replay handling to <see cref="IdempotencyEngine"/>.
/// </summary>
public sealed partial class IdempotencyMiddleware
{
    /// <summary>
    /// Ambient <see cref="HttpContext.Items"/> sentinel preventing self-deadlocking double acquisition when both
    /// <see cref="IdempotencyMiddleware"/> and <see cref="IdempotentEndpointFilter"/> are active on the same request.
    /// </summary>
    internal const string ActivePipelineItemKey = "EricksonLopez.Idempotency.AspNetCore.Active";

    private readonly RequestDelegate _next;

    /// <summary>
    /// Initializes a new instance of the <see cref="IdempotencyMiddleware"/> class with the specified next request delegate.
    /// </summary>
    /// <param name="next">The next middleware delegate in the HTTP execution pipeline.</param>
    /// <exception cref="ArgumentNullException"><paramref name="next"/> is <see langword="null"/>.</exception>
    public IdempotencyMiddleware(RequestDelegate next)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
    }

    /// <summary>
    /// Intercepts and processes the HTTP request to ensure idempotent execution.
    /// </summary>
    /// <param name="context">The <see cref="HttpContext"/> for the current request.</param>
    /// <param name="store">The persistence store for recording idempotency state.</param>
    /// <param name="optionsAccessor">The idempotency configuration options accessor.</param>
    /// <param name="contextAccessor">The optional idempotency ambient execution context accessor.</param>
    /// <param name="fingerprintGenerator">The optional SPI fingerprint generator.</param>
    /// <param name="keyProvider">The optional SPI idempotency key provider.</param>
    /// <param name="engine">The optional idempotency execution engine.</param>
    /// <param name="fallbackCache">The optional fallback cache for store failure resilience.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    /// <exception cref="InvalidOperationException">The effective retention duration configured via <see cref="IdempotentAttribute"/> is shorter than the effective lease duration.</exception>
    public async Task InvokeAsync(
        HttpContext context,
        IIdempotencyStore store,
        Microsoft.Extensions.Options.IOptions<IdempotencyOptions> optionsAccessor,
        IIdempotencyContextAccessor? contextAccessor = null,
        IIdempotencyFingerprintGenerator? fingerprintGenerator = null,
        IIdempotencyKeyProvider<HttpContext>? keyProvider = null,
        IdempotencyEngine? engine = null,
        IFallbackCache? fallbackCache = null)
    {
        var options = optionsAccessor?.Value ?? new IdempotencyOptions();
        fallbackCache ??= context.RequestServices?.GetService<IFallbackCache>();
        var logger = context.RequestServices?.GetService<ILogger<IdempotencyMiddleware>>() ?? NullLogger<IdempotencyMiddleware>.Instance;

        // Global kill-switch or nested re-entrancy guard: pass through without re-acquiring.
        if (!options.Enabled || context.Items.ContainsKey(ActivePipelineItemKey))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var endpoint = context.GetEndpoint();
        var idempotentAttr = endpoint?.Metadata.GetMetadata<IdempotentAttribute>();

        // Check [Idempotent(Enabled = false)] on endpoint: skip enforcement if disabled
        if (idempotentAttr is { Enabled: false })
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // 1. Resolve Idempotency Key via SPI key provider if available, otherwise fallback to request header
        IdempotencyKey? resolvedKey = null;
        if (keyProvider != null)
        {
            resolvedKey = await keyProvider.TryGetKeyAsync(context, context.RequestAborted).ConfigureAwait(false);
        }

        if (resolvedKey == null)
        {
            var hasHeader = context.Request.Headers.TryGetValue(options.HeaderName, out var rawKey) && !string.IsNullOrWhiteSpace(rawKey);

            if (idempotentAttr is null && IsSafeHttpMethod(context.Request.Method))
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            if (idempotentAttr is null && !options.RequireIdempotencyKey && !hasHeader)
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            if (!hasHeader)
            {
                if (idempotentAttr?.Required ?? options.RequireIdempotencyKey)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    context.Response.ContentType = "application/problem+json";
                    var problem = new IdempotencyProblemDetails(
                        "https://tools.ietf.org/html/rfc9110#section-15.5.1",
                        "Missing Idempotency Key",
                        400,
                        $"The '{options.HeaderName}' request header is mandatory for this operation.");
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(problem, IdempotencyJsonContext.Default.IdempotencyProblemDetails);
                    await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
                    return;
                }

                await _next(context).ConfigureAwait(false);
                return;
            }

            try
            {
                resolvedKey = new IdempotencyKey(rawKey.ToString());
            }
            catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                context.Response.ContentType = "application/problem+json";
                var problem = new IdempotencyProblemDetails(
                    "https://tools.ietf.org/html/rfc9110#section-15.5.1",
                    "Invalid Idempotency Key",
                    400,
                    ex.Message);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(problem, IdempotencyJsonContext.Default.IdempotencyProblemDetails);
                await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
                return;
            }
        }

        var key = resolvedKey.Value;

        // 2. Resolve Tenant
        var tenantId = ExtractTenantId(context, options);
        if (tenantId == Guid.Empty && !options.AllowEmptyTenant)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/problem+json";
            var problem = new IdempotencyProblemDetails(
                "https://tools.ietf.org/html/rfc9110#section-15.5.2",
                "Tenant Resolution Failed",
                401,
                "Tenant identifier could not be resolved from execution context and AllowEmptyTenant is false.");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(problem, IdempotencyJsonContext.Default.IdempotencyProblemDetails);
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        // 3. Resolve Scope & Subject
        var routeEndpoint = endpoint as Microsoft.AspNetCore.Routing.RouteEndpoint;
        var routePattern = routeEndpoint?.RoutePattern?.RawText;
        var rawScope = idempotentAttr?.Scope
            ?? (routePattern != null
                ? (routePattern.StartsWith('/') ? routePattern : "/" + routePattern)
                : (string.IsNullOrEmpty(context.Request.Path.Value) ? "/" : context.Request.Path.Value));
        var scope = NormalizeScope(rawScope);

        var subject = context.User?.FindFirst("sub")?.Value
            ?? context.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? context.User?.Identity?.Name;

        // 4. Validate payload size limits & buffer request body for fingerprinting (Feature #15)
        var maxBytes = options.MaxRequestBodySizeBytes;

        if (context.Request.ContentLength.HasValue && context.Request.ContentLength.Value > maxBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            context.Response.ContentType = "application/problem+json";
            var problem = new IdempotencyProblemDetails(
                "https://tools.ietf.org/html/rfc9110#section-15.5.14",
                "Payload Too Large",
                StatusCodes.Status413PayloadTooLarge,
                $"Request body size of {context.Request.ContentLength.Value} bytes exceeds the maximum allowed size of {maxBytes} bytes.");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(problem, IdempotencyJsonContext.Default.IdempotencyProblemDetails);
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var originalRequestBody = context.Request.Body;
        var replacedRequestBody = false;
        context.Request.EnableBuffering();
        using var bodyMemory = new MemoryStream();

        try
        {
            if (maxBytes > 0)
            {
                var buffer = ArrayPool<byte>.Shared.Rent(8192);
                try
                {
                    long totalRead = 0;
                    int bytesRead;
                    while ((bytesRead = await context.Request.Body.ReadAsync(buffer.AsMemory(0, buffer.Length), context.RequestAborted).ConfigureAwait(false)) > 0)
                    {
                        totalRead += bytesRead;
                        if (totalRead > maxBytes)
                        {
                            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                            context.Response.ContentType = "application/problem+json";
                            var problem = new IdempotencyProblemDetails(
                                "https://tools.ietf.org/html/rfc9110#section-15.5.14",
                                "Payload Too Large",
                                StatusCodes.Status413PayloadTooLarge,
                                $"Request body stream exceeds the maximum allowed size of {maxBytes} bytes.");
                            var problemBytes = JsonSerializer.SerializeToUtf8Bytes(problem, IdempotencyJsonContext.Default.IdempotencyProblemDetails);
                            await context.Response.Body.WriteAsync(problemBytes, context.RequestAborted).ConfigureAwait(false);
                            return;
                        }

                        await bodyMemory.WriteAsync(buffer.AsMemory(0, bytesRead), context.RequestAborted).ConfigureAwait(false);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            if (context.Request.Body.CanSeek)
            {
                context.Request.Body.Position = 0;
            }
            else
            {
                bodyMemory.Position = 0;
                context.Request.Body = bodyMemory;
                replacedRequestBody = true;
            }

            // 5. Generate fingerprint via SPI generator (binding concrete path + query when distinct from normalized scope)
            var hasher = fingerprintGenerator ?? new IdempotencyFingerprintHasher();
            ReadOnlySpan<byte> bodySpan = bodyMemory.TryGetBuffer(out var seg)
                ? seg.AsSpan()
                : bodyMemory.ToArray();

            var operationDescriptor = BuildOperationDescriptor(context.Request, scope);
            var fingerprint = hasher.GenerateFingerprint(
                operationDescriptor,
                scope,
                tenantId.ToString(),
                subject,
                bodySpan);

            var leaseDuration = idempotentAttr is { HasExplicitLeaseDuration: true }
                ? TimeSpan.FromSeconds(idempotentAttr.LeaseDurationSeconds)
                : options.DefaultLeaseDuration;
            var retentionDuration = idempotentAttr is { HasExplicitRetentionDuration: true }
                ? TimeSpan.FromDays(idempotentAttr.RetentionDurationDays)
                : options.DefaultRetentionDuration;
            if (retentionDuration < leaseDuration)
            {
                throw new InvalidOperationException(
                    $"Effective retention duration ({retentionDuration}) cannot be shorter than effective lease duration ({leaseDuration}).");
            }

            // 6. Resolve engine instance
            var engineLogger = context.RequestServices?.GetService<ILogger<IdempotencyEngine>>() ?? NullLogger<IdempotencyEngine>.Instance;
            var actualEngine = engine
                ?? (context.RequestServices?.GetService(typeof(IdempotencyEngine)) as IdempotencyEngine)
                ?? new IdempotencyEngine(
                    store,
                    new DefaultIdempotencyPolicy(options),
                    SystemTextJsonIdempotencySerializer.Create(options),
                    contextAccessor ?? new AsyncLocalIdempotencyContextAccessor(),
                    engineLogger,
                    fallbackCache,
                    options);

            // 7. Delegate state machine, locking, and replay handling to IdempotencyEngine.ExecutePipelineAsync
            var originalBodyStream = context.Response.Body;
            await using var capturedStream = new BoundedResponseCaptureStream(
                originalBodyStream,
                options.MaxResponseBodySizeBytes);

            var delegateEntered = false;
            var delegateCompleted = false;
            IdempotencyPipelineResult pipelineResult = null!;
            try
            {
                pipelineResult = await actualEngine.ExecutePipelineAsync(
                    tenantId,
                    scope,
                    key,
                    fingerprint,
                    leaseDuration,
                    retentionDuration,
                    async _ =>
                    {
                        context.Items[ActivePipelineItemKey] = true;
                        context.Response.Body = capturedStream;
                        delegateEntered = true;
                        try
                        {
                            await _next(context).ConfigureAwait(false);
                            delegateCompleted = true;

                            if (capturedStream.LimitExceeded && logger.IsEnabled(LogLevel.Warning))
                            {
                                var telemetryKey = options.EnableSensitiveDataLogging ? key.Value : IdempotencyDiagnostics.MaskKey(key.Value);
                                var sanitizedScope = IdempotencyDiagnostics.SanitizeScope(scope);
                                LogOversizedResponseBypassed(logger, telemetryKey, sanitizedScope, options.MaxResponseBodySizeBytes);
                            }

                            var responseMemory = capturedStream.GetCapturedMemory();

                            var headersToPersist = context.Response.Headers
                                .Where(h => options.IsHeaderCacheable(h.Key))
                                .ToDictionary(h => h.Key, h => h.Value.Select(v => v ?? string.Empty).ToArray());

                            return new ExecutionResponse
                            {
                                StatusCode = context.Response.StatusCode,
                                Headers = headersToPersist,
                                Body = responseMemory,
                                BypassCaching = capturedStream.LimitExceeded
                            };
                        }
                        finally
                        {
                            context.Response.Body = originalBodyStream;
                            context.Items.Remove(ActivePipelineItemKey);
                        }
                    },
                    context.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception ex) when (
                !delegateEntered &&
                !context.Response.HasStarted &&
                options.StoreResilience.Mode is StoreFailureMode.FailClosedGraceful or StoreFailureMode.FallbackCache &&
                ex is IdempotencyTransientException or System.Data.Common.DbException or TimeoutException)
            {
                if (fallbackCache != null && options.StoreResilience.EnableFallbackCache)
                {
                    var cacheKey = IdempotencyEngine.BuildCompositeCacheKey(tenantId, scope, key.Value);
                    if (fallbackCache.TryGet(cacheKey, out var fallbackEntry))
                    {
                        if (!string.Equals(fallbackEntry.Fingerprint, fingerprint, StringComparison.Ordinal))
                        {
                            IdempotencyDiagnostics.RecordFingerprintMismatch(IdempotencyDiagnostics.SanitizeScope(scope));
                            context.Response.StatusCode = StatusCodes.Status409Conflict;
                            context.Response.ContentType = "application/problem+json";
                            var problem = new IdempotencyProblemDetails(
                                "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                                "Idempotency Key Conflict",
                                409,
                                "Idempotency key mismatch: a previous request used the same key with different payload parameters.");
                            var bytes = JsonSerializer.SerializeToUtf8Bytes(problem, IdempotencyJsonContext.Default.IdempotencyProblemDetails);
                            await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
                            return;
                        }

                        context.Response.Headers["X-Idempotency-Replayed"] = "true";
                        foreach (var (hKey, hValues) in fallbackEntry.Headers)
                        {
                            if (options.IsHeaderCacheable(hKey))
                            {
                                context.Response.Headers[hKey] = hValues;
                            }
                        }

                        context.Response.StatusCode = fallbackEntry.StatusCode;
                        if (!fallbackEntry.Body.IsEmpty)
                        {
                            await context.Response.Body.WriteAsync(fallbackEntry.Body, context.RequestAborted).ConfigureAwait(false);
                        }
                        return;
                    }
                }

                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                var jitter = Random.Shared.Next(0, 3);
                context.Response.Headers.RetryAfter = (options.StoreResilience.StoreUnavailableRetryAfterSeconds + jitter).ToString(CultureInfo.InvariantCulture);
                context.Response.ContentType = "application/problem+json";
                var problem503 = new IdempotencyProblemDetails(
                    "https://tools.ietf.org/html/rfc9110#section-15.6.4",
                    "Idempotency Store Unavailable",
                    StatusCodes.Status503ServiceUnavailable,
                    "The idempotency subsystem is temporarily unable to guarantee single execution. Please retry shortly.");
                var problemBytes = JsonSerializer.SerializeToUtf8Bytes(problem503, IdempotencyJsonContext.Default.IdempotencyProblemDetails);
                await context.Response.Body.WriteAsync(problemBytes, context.RequestAborted).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (delegateCompleted && ex is not IdempotencyLeaseExpiredException)
            {
                if (logger.IsEnabled(LogLevel.Critical))
                {
                    var telemetryKey = options.EnableSensitiveDataLogging ? key.Value : IdempotencyDiagnostics.MaskKey(key.Value);
                    var sanitizedScope = IdempotencyDiagnostics.SanitizeScope(scope);
                    LogAmbiguousPostExecutionOutcome(logger, ex, telemetryKey, sanitizedScope);
                }
                throw;
            }

            // 8. Render outcome according to protocol specification
            switch (pipelineResult.Outcome)
            {
                case IdempotencyPipelineOutcome.FingerprintMismatch:
                    {
                        context.Response.StatusCode = StatusCodes.Status409Conflict;
                        context.Response.ContentType = "application/problem+json";
                        var problem = new IdempotencyProblemDetails(
                            "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                            "Idempotency Key Conflict",
                            409,
                            "Idempotency key mismatch: a previous request used the same key with different payload parameters.");
                        var bytes = JsonSerializer.SerializeToUtf8Bytes(problem, IdempotencyJsonContext.Default.IdempotencyProblemDetails);
                        await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
                        return;
                    }

                case IdempotencyPipelineOutcome.InFlightConflict:
                    {
                        context.Response.StatusCode = StatusCodes.Status409Conflict;
                        var baseSeconds = options.StoreResilience.DefaultInFlightRetryAfterSeconds;
                        context.Response.Headers.RetryAfter = baseSeconds.ToString(CultureInfo.InvariantCulture);
                        context.Response.ContentType = "application/problem+json";
                        var problem = new IdempotencyProblemDetails(
                            "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                            "Operation In Flight",
                            409,
                            "A concurrent request with the same idempotency key is currently processing.");
                        var bytes = JsonSerializer.SerializeToUtf8Bytes(problem, IdempotencyJsonContext.Default.IdempotencyProblemDetails);
                        await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
                        return;
                    }

                case IdempotencyPipelineOutcome.Replayed:
                    {
                        context.Response.Headers["X-Idempotency-Replayed"] = "true";
                        foreach (var (hKey, hValues) in pipelineResult.Headers)
                        {
                            if (options.IsHeaderCacheable(hKey))
                            {
                                context.Response.Headers[hKey] = hValues;
                            }
                        }

                        context.Response.StatusCode = pipelineResult.StatusCode;
                        if (!pipelineResult.Body.IsEmpty)
                        {
                            await context.Response.Body.WriteAsync(pipelineResult.Body, context.RequestAborted).ConfigureAwait(false);
                        }
                        return;
                    }

                case IdempotencyPipelineOutcome.Executed:
                case IdempotencyPipelineOutcome.UncachedFailure:
                default:
                    {
                        try
                        {
                            await capturedStream.FlushToTargetAsync(context.RequestAborted).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is OperationCanceledException || ex.GetType().Name == "ConnectionResetException")
                        {
                            // Client socket dropped during streaming; business operation already safely committed and recorded
                        }
                        return;
                    }
            }
        }
        finally
        {
            if (replacedRequestBody)
            {
                context.Request.Body = originalRequestBody;
            }
        }
    }

    /// <summary>
    /// Determines whether the HTTP method is RFC 9110 safe and should bypass mandatory global idempotency key enforcement
    /// when no <see cref="IdempotentAttribute"/> and no idempotency header are present.
    /// </summary>
    internal static bool IsSafeHttpMethod(string method) =>
        HttpMethods.IsGet(method) ||
        HttpMethods.IsHead(method) ||
        HttpMethods.IsOptions(method) ||
        HttpMethods.IsTrace(method);

    /// <summary>
    /// Builds the operation descriptor passed into request fingerprinting, preserving exact <c>Request.Method</c>
    /// wire compatibility when the concrete request path (plus query string) equals the normalized scope, while
    /// binding resolved route values and query parameters whenever they differ from the normalized scope.
    /// </summary>
    internal static string BuildOperationDescriptor(HttpRequest request, string normalizedScope)
    {
        var rawPath = string.IsNullOrEmpty(request.Path.Value) ? "/" : request.Path.Value!;
        var effectiveTarget = request.QueryString.HasValue
            ? string.Concat(rawPath, request.QueryString.Value)
            : rawPath;

        return string.Equals(effectiveTarget, normalizedScope, StringComparison.Ordinal)
            ? request.Method
            : string.Concat(request.Method, " ", effectiveTarget);
    }

    /// <summary>
    /// Normalizes scope to ensure it does not exceed the 64-character limit by deterministically hashing long identifiers.
    /// </summary>
    internal static string NormalizeScope(string rawScope) => ScopeHasher.Normalize(rawScope);

    /// <summary>
    /// Extracts the tenant identifier from the current HTTP context using the configured extractor delegate.
    /// Falls back to <c>HttpContext.Items["TenantId"]</c>, then to the <c>tenant_id</c> JWT claim,
    /// and finally returns <see cref="Guid.Empty"/> if no tenant can be resolved.
    /// </summary>
    internal static Guid ExtractTenantId(HttpContext httpContext, IdempotencyOptions options)
    {
        if (options.TenantIdExtractor is { } extractor)
            return extractor(httpContext);

        if (httpContext.Items.TryGetValue("TenantId", out var item) && item is Guid tenantGuid)
            return tenantGuid;

        var tenantClaim = httpContext.User?.FindFirst("tenant_id")?.Value;
        if (tenantClaim is not null && Guid.TryParse(tenantClaim, out var claimGuid))
            return claimGuid;

        return Guid.Empty;
    }

    [LoggerMessage(EventId = 101, Level = LogLevel.Warning, Message = "HTTP response for idempotency key {Key} in scope {Scope} exceeded MaxResponseBodySizeBytes ({MaxBytes} bytes) and bypassed response caching")]
    private static partial void LogOversizedResponseBypassed(ILogger logger, string key, string scope, long maxBytes);

    [LoggerMessage(EventId = 102, Level = LogLevel.Critical, Message = "Ambiguous post-execution persistence failure (UnknownOutcome) for idempotency key {Key} in scope {Scope} after downstream handler completed")]
    private static partial void LogAmbiguousPostExecutionOutcome(ILogger logger, Exception exception, string key, string scope);
}
