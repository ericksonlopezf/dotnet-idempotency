// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Idempotency.Exceptions;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Trace;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Coordinates the execution workflow and state machine transitions for idempotent operations.
/// </summary>
public sealed partial class IdempotencyEngine
{
    private readonly IIdempotencyStore _store;
    private readonly IIdempotencyPolicy _policy;
    private readonly IIdempotencySerializer _serializer;
    private readonly IIdempotencyContextAccessor _contextAccessor;
    private readonly ILogger<IdempotencyEngine> _logger;
    private readonly IFallbackCache? _fallbackCache;
    private readonly IdempotencyOptions? _options;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="IdempotencyEngine"/> class with the specified dependencies.
    /// </summary>
    /// <param name="store">The persistence store for recording idempotency state.</param>
    /// <param name="policy">The evaluation policy determining lease and retention rules.</param>
    /// <param name="serializer">The serializer used for response caching.</param>
    /// <param name="contextAccessor">The accessor for current idempotency context.</param>
    /// <param name="logger">The logger for diagnostics and runtime events.</param>
    /// <param name="fallbackCache">An optional fallback cache used during primary store outages.</param>
    /// <exception cref="ArgumentNullException"><paramref name="store"/>, <paramref name="policy"/>, <paramref name="serializer"/>, <paramref name="contextAccessor"/>, or <paramref name="logger"/> is <see langword="null"/>.</exception>
    public IdempotencyEngine(
        IIdempotencyStore store,
        IIdempotencyPolicy policy,
        IIdempotencySerializer serializer,
        IIdempotencyContextAccessor contextAccessor,
        ILogger<IdempotencyEngine> logger,
        IFallbackCache? fallbackCache = null)
        : this(store, policy, serializer, contextAccessor, logger, fallbackCache, null, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="IdempotencyEngine"/> class with full options and deterministic time provider support.
    /// </summary>
    /// <param name="store">The persistence store for recording idempotency state.</param>
    /// <param name="policy">The evaluation policy determining lease and retention rules.</param>
    /// <param name="serializer">The serializer used for response caching.</param>
    /// <param name="contextAccessor">The accessor for current idempotency context.</param>
    /// <param name="logger">The logger for diagnostics and runtime events.</param>
    /// <param name="fallbackCache">An optional fallback cache used during primary store outages.</param>
    /// <param name="options">Optional global idempotency options governing resilience and PII logging.</param>
    /// <param name="timeProvider">Optional time provider used for deterministic fallback cache timestamps.</param>
    /// <exception cref="ArgumentNullException"><paramref name="store"/>, <paramref name="policy"/>, <paramref name="serializer"/>, <paramref name="contextAccessor"/>, or <paramref name="logger"/> is <see langword="null"/>.</exception>
    public IdempotencyEngine(
        IIdempotencyStore store,
        IIdempotencyPolicy policy,
        IIdempotencySerializer serializer,
        IIdempotencyContextAccessor contextAccessor,
        ILogger<IdempotencyEngine> logger,
        IFallbackCache? fallbackCache,
        IdempotencyOptions? options,
        TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
        _contextAccessor = contextAccessor ?? throw new ArgumentNullException(nameof(contextAccessor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _fallbackCache = fallbackCache;
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Executes an operation through the unified idempotency pipeline, returning an <see cref="IdempotencyPipelineResult"/>.
    /// </summary>
    /// <param name="tenantId">The unique tenant identifier.</param>
    /// <param name="scope">The functional scope of the operation.</param>
    /// <param name="key">The idempotency key.</param>
    /// <param name="fingerprint">The cryptographic fingerprint of the request.</param>
    /// <param name="leaseDuration">The duration of the execution lease.</param>
    /// <param name="retentionDuration">The retention duration of the completed record.</param>
    /// <param name="executionDelegate">The operation delegate to execute if ownership is acquired.</param>
    /// <param name="cancellationToken">A token that can be used to cancel the asynchronous operation.</param>
    /// <returns>A task representing the pipeline result.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="executionDelegate"/> is <see langword="null"/>, or <paramref name="executionDelegate"/> returned <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="scope"/> is <see langword="null"/>, empty, or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The resolved lease or retention duration is non-positive, or the retention duration is shorter than the lease duration.</exception>
    /// <exception cref="InvalidOperationException">Shared transactional completion or failure recording was requested with a store that does not implement <see cref="ITransactionalIdempotencyStore"/> or with a non-open database connection.</exception>
    /// <exception cref="IdempotencyLeaseExpiredException">The lease expired before completion could be finalized.</exception>
    public async Task<IdempotencyPipelineResult> ExecutePipelineAsync(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        string fingerprint,
        TimeSpan leaseDuration,
        TimeSpan retentionDuration,
        Func<IdempotencyContext, Task<ExecutionResponse>> executionDelegate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(executionDelegate);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);

        // Sanitize metric scope BEFORE ScopeHasher.Normalize so dynamic URLs > 64 chars
        // do not become unsanitizable unique 64-hex SHA-256 metric tags (FND-OBS-001).
        var metricScope = ScopeHasher.Normalize(IdempotencyDiagnostics.SanitizeScope(scope));
        scope = ScopeHasher.Normalize(scope);
        var previousContext = _contextAccessor.IdempotencyContext;

        if (key.IsEmpty)
        {
            var unkeyedContext = IdempotencyContext.CreateAcquired(tenantId, scope, key);
            _contextAccessor.IdempotencyContext = unkeyedContext;
            try
            {
                var unkeyedResponse = await executionDelegate(unkeyedContext).ConfigureAwait(false);
                ArgumentNullException.ThrowIfNull(unkeyedResponse);
                return IdempotencyPipelineResult.FromExecuted(unkeyedResponse, key);
            }
            finally
            {
                _contextAccessor.IdempotencyContext = null;
                if (previousContext is not null)
                {
                    _contextAccessor.IdempotencyContext = previousContext;
                }
            }
        }

        if (leaseDuration <= TimeSpan.Zero) leaseDuration = _policy.LeaseDuration;
        if (retentionDuration <= TimeSpan.Zero) retentionDuration = _policy.RetentionDuration;
        if (leaseDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(leaseDuration), "Resolved leaseDuration must be greater than TimeSpan.Zero.");
        if (retentionDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(retentionDuration), "Resolved retentionDuration must be greater than TimeSpan.Zero.");
        if (retentionDuration < leaseDuration) throw new ArgumentOutOfRangeException(nameof(retentionDuration), "Resolved retentionDuration must be greater than or equal to leaseDuration.");

        var sensitiveLogging = _options?.EnableSensitiveDataLogging == true;
        var telemetryKey = IdempotencyDiagnostics.FormatKeyForTelemetry(key.Value, sensitiveLogging);
        string? fallbackCacheKey = _fallbackCache is not null && (_options?.StoreResilience?.EnableFallbackCache ?? true)
            ? BuildCompositeCacheKey(tenantId, scope, key.Value)
            : null;

        using var activity = IdempotencyDiagnostics.ActivitySource.StartActivity("Idempotency.Execute", ActivityKind.Internal);
        activity?.SetTag("idempotency.scope", scope);
        activity?.SetTag("idempotency.tenant_id", tenantId.ToString());
        activity?.SetTag("idempotency.key", telemetryKey);
        activity?.SetTag("idempotency.status", "processing");
        activity?.SetTag("idempotency.replayed", false);

        var startTimestamp = Stopwatch.GetTimestamp();
        IdempotencyDiagnostics.RecordRequest(metricScope);

        try
        {
            var acquireStart = Stopwatch.GetTimestamp();
            IdempotencyClaimResult claim = null!;
            try
            {
                claim = await _store.TryAcquireAsync(
                    tenantId,
                    scope,
                    key,
                    fingerprint,
                    leaseDuration,
                    retentionDuration,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                IdempotencyDiagnostics.RecordStoreOutage(metricScope);
                if (fallbackCacheKey is not null && _fallbackCache!.TryGet(fallbackCacheKey, out var fallbackEntry))
                {
                    if (!string.Equals(fallbackEntry.Fingerprint, fingerprint, StringComparison.Ordinal))
                    {
                        IdempotencyDiagnostics.RecordFingerprintMismatch(metricScope);
                        activity?.SetTag("idempotency.status", "fingerprint_mismatch");
                        activity?.SetStatus(ActivityStatusCode.Error, "Fingerprint mismatch");
                        return IdempotencyPipelineResult.FromFingerprintMismatch(key, fallbackEntry.Fingerprint, fingerprint);
                    }

                    IdempotencyDiagnostics.RecordDuplicate(metricScope);
                    IdempotencyDiagnostics.RecordReplayed(metricScope);
                    activity?.SetTag("idempotency.replayed", true);
                    activity?.SetTag("idempotency.status", "replayed");
                    activity?.SetTag("http.status_code", fallbackEntry.StatusCode);
                    activity?.SetStatus(ActivityStatusCode.Ok);
                    var fallbackResponse = new CachedIdempotencyResponse(
                        fallbackEntry.StatusCode,
                        fallbackEntry.Headers,
                        fallbackEntry.Body);
                    return IdempotencyPipelineResult.FromReplay(fallbackResponse, key);
                }

                if (_options?.StoreResilience?.Mode == StoreFailureMode.FailOpenWithAudit)
                {
                    LogFailOpenDegradedExecution(_logger, ex, telemetryKey, metricScope);
                    activity?.SetTag("idempotency.status", "degraded_fail_open");
                    var degradedContext = IdempotencyContext.CreateAcquired(tenantId, scope, key);
                    _contextAccessor.IdempotencyContext = degradedContext;
                    IdempotencyDiagnostics.RecordExecution(metricScope);
                    var degradedResponse = await executionDelegate(degradedContext).ConfigureAwait(false);
                    ArgumentNullException.ThrowIfNull(degradedResponse);
                    activity?.SetTag("http.status_code", degradedResponse.StatusCode);
                    return IdempotencyPipelineResult.FromExecuted(degradedResponse, key);
                }

                throw;
            }

            var acquireMs = Stopwatch.GetElapsedTime(acquireStart).TotalMilliseconds;
            IdempotencyDiagnostics.RecordStorageLatency(acquireMs, "try_acquire");

            if (claim.Status == ClaimResultStatus.FingerprintMismatch)
            {
                IdempotencyDiagnostics.RecordFingerprintMismatch(metricScope);
                activity?.SetTag("idempotency.status", "fingerprint_mismatch");
                activity?.SetStatus(ActivityStatusCode.Error, "Fingerprint mismatch");
                return IdempotencyPipelineResult.FromFingerprintMismatch(key, claim.ExistingFingerprint, fingerprint);
            }

            if (claim.Status == ClaimResultStatus.InFlightConflict)
            {
                IdempotencyDiagnostics.RecordDuplicate(metricScope);
                IdempotencyDiagnostics.RecordConflict(metricScope);
                activity?.SetTag("idempotency.status", "conflict");
                activity?.SetStatus(ActivityStatusCode.Error, "In-flight conflict");
                return IdempotencyPipelineResult.FromConflict(key);
            }

            if (claim.Status == ClaimResultStatus.CompletedReplay)
            {
                if (claim.CachedResponse is null)
                {
                    LogNullCachedResponseReplay(_logger, telemetryKey, metricScope);
                }

                IdempotencyDiagnostics.RecordDuplicate(metricScope);
                IdempotencyDiagnostics.RecordReplayed(metricScope);
                activity?.SetTag("idempotency.replayed", true);
                activity?.SetTag("idempotency.status", "replayed");
                if (claim.CachedResponse != null)
                {
                    activity?.SetTag("http.status_code", claim.CachedResponse.StatusCode);
                }
                activity?.SetStatus(ActivityStatusCode.Ok);
                return IdempotencyPipelineResult.FromReplay(claim.CachedResponse, key);
            }

            var context = IdempotencyContext.CreateAcquired(
                tenantId,
                scope,
                key,
                claim.OwnerToken,
                claim.ConcurrencyVersion);

            _contextAccessor.IdempotencyContext = context;

            ExecutionResponse response = null!;
            try
            {
                IdempotencyDiagnostics.RecordExecution(metricScope);
                response = await executionDelegate(context).ConfigureAwait(false);
                ArgumentNullException.ThrowIfNull(response);
            }
            catch (Exception ex)
            {
                activity?.SetTag("idempotency.status", "failed");
                activity?.AddException(ex);
                activity?.SetStatus(ActivityStatusCode.Error, "Idempotent operation failed during execution.");
                IdempotencyDiagnostics.RecordFailed(metricScope);

                var abortTxContext = _contextAccessor.IdempotencyContext?.TransactionContext;
                if (abortTxContext != null)
                {
                    try { await abortTxContext.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { /* preserve primary business exception */ }
                }

                // Do NOT release the lease if the exception is a post-execution serialization error (FW-11)
                // or if policy explicitly prohibits retry on failure (FND-CORE-006).
                var skipLeaseRelease = ex.Data.Contains("Idempotency.PostExecutionSerializationFailure") || !_policy.AllowRetryOnFailure;

                if (!skipLeaseRelease && claim.OwnerToken.HasValue && claim.ConcurrencyVersion.HasValue)
                {
                    try
                    {
                        // Always mark failed autonomously so status=Failed survives domain transaction rollback (FND-CORE-002).
                        var markFailStart = Stopwatch.GetTimestamp();
                        await _store.MarkFailedAsync(
                            tenantId,
                            scope,
                            key,
                            claim.OwnerToken.Value,
                            claim.ConcurrencyVersion.Value,
                            CancellationToken.None).ConfigureAwait(false);
                        var markFailMs = Stopwatch.GetElapsedTime(markFailStart).TotalMilliseconds;
                        IdempotencyDiagnostics.RecordStorageLatency(markFailMs, "mark_failed");
                    }
                    catch (Exception markEx)
                    {
                        LogMarkFailedError(_logger, markEx, telemetryKey);
                    }
                }

                throw;
            }

            activity?.SetTag("http.status_code", response.StatusCode);

            var isCacheable = !response.BypassCaching && _policy.IsCacheableStatusCode(response.StatusCode);
            if (!isCacheable)
            {
                IdempotencyDiagnostics.RecordFailed(metricScope);
                if (_policy.AllowRetryOnFailure && claim.OwnerToken.HasValue && claim.ConcurrencyVersion.HasValue)
                {
                    try
                    {
                        var failTxContext = response.TransactionContext ?? _contextAccessor.IdempotencyContext?.TransactionContext;
                        var failConn = response.Connection ?? failTxContext?.Connection ?? _contextAccessor.IdempotencyContext?.Connection;
                        var failTx = response.Transaction ?? failTxContext?.Transaction ?? _contextAccessor.IdempotencyContext?.Transaction;
                        var markFailStart = Stopwatch.GetTimestamp();

                        if (failConn != null || failTx != null || failTxContext != null)
                        {
                            var txStore = _store as ITransactionalIdempotencyStore;
                            if (txStore is null || failConn == null || failConn.State != ConnectionState.Open)
                            {
                                if (failTxContext != null)
                                {
                                    try { await failTxContext.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { /* ignore */ }
                                }
                                throw new InvalidOperationException("Transactional idempotency failure update requires an open IDbConnection and an ITransactionalIdempotencyStore.");
                            }

                            await txStore.MarkFailedAsync(
                                tenantId,
                                scope,
                                key,
                                claim.OwnerToken.Value,
                                claim.ConcurrencyVersion.Value,
                                failConn,
                                failTx,
                                CancellationToken.None).ConfigureAwait(false);
                        }
                        else
                        {
                            await _store.MarkFailedAsync(
                                tenantId,
                                scope,
                                key,
                                claim.OwnerToken.Value,
                                claim.ConcurrencyVersion.Value,
                                CancellationToken.None).ConfigureAwait(false);
                        }

                        var markFailMs = Stopwatch.GetElapsedTime(markFailStart).TotalMilliseconds;
                        IdempotencyDiagnostics.RecordStorageLatency(markFailMs, "mark_failed");
                    }
                    catch (Exception markEx)
                    {
                        LogMarkFailedError(_logger, markEx, telemetryKey);
                    }
                }

                activity?.SetTag("idempotency.status", "uncached_failure");
                return IdempotencyPipelineResult.FromUncached(response, key);
            }

            var txContext = response.TransactionContext ?? _contextAccessor.IdempotencyContext?.TransactionContext;
            var connection = response.Connection ?? txContext?.Connection ?? _contextAccessor.IdempotencyContext?.Connection;
            var transaction = response.Transaction ?? txContext?.Transaction ?? _contextAccessor.IdempotencyContext?.Transaction;

            if (response.HandledTransactionally)
            {
                if (txContext != null)
                {
                    await txContext.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                }

                PopulateFallbackCache(fallbackCacheKey, fingerprint, response, retentionDuration);

                IdempotencyDiagnostics.RecordCompleted(metricScope);
                activity?.SetTag("idempotency.status", "completed");
                activity?.SetStatus(ActivityStatusCode.Ok);
                return IdempotencyPipelineResult.FromExecuted(response, key);
            }

            var markCompStart = Stopwatch.GetTimestamp();
            bool completed;

            if (connection != null || transaction != null || txContext != null)
            {
                var transactionalStore = _store as ITransactionalIdempotencyStore;
                if (transactionalStore is null)
                {
                    if (txContext != null)
                    {
                        try { await txContext.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { /* ignore */ }
                    }
                    throw new InvalidOperationException($"The configured store '{_store.GetType().Name}' does not implement ITransactionalIdempotencyStore required for shared database transactions.");
                }

                if (connection == null || connection.State != ConnectionState.Open)
                {
                    if (txContext != null)
                    {
                        try { await txContext.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { /* ignore */ }
                    }
                    throw new InvalidOperationException("The shared database connection supplied for transactional idempotency completion is null or not in the Open state.");
                }

                completed = await transactionalStore.MarkCompletedAsync(
                    tenantId,
                    scope,
                    key,
                    claim.OwnerToken!.Value,
                    claim.ConcurrencyVersion!.Value,
                    response.StatusCode,
                    response.Headers,
                    response.Body,
                    retentionDuration,
                    connection,
                    transaction,
                    CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                completed = await _store.MarkCompletedAsync(
                    tenantId,
                    scope,
                    key,
                    claim.OwnerToken!.Value,
                    claim.ConcurrencyVersion!.Value,
                    response.StatusCode,
                    response.Headers,
                    response.Body,
                    retentionDuration,
                    CancellationToken.None).ConfigureAwait(false);
            }

            var markCompMs = Stopwatch.GetElapsedTime(markCompStart).TotalMilliseconds;
            IdempotencyDiagnostics.RecordStorageLatency(markCompMs, "mark_completed");

            if (!completed)
            {
                if (txContext != null)
                {
                    try { await txContext.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { /* suppress secondary rollback error */ }
                }
                IdempotencyDiagnostics.RecordLeaseLoss(metricScope);
                LogLeaseLost(_logger, telemetryKey, metricScope);
                activity?.SetTag("idempotency.status", "lease_lost");
                activity?.SetStatus(ActivityStatusCode.Error, "Idempotency lease was lost before completion.");
                throw new IdempotencyLeaseExpiredException(key.Value);
            }

            if (txContext != null)
            {
                await txContext.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            }

            PopulateFallbackCache(fallbackCacheKey, fingerprint, response, retentionDuration);

            IdempotencyDiagnostics.RecordCompleted(metricScope);
            activity?.SetTag("idempotency.status", "completed");
            activity?.SetStatus(ActivityStatusCode.Ok);

            return IdempotencyPipelineResult.FromExecuted(response, key);
        }
        finally
        {
            _contextAccessor.IdempotencyContext = null;
            if (previousContext is not null)
            {
                _contextAccessor.IdempotencyContext = previousContext;
            }
            var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            IdempotencyDiagnostics.RecordDuration(elapsedMs, metricScope);
        }
    }

    /// <summary>
    /// Executes an operation idempotently, providing at-most-once execution within an active lease and replay window
    /// (or atomic effectively-once semantics when coordinated with <see cref="ITransactionalIdempotencyStore"/>).
    /// </summary>
    /// <typeparam name="TResult">The operation result payload type.</typeparam>
    /// <param name="tenantId">The unique tenant identifier.</param>
    /// <param name="scope">The functional scope of the operation.</param>
    /// <param name="key">The idempotency key.</param>
    /// <param name="fingerprint">The cryptographic fingerprint of the request.</param>
    /// <param name="operation">The asynchronous operation delegate to execute.</param>
    /// <param name="cancellationToken">A token that can be used to cancel the asynchronous operation.</param>
    /// <returns>
    /// A task representing the asynchronous operation. The task result contains the freshly computed
    /// result if ownership was acquired, or the deserialized cached value if the operation was already completed.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="operation"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="scope"/> is <see langword="null"/>, empty, or whitespace.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="IdempotencyFingerprintMismatchException">The key was previously used with a different request fingerprint.</exception>
    /// <exception cref="IdempotencyConflictException">An identical operation is currently in-flight and executing.</exception>
    /// <exception cref="IdempotencyLeaseExpiredException">The lease expired before completion could be finalized.</exception>
    public async Task<TResult> ExecuteAsync<TResult>(
        Guid tenantId,
        string scope,
        IdempotencyKey key,
        string fingerprint,
        Func<CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        TResult? capturedResult = default;

        var pipelineResult = await ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            fingerprint,
            _policy.LeaseDuration,
            _policy.RetentionDuration,
            async _ =>
            {
                capturedResult = await operation(cancellationToken).ConfigureAwait(false);
                byte[] serializedBody = Array.Empty<byte>();
                try
                {
                    serializedBody = _serializer.Serialize(capturedResult);
                }
                catch (Exception serEx)
                {
                    serEx.Data["Idempotency.PostExecutionSerializationFailure"] = true;
                    throw;
                }

                var statusCode = IsFailedResultMonad<TResult>(serializedBody) ? 422 : 200;
                return new ExecutionResponse
                {
                    StatusCode = statusCode,
                    Headers = ExecutionResponse.EmptyHeaders,
                    Body = serializedBody
                };
            },
            cancellationToken).ConfigureAwait(false);

        switch (pipelineResult.Outcome)
        {
            case IdempotencyPipelineOutcome.FingerprintMismatch:
                throw new IdempotencyFingerprintMismatchException(key.Value, pipelineResult.ExistingFingerprint, fingerprint);

            case IdempotencyPipelineOutcome.InFlightConflict:
                throw new IdempotencyConflictException(key.Value);

            case IdempotencyPipelineOutcome.Replayed:
                if (pipelineResult.Body.IsEmpty)
                {
                    return default!;
                }
                return _serializer.Deserialize<TResult>(pipelineResult.Body)!;

            case IdempotencyPipelineOutcome.Executed:
            case IdempotencyPipelineOutcome.UncachedFailure:
            default:
                return capturedResult!;
        }
    }

    /// <summary>
    /// Builds a collision-free composite cache key using bijective percent-escaping on the scope delimiter
    /// while preserving exact wire compatibility (<c>{tenantId:D}:{scope}:{key}</c>) for scopes without <c>':'</c> or <c>'%'</c>.
    /// </summary>
    /// <param name="tenantId">The tenant identifier partitioning the cache key.</param>
    /// <param name="scope">The functional scope of the operation.</param>
    /// <param name="keyValue">The normalized idempotency key string.</param>
    /// <returns>A composite cache key string scoped by tenant, escaped scope, and key value.</returns>
    public static string BuildCompositeCacheKey(Guid tenantId, string scope, string keyValue)
    {
        var escapedScope = EscapeScopeComponent(scope);
        return string.Concat(tenantId.ToString("D"), ":", escapedScope, ":", keyValue);
    }

    private static string EscapeScopeComponent(string scope)
    {
        if (scope.IndexOfAny([':', '%']) < 0)
        {
            return scope;
        }

        return scope.Replace("%", "%25", StringComparison.Ordinal)
                    .Replace(":", "%3A", StringComparison.Ordinal);
    }

    internal static string MaskKey(string? key) => IdempotencyDiagnostics.MaskKey(key);

    private void PopulateFallbackCache(
        string? fallbackCacheKey,
        string fingerprint,
        ExecutionResponse response,
        TimeSpan retentionDuration)
    {
        if (fallbackCacheKey is null || _fallbackCache is null)
        {
            return;
        }

        var nowUtc = _timeProvider.GetUtcNow();
        var configuredFallbackTtl = _options?.StoreResilience?.FallbackCacheRetention ?? TimeSpan.Zero;
        var effectiveTtl = configuredFallbackTtl > TimeSpan.Zero && configuredFallbackTtl < retentionDuration
            ? configuredFallbackTtl
            : retentionDuration;

        _fallbackCache.Set(
            fallbackCacheKey,
            new FallbackCacheEntry(fingerprint, response.StatusCode, response.Headers, response.Body, nowUtc, nowUtc.Add(effectiveTtl)),
            effectiveTtl);
    }

    private static bool IsFailedResultMonad<TResult>(ReadOnlySpan<byte> serializedUtf8Json)
    {
        var t = typeof(TResult);
        if (!t.IsValueType || !string.Equals(t.Namespace, "EricksonLopez.Result", StringComparison.Ordinal))
        {
            return false;
        }

        if (serializedUtf8Json.IsEmpty)
        {
            return false;
        }

        try
        {
            var reader = new Utf8JsonReader(serializedUtf8Json);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    var isFailureProp = reader.ValueTextEquals("isFailure"u8) || reader.ValueTextEquals("IsFailure"u8);
                    var isSuccessProp = reader.ValueTextEquals("isSuccess"u8) || reader.ValueTextEquals("IsSuccess"u8);
                    var isUninitProp = reader.ValueTextEquals("isUninitialized"u8);

                    if (!reader.Read())
                    {
                        return false;
                    }

                    if (isFailureProp && reader.TokenType == JsonTokenType.True)
                    {
                        return true;
                    }
                    if (isSuccessProp && reader.TokenType == JsonTokenType.False)
                    {
                        return true;
                    }
                    if (isUninitProp && reader.TokenType == JsonTokenType.True)
                    {
                        return true;
                    }

                    reader.Skip();
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Idempotency lease was lost before completion for key {Key} in scope {Scope}")]
    private static partial void LogLeaseLost(ILogger logger, string key, string scope);

    [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "Failed to mark idempotency record as Failed for key {Key}")]
    private static partial void LogMarkFailedError(ILogger logger, Exception exception, string key);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Primary idempotency store unavailable under FailOpenWithAudit; executing operation degraded without idempotency protection for key {Key} in scope {Scope}")]
    private static partial void LogFailOpenDegradedExecution(ILogger logger, Exception exception, string key, string scope);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "Idempotency store returned CompletedReplay with null CachedResponse for key {Key} in scope {Scope}")]
    private static partial void LogNullCachedResponseReplay(ILogger logger, string key, string scope);
}
