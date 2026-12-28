// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using System.Text.RegularExpressions;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Provides unified OpenTelemetry activity tracing and metric meters for the idempotency framework.
/// </summary>
public static partial class IdempotencyDiagnostics
{
    private const int MaxSanitizedScopeLength = 128;

    /// <summary>
    /// Gets the service name for OpenTelemetry meter and activity source registration.
    /// </summary>
    public const string ServiceName = "EricksonLopez.Idempotency";

    /// <summary>
    /// Gets the version string of the instrumentation library.
    /// </summary>
    public const string ServiceVersion = "3.0.0";

    /// <summary>
    /// Gets the <see cref="System.Diagnostics.ActivitySource"/> for distributed tracing of idempotency operations.
    /// </summary>
    public static readonly ActivitySource ActivitySource = new(ServiceName, ServiceVersion);

    /// <summary>
    /// Gets the <see cref="System.Diagnostics.Metrics.Meter"/> for exporting operational idempotency metrics.
    /// </summary>
    public static readonly Meter Meter = new(ServiceName, ServiceVersion);

    private static readonly Counter<long> _requestsTotalCounter = Meter.CreateCounter<long>(
        "idempotency.requests",
        unit: "{request}",
        description: "Total number of idempotent operations processed.");

    private static readonly Counter<long> _duplicatesTotalCounter = Meter.CreateCounter<long>(
        "idempotency.duplicates",
        unit: "{duplicate}",
        description: "Total number of duplicate request attempts identified.");

    private static readonly Counter<long> _replayedTotalCounter = Meter.CreateCounter<long>(
        "idempotency.replayed",
        unit: "{replay}",
        description: "Total number of idempotent responses served from cache.");

    private static readonly Counter<long> _conflictsTotalCounter = Meter.CreateCounter<long>(
        "idempotency.conflicts",
        unit: "{conflict}",
        description: "Total number of in-flight concurrent idempotency conflicts.");

    private static readonly Counter<long> _executionsTotalCounter = Meter.CreateCounter<long>(
        "idempotency.executions",
        unit: "{execution}",
        description: "Total number of original underlying business executions performed.");

    private static readonly Counter<long> _completedTotalCounter = Meter.CreateCounter<long>(
        "idempotency.completed",
        unit: "{completed}",
        description: "Total number of idempotent operations successfully completed and cached.");

    private static readonly Counter<long> _failedTotalCounter = Meter.CreateCounter<long>(
        "idempotency.failed",
        unit: "{failed}",
        description: "Total number of idempotent operations marked failed.");

    private static readonly Counter<long> _fingerprintMismatchesCounter = Meter.CreateCounter<long>(
        "idempotency.fingerprint_mismatch",
        unit: "{mismatch}",
        description: "Total number of idempotency key reuse attempts with mismatched payload fingerprints.");

    private static readonly Counter<long> _storeOutageCounter = Meter.CreateCounter<long>(
        "idempotency.store_outage",
        unit: "{outage}",
        description: "Total number of idempotency store outage and infrastructure failures.");

    private static readonly Counter<long> _leaseLossCounter = Meter.CreateCounter<long>(
        "idempotency.lease_loss",
        unit: "{lease_loss}",
        description: "Total number of idempotency execution leases lost before completion.");

    private static readonly Histogram<double> _durationHistogram = Meter.CreateHistogram<double>(
        "idempotency.duration",
        unit: "ms",
        description: "End-to-end execution duration of idempotent operations in milliseconds.");

    private static readonly Histogram<double> _storageLatencyHistogram = Meter.CreateHistogram<double>(
        "idempotency.storage_latency",
        unit: "ms",
        description: "Persistence store operation latency in milliseconds.");

    [GeneratedRegex(@"\b(?:[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|[0-9a-fA-F]{32}|[0-9a-fA-F]{24}|[0-7][0-9A-HJKMNP-TV-Z]{25})\b", RegexOptions.CultureInvariant)]
    private static partial Regex DynamicIdentifierRegex();

    [GeneratedRegex(@"/\d+(?=/|$)", RegexOptions.CultureInvariant)]
    private static partial Regex NumericSegmentRegex();

    /// <summary>
    /// Sanitizes the scope dimension value by stripping query parameters and replacing dynamic path identifiers
    /// (GUIDs, 32-hex IDs, ULIDs, ObjectIds, and numeric segments) with generic placeholders to prevent metric cardinality explosion.
    /// </summary>
    /// <param name="scope">The raw scope string.</param>
    /// <returns>A bounded, sanitized scope string safe for metric dimension tagging.</returns>
    public static string SanitizeScope(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope))
        {
            return "/";
        }

        var candidate = scope;
        var queryIndex = candidate.IndexOf('?');
        if (queryIndex >= 0)
        {
            candidate = queryIndex == 0 ? "/" : candidate[..queryIndex];
        }

        var sanitized = DynamicIdentifierRegex().Replace(candidate, "{id}");
        sanitized = NumericSegmentRegex().Replace(sanitized, "/{id}");

        if (sanitized.Length > MaxSanitizedScopeLength)
        {
            sanitized = sanitized[..MaxSanitizedScopeLength];
        }

        return sanitized;
    }

    /// <summary>
    /// Records an incoming request attempt for the specified functional scope.
    /// </summary>
    /// <param name="scope">The functional partition scope of the operation.</param>
    public static void RecordRequest(string scope)
    {
        if (_requestsTotalCounter.Enabled)
        {
            _requestsTotalCounter.Add(1, new KeyValuePair<string, object?>("scope", SanitizeScope(scope)));
        }
    }

    /// <summary>
    /// Records a detected duplicate request attempt for the specified functional scope.
    /// </summary>
    /// <param name="scope">The functional partition scope of the operation.</param>
    public static void RecordDuplicate(string scope)
    {
        if (_duplicatesTotalCounter.Enabled)
        {
            _duplicatesTotalCounter.Add(1, new KeyValuePair<string, object?>("scope", SanitizeScope(scope)));
        }
    }

    /// <summary>
    /// Records a cached response replay served for the specified functional scope.
    /// </summary>
    /// <param name="scope">The functional partition scope of the operation.</param>
    public static void RecordReplayed(string scope)
    {
        if (_replayedTotalCounter.Enabled)
        {
            _replayedTotalCounter.Add(1, new KeyValuePair<string, object?>("scope", SanitizeScope(scope)));
        }
    }

    /// <summary>
    /// Records an in-flight concurrent execution conflict for the specified functional scope.
    /// </summary>
    /// <param name="scope">The functional partition scope of the operation.</param>
    public static void RecordConflict(string scope)
    {
        if (_conflictsTotalCounter.Enabled)
        {
            _conflictsTotalCounter.Add(1, new KeyValuePair<string, object?>("scope", SanitizeScope(scope)));
        }
    }

    /// <summary>
    /// Records a newly executed underlying business operation for the specified functional scope.
    /// </summary>
    /// <param name="scope">The functional partition scope of the operation.</param>
    public static void RecordExecution(string scope)
    {
        if (_executionsTotalCounter.Enabled)
        {
            _executionsTotalCounter.Add(1, new KeyValuePair<string, object?>("scope", SanitizeScope(scope)));
        }
    }

    /// <summary>
    /// Records a successfully completed and cached idempotent operation for the specified functional scope.
    /// </summary>
    /// <param name="scope">The functional partition scope of the operation.</param>
    public static void RecordCompleted(string scope)
    {
        if (_completedTotalCounter.Enabled)
        {
            _completedTotalCounter.Add(1, new KeyValuePair<string, object?>("scope", SanitizeScope(scope)));
        }
    }

    /// <summary>
    /// Records a failed idempotent operation for the specified functional scope.
    /// </summary>
    /// <param name="scope">The functional partition scope of the operation.</param>
    public static void RecordFailed(string scope)
    {
        if (_failedTotalCounter.Enabled)
        {
            _failedTotalCounter.Add(1, new KeyValuePair<string, object?>("scope", SanitizeScope(scope)));
        }
    }

    /// <summary>
    /// Records an idempotency key reuse collision with mismatched payload fingerprints.
    /// </summary>
    /// <param name="scope">The functional partition scope of the operation.</param>
    public static void RecordFingerprintMismatch(string scope)
    {
        if (_fingerprintMismatchesCounter.Enabled)
        {
            _fingerprintMismatchesCounter.Add(1, new KeyValuePair<string, object?>("scope", SanitizeScope(scope)));
        }
    }

    /// <summary>
    /// Records an idempotency store outage or infrastructure failure for the specified functional scope.
    /// </summary>
    /// <param name="scope">The functional partition scope of the operation.</param>
    public static void RecordStoreOutage(string scope)
    {
        if (_storeOutageCounter.Enabled)
        {
            _storeOutageCounter.Add(1, new KeyValuePair<string, object?>("scope", SanitizeScope(scope)));
        }
    }

    /// <summary>
    /// Records an idempotency execution lease loss before completion for the specified functional scope.
    /// </summary>
    /// <param name="scope">The functional partition scope of the operation.</param>
    public static void RecordLeaseLoss(string scope)
    {
        if (_leaseLossCounter.Enabled)
        {
            _leaseLossCounter.Add(1, new KeyValuePair<string, object?>("scope", SanitizeScope(scope)));
        }
    }

    /// <summary>
    /// Records the total end-to-end execution duration of an idempotent operation.
    /// </summary>
    /// <param name="milliseconds">The elapsed execution time in milliseconds.</param>
    /// <param name="scope">The functional partition scope of the operation.</param>
    public static void RecordDuration(double milliseconds, string scope)
    {
        if (_durationHistogram.Enabled)
        {
            _durationHistogram.Record(milliseconds, new KeyValuePair<string, object?>("scope", SanitizeScope(scope)));
        }
    }

    /// <summary>
    /// Masks an idempotency key along Unicode scalar (<see cref="Rune"/>) boundaries to prevent PII and credential leakage
    /// in logs and telemetry traces without splitting UTF-16 surrogate pairs.
    /// Preserves the first 2 and last 2 Unicode scalar values, masking intermediate characters with '****',
    /// or fully masking if 4 scalar values or fewer.
    /// </summary>
    /// <param name="key">The raw idempotency key.</param>
    /// <returns>The masked key string, or an empty string if <paramref name="key"/> is <see langword="null"/> or empty.</returns>
    public static string MaskKey(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return string.Empty;
        }

        // Fast-path for pure BMP/ASCII strings without surrogate characters
        var hasSurrogate = false;
        foreach (var ch in key)
        {
            if (char.IsSurrogate(ch))
            {
                hasSurrogate = true;
                break;
            }
        }

        if (!hasSurrogate)
        {
            return key.Length <= 4 ? new string('*', key.Length) : $"{key[..2]}****{key[^2..]}";
        }

        var runes = new List<Rune>(key.Length);
        foreach (var rune in key.EnumerateRunes())
        {
            runes.Add(rune);
        }

        if (runes.Count <= 4)
        {
            return new string('*', runes.Count);
        }

        return string.Concat(runes[0].ToString(), runes[1].ToString(), "****", runes[^2].ToString(), runes[^1].ToString());
    }

    internal static string FormatKeyForTelemetry(string? key, bool enableSensitiveDataLogging) =>
        enableSensitiveDataLogging ? (key ?? string.Empty) : MaskKey(key);

    /// <summary>
    /// Records the latency of a storage interaction operation.
    /// </summary>
    /// <param name="milliseconds">The elapsed storage operation time in milliseconds.</param>
    /// <param name="operation">The storage operation name.</param>
    public static void RecordStorageLatency(double milliseconds, string operation)
    {
        if (!_storageLatencyHistogram.Enabled)
        {
            return;
        }

        var normalizedOperation = operation.ToLowerInvariant() switch
        {
            "tryacquire" or "try_acquire" => "try_acquire",
            "markcompleted" or "mark_completed" => "mark_completed",
            "markfailed" or "mark_failed" => "mark_failed",
            "cleanupexpiredrecords" or "purge_expired" => "purge_expired",
            _ => operation
        };

        _storageLatencyHistogram.Record(
            milliseconds,
            new KeyValuePair<string, object?>("operation", operation),
            new KeyValuePair<string, object?>("storage.operation", normalizedOperation));
    }
}
