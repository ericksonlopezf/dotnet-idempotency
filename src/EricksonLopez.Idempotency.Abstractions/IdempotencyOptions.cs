// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Text.Json.Serialization.Metadata;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Encapsulates configuration options for the idempotency infrastructure.
/// </summary>
public sealed class IdempotencyOptions
{
    private static readonly FrozenSet<string> _canonicalForbiddenHeaders = new[]
    {
        "Set-Cookie",
        "Set-Cookie2",
        "Authorization",
        "WWW-Authenticate",
        "Proxy-Authenticate",
        "Proxy-Authorization",
        "baggage",
        "traceparent",
        "tracestate",
        "Server-Timing",
        "X-Api-Key",
        "Date",
        "Transfer-Encoding",
        "Connection",
        "Keep-Alive",
        "Content-Length",
        "Content-Encoding"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private TimeSpan _defaultLeaseDuration = TimeSpan.FromSeconds(30);
    private TimeSpan _defaultRetentionDuration = TimeSpan.FromDays(7);
    private bool _leaseDurationExplicitlySet;
    private bool _retentionDurationExplicitlySet;
    private long _maxRequestBodySizeBytes = 1024 * 1024;
    private long _maxResponseBodySizeBytes = 1024 * 1024;
    private string _headerName = "Idempotency-Key";
    private TimeSpan _commandTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets or sets a value indicating whether idempotency enforcement is globally active.
    /// </summary>
    /// <value><see langword="true"/> to enforce idempotency; otherwise, <see langword="false"/>. The default value is <see langword="true"/>.</value>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether an idempotency key header is mandatory on guarded endpoints.
    /// </summary>
    /// <value><see langword="true"/> to require the key header by default; otherwise, <see langword="false"/>. The default value is <see langword="false"/>.</value>
    public bool RequireIdempotencyKey { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether empty or <see cref="Guid.Empty"/> tenant identifiers are permitted.
    /// </summary>
    /// <value><see langword="true"/> to allow empty tenant identifiers; otherwise, <see langword="false"/>. The default value is <see langword="false"/>.</value>
    public bool AllowEmptyTenant { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether sensitive data (such as unmasked idempotency keys) may be emitted in logs and telemetry.
    /// </summary>
    /// <value><see langword="true"/> to log raw keys; <see langword="false"/> to mask keys. The default value is <see langword="false"/>.</value>
    public bool EnableSensitiveDataLogging { get; set; }

    /// <summary>
    /// Gets or sets the default duration for which an acquired execution lease remains valid before another worker may steal it.
    /// </summary>
    /// <value>
    /// A <see cref="TimeSpan"/> strictly greater than <see cref="TimeSpan.Zero"/> and less than or equal to
    /// <see cref="DefaultRetentionDuration"/>. The default value is <c>30</c> seconds.
    /// </value>
    /// <exception cref="ArgumentOutOfRangeException">The assigned value is less than or equal to <see cref="TimeSpan.Zero"/>.</exception>
    /// <exception cref="ArgumentException">The assigned value exceeds an explicitly configured <see cref="DefaultRetentionDuration"/>.</exception>
    public TimeSpan DefaultLeaseDuration
    {
        get => _defaultLeaseDuration;
        set
        {
            if (value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "DefaultLeaseDuration must be greater than TimeSpan.Zero.");
            }
            if (_retentionDurationExplicitlySet && value > _defaultRetentionDuration)
            {
                throw new ArgumentException("DefaultRetentionDuration must be greater than or equal to DefaultLeaseDuration.", nameof(value));
            }
            _defaultLeaseDuration = value;
            _leaseDurationExplicitlySet = true;
        }
    }

    /// <summary>
    /// Gets or sets the default duration for which completed idempotency records are retained before becoming eligible for cleanup.
    /// </summary>
    /// <value>
    /// A <see cref="TimeSpan"/> strictly greater than <see cref="TimeSpan.Zero"/> and greater than or equal to
    /// <see cref="DefaultLeaseDuration"/>. The default value is <c>7</c> days.
    /// </value>
    /// <exception cref="ArgumentOutOfRangeException">The assigned value is less than or equal to <see cref="TimeSpan.Zero"/>.</exception>
    /// <exception cref="ArgumentException">The assigned value is shorter than an explicitly configured <see cref="DefaultLeaseDuration"/>.</exception>
    public TimeSpan DefaultRetentionDuration
    {
        get => _defaultRetentionDuration;
        set
        {
            if (value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "DefaultRetentionDuration must be greater than TimeSpan.Zero.");
            }
            if (_leaseDurationExplicitlySet && value < _defaultLeaseDuration)
            {
                throw new ArgumentException("DefaultRetentionDuration must be greater than or equal to DefaultLeaseDuration.", nameof(value));
            }
            _defaultRetentionDuration = value;
            _retentionDurationExplicitlySet = true;
        }
    }

    /// <summary>
    /// Gets or sets the maximum request payload size in bytes that will be read and buffered for fingerprint computation.
    /// </summary>
    /// <value>
    /// A positive 64-bit integer specifying the limit in bytes. The default value is <c>1,048,576</c> bytes (1 MB).
    /// </value>
    /// <exception cref="ArgumentOutOfRangeException">The assigned value is less than or equal to zero.</exception>
    public long MaxRequestBodySizeBytes
    {
        get => _maxRequestBodySizeBytes;
        set
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "MaxRequestBodySizeBytes must be greater than zero.");
            }
            _maxRequestBodySizeBytes = value;
        }
    }

    /// <summary>
    /// Gets or sets the maximum response body size in bytes to buffer and persist.
    /// </summary>
    /// <value>
    /// A positive 64-bit integer specifying the limit in bytes. The default value is <c>1,048,576</c> bytes (1 MB).
    /// </value>
    /// <exception cref="ArgumentOutOfRangeException">The assigned value is less than or equal to zero.</exception>
    public long MaxResponseBodySizeBytes
    {
        get => _maxResponseBodySizeBytes;
        set
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "MaxResponseBodySizeBytes must be greater than zero.");
            }
            _maxResponseBodySizeBytes = value;
        }
    }

    /// <summary>
    /// Gets or sets the database command timeout duration.
    /// </summary>
    /// <value>
    /// A <see cref="TimeSpan"/> strictly greater than <see cref="TimeSpan.Zero"/>. The default value is <c>10</c> seconds.
    /// </value>
    /// <exception cref="ArgumentOutOfRangeException">The assigned value is less than or equal to <see cref="TimeSpan.Zero"/>.</exception>
    public TimeSpan CommandTimeout
    {
        get => _commandTimeout;
        set
        {
            if (value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "CommandTimeout must be greater than TimeSpan.Zero.");
            }
            _commandTimeout = value;
        }
    }

    /// <summary>
    /// Gets or sets the HTTP header name used to supply the idempotency key.
    /// </summary>
    /// <value>
    /// A non-empty valid RFC 9110 HTTP field-name token validated at startup. The default value is <c>"Idempotency-Key"</c>.
    /// </value>
    /// <exception cref="ArgumentException">The assigned value is <see langword="null"/>, empty, or whitespace.</exception>
    public string HeaderName
    {
        get => _headerName;
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException("HeaderName cannot be null, empty, or whitespace.", nameof(value));
            }
            _headerName = value;
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether response bodies are included in the cached idempotency record.
    /// </summary>
    /// <value><see langword="true"/> to persist response bodies; otherwise, <see langword="false"/>. The default value is <see langword="true"/>.</value>
    public bool StoreResponseBody { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether only successful responses (HTTP 2xx) are cached.
    /// </summary>
    /// <value><see langword="true"/> to cache only 2xx responses; otherwise, <see langword="false"/>. The default value is <see langword="true"/>.</value>
    public bool CacheOnlySuccessResponses { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether default Mediator scopes derived from closed generic command types
    /// strip CLR assembly version, culture, and public-key token metadata so rolling assembly upgrades preserve scope identity.
    /// </summary>
    /// <value><see langword="true"/> to use version-invariant generic type scopes; otherwise, <see langword="false"/>. The default value is <see langword="false"/>.</value>
    /// <remarks>
    /// Defaults to <see langword="false"/> in v3.x to preserve wire compatibility with persisted scopes hashed from <see cref="Type.FullName"/>.
    /// </remarks>
    public bool UseVersionInvariantGenericRequestScopes { get; set; }

    /// <summary>
    /// Gets or sets a delegate that extracts the tenant identifier from the ambient execution context.
    /// </summary>
    /// <value>A delegate resolving a <see cref="Guid"/> tenant identifier, or <see langword="null"/>. The default value is <see langword="null"/>.</value>
    public Func<object, Guid>? TenantIdExtractor { get; set; }

    /// <summary>
    /// Gets the list of additional source-generated <see cref="IJsonTypeInfoResolver"/> instances used by the default serializer in Native AOT environments.
    /// </summary>
    public IList<IJsonTypeInfoResolver> JsonTypeInfoResolvers { get; } = new List<IJsonTypeInfoResolver>();

    /// <summary>
    /// Gets the collection of explicitly allowed response headers to cache and replay.
    /// </summary>
    public HashSet<string> ResponseHeadersAllowlist { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the collection of forbidden response headers that are never cached or replayed.
    /// </summary>
    public static readonly HashSet<string> ForbiddenResponseHeaders = new(_canonicalForbiddenHeaders, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the collection of HTTP response header names that must be excluded from cached idempotency records.
    /// </summary>
    public HashSet<string> ResponseHeadersBlocklist { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "Set-Cookie",
        "Set-Cookie2",
        "Authorization",
        "WWW-Authenticate",
        "Proxy-Authenticate",
        "Proxy-Authorization"
    };

    /// <summary>
    /// Gets or sets configuration options for storage resilience policies and outage failover.
    /// </summary>
    /// <value>
    /// A non-null <see cref="StoreResilienceOptions"/> instance validated at startup.
    /// </value>
    public StoreResilienceOptions StoreResilience { get; set; } = new();

    /// <summary>
    /// Determines whether the specified HTTP response header is unconditionally forbidden from persistence and replay.
    /// </summary>
    /// <param name="headerName">The HTTP header name to evaluate.</param>
    /// <returns><see langword="true"/> if the header is forbidden; otherwise, <see langword="false"/>.</returns>
    public static bool IsForbiddenHeader(string? headerName) =>
        string.IsNullOrWhiteSpace(headerName) ||
        headerName[0] == ':' ||
        _canonicalForbiddenHeaders.Contains(headerName) ||
        ForbiddenResponseHeaders.Contains(headerName);

    /// <summary>
    /// Determines whether the specified HTTP response header is safe to cache and replay.
    /// </summary>
    /// <param name="headerName">The HTTP header name to evaluate.</param>
    /// <returns><see langword="true"/> if the header can be persisted and replayed; otherwise, <see langword="false"/>.</returns>
    public bool IsHeaderCacheable(string headerName)
    {
        if (IsForbiddenHeader(headerName) || ResponseHeadersBlocklist.Contains(headerName))
        {
            return false;
        }

        if (ResponseHeadersAllowlist.Count > 0)
        {
            return ResponseHeadersAllowlist.Contains(headerName);
        }

        return true;
    }
}
