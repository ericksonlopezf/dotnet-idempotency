// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Provides source-generated JSON serialization metadata for Native AOT compatibility.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Dictionary<string, string[]>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string[]>))]
[JsonSerializable(typeof(CachedIdempotencyResponse))]
[JsonSerializable(typeof(IdempotencyStatus))]
[JsonSerializable(typeof(ClaimResultStatus))]
[JsonSerializable(typeof(IdempotencyProblemDetails))]
[JsonSerializable(typeof(ExecutionResponse))]
[JsonSerializable(typeof(IdempotencyPipelineResult))]
[JsonSerializable(typeof(IdempotencyPipelineOutcome))]
[JsonSerializable(typeof(IdempotencyContext))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(byte[]))]
[JsonSerializable(typeof(JsonElement))]
public sealed partial class IdempotencyJsonContext : JsonSerializerContext
{
}
