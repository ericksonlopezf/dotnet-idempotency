// Copyright © Erickson Lopez. MIT License.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Idempotency.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EricksonLopez.Idempotency.AspNetCore;

/// <summary>
/// Provides an endpoint filter that guards ASP.NET Core Minimal API endpoints with idempotency guarantees
/// by delegating execution, state machine transitions, locking, and replay handling to <see cref="IdempotencyEngine"/>.
/// </summary>
public sealed partial class IdempotentEndpointFilter : IEndpointFilter
{
    private readonly IdempotencyEngine _engine;
    private readonly IdempotencyOptions _options;
    private readonly IIdempotencyFingerprintGenerator _fingerprintGenerator;
    private readonly IIdempotencyKeyProvider<HttpContext>? _keyProvider;
    private readonly IFallbackCache? _fallbackCache;
    private readonly SystemTextJsonIdempotencySerializer _fallbackSerializer;

    /// <summary>
    /// Initializes a new instance of the <see cref="IdempotentEndpointFilter"/> class with the specified engine, options, fingerprint generator, and optional key provider.
    /// </summary>
    /// <param name="engine">The idempotency execution engine.</param>
    /// <param name="options">The idempotency configuration options.</param>
    /// <param name="fingerprintGenerator">The fingerprint generator SPI.</param>
    /// <param name="keyProvider">The optional idempotency key provider SPI.</param>
    /// <param name="fallbackCache">The optional fallback cache used during primary store outages.</param>
    /// <exception cref="ArgumentNullException"><paramref name="engine"/>, <paramref name="options"/>, or <paramref name="fingerprintGenerator"/> is <see langword="null"/>.</exception>
    [ActivatorUtilitiesConstructor]
    public IdempotentEndpointFilter(
        IdempotencyEngine engine,
        IdempotencyOptions options,
        IIdempotencyFingerprintGenerator fingerprintGenerator,
        IIdempotencyKeyProvider<HttpContext>? keyProvider = null,
        IFallbackCache? fallbackCache = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _fingerprintGenerator = fingerprintGenerator ?? throw new ArgumentNullException(nameof(fingerprintGenerator));
        _keyProvider = keyProvider;
        _fallbackCache = fallbackCache;
        _fallbackSerializer = SystemTextJsonIdempotencySerializer.Create(_options);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="IdempotentEndpointFilter"/> class with the specified store, options, and optional dependencies.
    /// </summary>
    /// <param name="store">The persistence store for recording idempotency state.</param>
    /// <param name="options">The idempotency configuration options.</param>
    /// <param name="contextAccessor">The optional ambient execution context accessor.</param>
    /// <param name="fingerprintGenerator">The optional fingerprint generator SPI.</param>
    /// <param name="keyProvider">The optional idempotency key provider SPI.</param>
    /// <param name="engine">The optional idempotency execution engine.</param>
    /// <param name="fallbackCache">The optional fallback cache used during primary store outages.</param>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> or <paramref name="options"/> is <see langword="null"/>.</exception>
    public IdempotentEndpointFilter(
        IIdempotencyStore store,
        IdempotencyOptions options,
        IIdempotencyContextAccessor? contextAccessor = null,
        IIdempotencyFingerprintGenerator? fingerprintGenerator = null,
        IIdempotencyKeyProvider<HttpContext>? keyProvider = null,
        IdempotencyEngine? engine = null,
        IFallbackCache? fallbackCache = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
        _fingerprintGenerator = fingerprintGenerator ?? new IdempotencyFingerprintHasher();
        _keyProvider = keyProvider;
        _fallbackCache = fallbackCache;
        _fallbackSerializer = SystemTextJsonIdempotencySerializer.Create(options);
        _engine = engine ?? new IdempotencyEngine(
            store,
            new DefaultIdempotencyPolicy(options),
            _fallbackSerializer,
            contextAccessor ?? new AsyncLocalIdempotencyContextAccessor(),
            NullLogger<IdempotencyEngine>.Instance,
            fallbackCache,
            options);
    }

    /// <summary>
    /// Intercepts the Minimal API endpoint invocation to enforce idempotency acquisition, response capture, and replay.
    /// </summary>
    /// <param name="context">The endpoint filter invocation context.</param>
    /// <param name="next">The next filter or endpoint handler delegate in the pipeline.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) endpoint invocation.
    /// The result contains the endpoint response object or a problem/replay <see cref="IResult"/>.
    /// </returns>
    /// <exception cref="InvalidOperationException">The effective retention duration configured via <see cref="IdempotentAttribute"/> is shorter than the effective lease duration.</exception>
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var httpContext = context.HttpContext;
        var logger = httpContext.RequestServices?.GetService<ILogger<IdempotentEndpointFilter>>() ?? NullLogger<IdempotentEndpointFilter>.Instance;

        // Global kill-switch or nested re-entrancy guard: pass through without re-acquiring.
        if (!_options.Enabled || httpContext.Items.ContainsKey(IdempotencyMiddleware.ActivePipelineItemKey))
        {
            return await next(context).ConfigureAwait(false);
        }

        var endpoint = httpContext.GetEndpoint();
        var idempotentAttr = endpoint?.Metadata.GetMetadata<IdempotentAttribute>();

        // Check [Idempotent(Enabled = false)] on endpoint: skip enforcement if disabled
        if (idempotentAttr is { Enabled: false })
        {
            return await next(context).ConfigureAwait(false);
        }

        // 1. Resolve Idempotency Key via SPI key provider if available, otherwise fallback to request header
        IdempotencyKey? resolvedKey = null;
        if (_keyProvider != null)
        {
            resolvedKey = await _keyProvider.TryGetKeyAsync(httpContext, httpContext.RequestAborted).ConfigureAwait(false);
        }

        if (resolvedKey == null)
        {
            if (!httpContext.Request.Headers.TryGetValue(_options.HeaderName, out var rawKey) ||
                string.IsNullOrWhiteSpace(rawKey))
            {
                if (idempotentAttr?.Required ?? _options.RequireIdempotencyKey)
                {
                    return Results.Problem(
                        detail: $"The '{_options.HeaderName}' request header is mandatory for this endpoint.",
                        statusCode: StatusCodes.Status400BadRequest,
                        title: "Missing Idempotency Key");
                }

                return await next(context).ConfigureAwait(false);
            }

            try
            {
                resolvedKey = new IdempotencyKey(rawKey.ToString());
            }
            catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException)
            {
                return Results.Problem(
                    detail: ex.Message,
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Invalid Idempotency Key");
            }
        }

        var key = resolvedKey.Value;

        // 2. Resolve Tenant
        var tenantId = IdempotencyMiddleware.ExtractTenantId(httpContext, _options);
        if (tenantId == Guid.Empty && !_options.AllowEmptyTenant)
        {
            return Results.Problem(
                detail: "Tenant identifier could not be resolved from execution context and AllowEmptyTenant is false.",
                statusCode: StatusCodes.Status401Unauthorized,
                title: "Tenant Resolution Failed");
        }

        // 3. Resolve Scope & Subject
        var routeEndpoint = endpoint as Microsoft.AspNetCore.Routing.RouteEndpoint;
        var routePattern = routeEndpoint?.RoutePattern?.RawText;
        var rawScope = idempotentAttr?.Scope
            ?? (routePattern != null
                ? (routePattern.StartsWith('/') ? routePattern : "/" + routePattern)
                : (string.IsNullOrEmpty(httpContext.Request.Path.Value) ? "/" : httpContext.Request.Path.Value));
        var scope = ScopeHasher.Normalize(rawScope);

        var subject = httpContext.User?.FindFirst("sub")?.Value
            ?? httpContext.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? httpContext.User?.Identity?.Name;

        // 4. Validate payload size limits & buffer request body for fingerprinting (Feature #15)
        var maxBytes = _options.MaxRequestBodySizeBytes;

        if (httpContext.Request.ContentLength.HasValue && httpContext.Request.ContentLength.Value > maxBytes)
        {
            return Results.Problem(
                detail: $"Request body size of {httpContext.Request.ContentLength.Value} bytes exceeds the maximum allowed size of {maxBytes} bytes.",
                statusCode: StatusCodes.Status413PayloadTooLarge,
                title: "Payload Too Large");
        }

        var originalRequestBody = httpContext.Request.Body;
        var replacedRequestBody = false;
        httpContext.Request.EnableBuffering();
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
                    while ((bytesRead = await httpContext.Request.Body.ReadAsync(buffer.AsMemory(0, buffer.Length), httpContext.RequestAborted).ConfigureAwait(false)) > 0)
                    {
                        totalRead += bytesRead;
                        if (totalRead > maxBytes)
                        {
                            return Results.Problem(
                                detail: $"Request body stream exceeds the maximum allowed size of {maxBytes} bytes.",
                                statusCode: StatusCodes.Status413PayloadTooLarge,
                                title: "Payload Too Large");
                        }

                        await bodyMemory.WriteAsync(buffer.AsMemory(0, bytesRead), httpContext.RequestAborted).ConfigureAwait(false);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            if (httpContext.Request.Body.CanSeek)
            {
                httpContext.Request.Body.Position = 0;
            }
            else
            {
                bodyMemory.Position = 0;
                httpContext.Request.Body = bodyMemory;
                replacedRequestBody = true;
            }

            // 5. Generate fingerprint via SPI generator (binding concrete path + query when distinct from normalized scope)
            ReadOnlySpan<byte> bodySpan = bodyMemory.TryGetBuffer(out var seg)
                ? seg.AsSpan()
                : bodyMemory.ToArray();

            var operationDescriptor = IdempotencyMiddleware.BuildOperationDescriptor(httpContext.Request, scope);
            var fingerprint = _fingerprintGenerator.GenerateFingerprint(
                operationDescriptor,
                scope,
                tenantId.ToString(),
                subject,
                bodySpan);

            var leaseDuration = idempotentAttr is { HasExplicitLeaseDuration: true }
                ? TimeSpan.FromSeconds(idempotentAttr.LeaseDurationSeconds)
                : _options.DefaultLeaseDuration;
            var retentionDuration = idempotentAttr is { HasExplicitRetentionDuration: true }
                ? TimeSpan.FromDays(idempotentAttr.RetentionDurationDays)
                : _options.DefaultRetentionDuration;
            if (retentionDuration < leaseDuration)
            {
                throw new InvalidOperationException(
                    $"Effective retention duration ({retentionDuration}) cannot be shorter than effective lease duration ({leaseDuration}).");
            }

            // 6. Execute pipeline in IdempotencyEngine
            var originalBodyStream = httpContext.Response.Body;
            await using var capturedStream = new BoundedResponseCaptureStream(
                originalBodyStream,
                _options.MaxResponseBodySizeBytes);
            object? endpointResult = null;
            var renderedIntoCapturedStream = false;
            var delegateEntered = false;
            var delegateCompleted = false;

            IdempotencyPipelineResult pipelineResult = null!;
            try
            {
                pipelineResult = await _engine.ExecutePipelineAsync(
                    tenantId,
                    scope,
                    key,
                    fingerprint,
                    leaseDuration,
                    retentionDuration,
                    async _ =>
                    {
                        httpContext.Items[IdempotencyMiddleware.ActivePipelineItemKey] = true;
                        httpContext.Response.Body = capturedStream;
                        delegateEntered = true;
                        try
                        {
                            endpointResult = await next(context).ConfigureAwait(false);
                            delegateCompleted = true;

                            ReadOnlyMemory<byte> responseMemory;
                            var bypassBodyLimit = false;

                            if (endpointResult is IResult httpResult)
                            {
                                await httpResult.ExecuteAsync(httpContext).ConfigureAwait(false);
                                renderedIntoCapturedStream = true;
                                responseMemory = capturedStream.GetCapturedMemory();
                            }
                            else if (endpointResult is string textResult && capturedStream.Length == 0 && !capturedStream.LimitExceeded)
                            {
                                var utf8Bytes = Encoding.UTF8.GetBytes(textResult);
                                if (utf8Bytes.LongLength <= _options.MaxResponseBodySizeBytes)
                                {
                                    responseMemory = utf8Bytes;
                                }
                                else
                                {
                                    responseMemory = ReadOnlyMemory<byte>.Empty;
                                    bypassBodyLimit = true;
                                }
                            }
                            else if (endpointResult is not null && capturedStream.Length == 0 && !capturedStream.LimitExceeded)
                            {
                                var httpJsonOptions = httpContext.RequestServices?.GetService<IOptions<JsonOptions>>()?.Value.SerializerOptions;
                                var runtimeType = endpointResult.GetType();
                                System.Text.Json.Serialization.Metadata.JsonTypeInfo? jsonTypeInfo = null;

                                if (httpJsonOptions?.TypeInfoResolver is not null)
                                {
                                    httpJsonOptions.TryGetTypeInfo(runtimeType, out jsonTypeInfo);
                                }

                                if (jsonTypeInfo is null && _fallbackSerializer.SerializerOptions.TypeInfoResolver is not null)
                                {
                                    _fallbackSerializer.SerializerOptions.TryGetTypeInfo(runtimeType, out jsonTypeInfo);
                                }

                                if (jsonTypeInfo is not null)
                                {
                                    if (string.IsNullOrEmpty(httpContext.Response.ContentType))
                                    {
                                        httpContext.Response.ContentType = "application/json; charset=utf-8";
                                    }

                                    await JsonSerializer.SerializeAsync(capturedStream, endpointResult, jsonTypeInfo, httpContext.RequestAborted).ConfigureAwait(false);
                                    renderedIntoCapturedStream = true;
                                }
                                else if (!JsonSerializer.IsReflectionEnabledByDefault)
                                {
                                    throw new NotSupportedException(
                                        $"No source-generated JsonTypeInfo metadata was found for Minimal API return type '{runtimeType}' in HttpJsonOptions or IdempotencyOptions.JsonTypeInfoResolvers.");
                                }

                                responseMemory = capturedStream.GetCapturedMemory();
                            }
                            else
                            {
                                responseMemory = capturedStream.GetCapturedMemory();
                            }

                            var exceeded = capturedStream.LimitExceeded || bypassBodyLimit;
                            if (exceeded && logger.IsEnabled(LogLevel.Warning))
                            {
                                var telemetryKey = _options.EnableSensitiveDataLogging ? key.Value : IdempotencyDiagnostics.MaskKey(key.Value);
                                var sanitizedScope = IdempotencyDiagnostics.SanitizeScope(scope);
                                LogOversizedResponseBypassed(logger, telemetryKey, sanitizedScope, _options.MaxResponseBodySizeBytes);
                            }

                            var headersToPersist = httpContext.Response.Headers
                                .Where(h => _options.IsHeaderCacheable(h.Key))
                                .ToDictionary(h => h.Key, h => h.Value.Select(v => v ?? string.Empty).ToArray());

                            return new ExecutionResponse
                            {
                                StatusCode = httpContext.Response.StatusCode,
                                Headers = headersToPersist,
                                Body = responseMemory,
                                BypassCaching = exceeded
                            };
                        }
                        finally
                        {
                            httpContext.Response.Body = originalBodyStream;
                            httpContext.Items.Remove(IdempotencyMiddleware.ActivePipelineItemKey);
                        }
                    },
                    httpContext.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception ex) when (
                !delegateEntered &&
                !httpContext.Response.HasStarted &&
                _options.StoreResilience.Mode is StoreFailureMode.FailClosedGraceful or StoreFailureMode.FallbackCache &&
                ex is IdempotencyTransientException or System.Data.Common.DbException or TimeoutException)
            {
                var activeFallbackCache = _fallbackCache ?? httpContext.RequestServices?.GetService<IFallbackCache>();
                if (activeFallbackCache != null && _options.StoreResilience.EnableFallbackCache)
                {
                    var cacheKey = IdempotencyEngine.BuildCompositeCacheKey(tenantId, scope, key.Value);
                    if (activeFallbackCache.TryGet(cacheKey, out var fallbackEntry))
                    {
                        if (!string.Equals(fallbackEntry.Fingerprint, fingerprint, StringComparison.Ordinal))
                        {
                            IdempotencyDiagnostics.RecordFingerprintMismatch(IdempotencyDiagnostics.SanitizeScope(scope));
                            return Results.Problem(
                                detail: "Idempotency key mismatch: a previous request used the same key with different payload parameters.",
                                statusCode: StatusCodes.Status409Conflict,
                                title: "Idempotency Key Conflict");
                        }

                        httpContext.Response.Headers["X-Idempotency-Replayed"] = "true";
                        foreach (var (hKey, hValues) in fallbackEntry.Headers)
                        {
                            if (_options.IsHeaderCacheable(hKey))
                            {
                                httpContext.Response.Headers[hKey] = hValues;
                            }
                        }

                        httpContext.Response.StatusCode = fallbackEntry.StatusCode;
                        if (!fallbackEntry.Body.IsEmpty)
                        {
                            await httpContext.Response.Body.WriteAsync(fallbackEntry.Body, httpContext.RequestAborted).ConfigureAwait(false);
                        }
                        return Results.Empty;
                    }
                }

                var jitter = Random.Shared.Next(0, 3);
                httpContext.Response.Headers.RetryAfter = (_options.StoreResilience.StoreUnavailableRetryAfterSeconds + jitter).ToString(CultureInfo.InvariantCulture);
                return Results.Problem(
                    detail: "The idempotency subsystem is temporarily unable to guarantee single execution. Please retry shortly.",
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Idempotency Store Unavailable");
            }
            catch (Exception ex) when (delegateCompleted && ex is not IdempotencyLeaseExpiredException)
            {
                if (logger.IsEnabled(LogLevel.Critical))
                {
                    var telemetryKey = _options.EnableSensitiveDataLogging ? key.Value : IdempotencyDiagnostics.MaskKey(key.Value);
                    var sanitizedScope = IdempotencyDiagnostics.SanitizeScope(scope);
                    LogAmbiguousPostExecutionOutcome(logger, ex, telemetryKey, sanitizedScope);
                }
                throw;
            }

            // 7. Render outcome according to protocol specification
            switch (pipelineResult.Outcome)
            {
                case IdempotencyPipelineOutcome.FingerprintMismatch:
                    {
                        return Results.Problem(
                            detail: "Idempotency key mismatch: a previous request used the same key with different payload parameters.",
                            statusCode: StatusCodes.Status409Conflict,
                            title: "Idempotency Key Conflict");
                    }

                case IdempotencyPipelineOutcome.InFlightConflict:
                    {
                        var baseSeconds = _options.StoreResilience.DefaultInFlightRetryAfterSeconds;
                        httpContext.Response.Headers.RetryAfter = baseSeconds.ToString(CultureInfo.InvariantCulture);
                        return Results.Problem(
                            detail: "A concurrent request with the same idempotency key is currently processing.",
                            statusCode: StatusCodes.Status409Conflict,
                            title: "Operation In Flight");
                    }

                case IdempotencyPipelineOutcome.Replayed:
                    {
                        httpContext.Response.Headers["X-Idempotency-Replayed"] = "true";
                        foreach (var (headerKey, headerValues) in pipelineResult.Headers)
                        {
                            if (_options.IsHeaderCacheable(headerKey))
                            {
                                httpContext.Response.Headers[headerKey] = headerValues;
                            }
                        }

                        httpContext.Response.StatusCode = pipelineResult.StatusCode;
                        if (!pipelineResult.Body.IsEmpty)
                        {
                            await httpContext.Response.Body.WriteAsync(pipelineResult.Body, httpContext.RequestAborted).ConfigureAwait(false);
                        }
                        return Results.Empty;
                    }

                case IdempotencyPipelineOutcome.Executed:
                case IdempotencyPipelineOutcome.UncachedFailure:
                default:
                    {
                        try
                        {
                            await capturedStream.FlushToTargetAsync(httpContext.RequestAborted).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is OperationCanceledException || ex.GetType().Name == "ConnectionResetException")
                        {
                            // Client socket disconnected during response streaming
                        }

                        return renderedIntoCapturedStream ? Results.Empty : endpointResult;
                    }
            }
        }
        finally
        {
            if (replacedRequestBody)
            {
                httpContext.Request.Body = originalRequestBody;
            }
        }
    }

    [LoggerMessage(EventId = 201, Level = LogLevel.Warning, Message = "HTTP response for idempotency key {Key} in scope {Scope} exceeded MaxResponseBodySizeBytes ({MaxBytes} bytes) and bypassed response caching")]
    private static partial void LogOversizedResponseBypassed(ILogger logger, string key, string scope, long maxBytes);

    [LoggerMessage(EventId = 202, Level = LogLevel.Critical, Message = "Ambiguous post-execution persistence failure (UnknownOutcome) for idempotency key {Key} in scope {Scope} after downstream endpoint completed")]
    private static partial void LogAmbiguousPostExecutionOutcome(ILogger logger, Exception exception, string key, string scope);
}
