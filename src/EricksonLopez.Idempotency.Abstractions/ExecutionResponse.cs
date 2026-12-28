// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Represents the protocol-agnostic response produced by an executed operation,
/// containing the status code, response headers, and raw body payload.
/// </summary>
public sealed record ExecutionResponse
{
    /// <summary>
    /// Gets a shared empty read-only headers dictionary.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string[]> EmptyHeaders = ReadOnlyDictionary<string, string[]>.Empty;

    /// <summary>
    /// Initializes a new instance of the <see cref="ExecutionResponse"/> record.
    /// </summary>
    public ExecutionResponse()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ExecutionResponse"/> record with the specified status code, headers, and body payload.
    /// </summary>
    /// <param name="statusCode">The HTTP or logical status code.</param>
    /// <param name="headers">The response headers dictionary, or <see langword="null"/> for empty headers.</param>
    /// <param name="body">The serialized raw body payload.</param>
    [SetsRequiredMembers]
    public ExecutionResponse(
        int statusCode,
        IReadOnlyDictionary<string, string[]>? headers = null,
        ReadOnlyMemory<byte> body = default)
    {
        StatusCode = statusCode;
        Headers = headers ?? EmptyHeaders;
        Body = body;
    }

    /// <summary>
    /// Gets the HTTP or logical status code of the execution response.
    /// </summary>
    public required int StatusCode { get; init; }

    /// <summary>
    /// Gets the collection of headers associated with the execution response.
    /// </summary>
    public IReadOnlyDictionary<string, string[]> Headers { get; init; } = EmptyHeaders;

    /// <summary>
    /// Gets the serialized raw response body payload.
    /// </summary>
    public ReadOnlyMemory<byte> Body { get; init; } = ReadOnlyMemory<byte>.Empty;

    /// <summary>
    /// Gets a value indicating whether the status code represents a successful outcome (HTTP 200–299).
    /// </summary>
    public bool IsSuccess => StatusCode is >= 200 and < 300;

    /// <summary>
    /// Gets a value indicating whether response caching in persistence stores should be bypassed (e.g. when payload limits are exceeded).
    /// </summary>
    public bool BypassCaching { get; init; }

    /// <summary>
    /// Gets the active database connection associated with this response, if any.
    /// </summary>
    [JsonIgnore]
    public System.Data.IDbConnection? Connection { get; init; }

    /// <summary>
    /// Gets the active database transaction associated with this response, if any.
    /// </summary>
    [JsonIgnore]
    public System.Data.IDbTransaction? Transaction { get; init; }

    /// <summary>
    /// Gets the transactional context coordinating commit and rollback, if any.
    /// </summary>
    [JsonIgnore]
    public ITransactionContext? TransactionContext { get; init; }

    /// <summary>
    /// Gets a value indicating whether transactional completion was already performed by the execution delegate.
    /// When <see langword="true"/>, <c>IdempotencyEngine</c> skips calling <c>MarkCompletedAsync</c>.
    /// </summary>
    public bool HandledTransactionally { get; init; }
}
