// Copyright © Erickson Lopez. MIT License.
using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using EricksonLopez.Result;

namespace EricksonLopez.Idempotency.Result;

/// <summary>
/// Provides a reflection-free, Native AOT-compatible <see cref="JsonConverter{T}"/> for non-generic
/// <see cref="EricksonLopez.Result.Result"/> instances.
/// </summary>
public sealed class ResultJsonConverter : JsonConverter<EricksonLopez.Result.Result>
{
    /// <summary>
    /// Gets a shared singleton instance of <see cref="ResultJsonConverter"/>.
    /// </summary>
    public static ResultJsonConverter Instance { get; } = new();

    /// <inheritdoc />
    [SuppressMessage("EricksonLopez.Result", "RESULT012", Justification = "Preserves deserialization of explicit uninitialized wire markers ('isUninitialized': true) to default(Result) for idempotency replay compatibility.")]
    public override EricksonLopez.Result.Result Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected StartObject token when deserializing Result.");
        }

        var hasIsSuccess = false;
        var isSuccess = false;
        var isUninitialized = false;
        Error? error = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.ValueTextEquals("isUninitialized"u8))
            {
                reader.Read();
                isUninitialized = reader.TokenType == JsonTokenType.True;
            }
            else if (reader.ValueTextEquals("isSuccess"u8) || reader.ValueTextEquals("IsSuccess"u8))
            {
                reader.Read();
                if (reader.TokenType is JsonTokenType.True or JsonTokenType.False)
                {
                    isSuccess = reader.GetBoolean();
                    hasIsSuccess = true;
                }
            }
            else if (reader.ValueTextEquals("error"u8) || reader.ValueTextEquals("Error"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    error = ReadErrorObject(ref reader);
                }
                else
                {
                    reader.Skip();
                }
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        if (isUninitialized || !hasIsSuccess)
        {
            return default;
        }

        return isSuccess
            ? EricksonLopez.Result.Result.Success()
            : EricksonLopez.Result.Result.Failure(error ?? Error.Failure("Idempotency.DeserializedFailure", "Replayed failed Result."));
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, EricksonLopez.Result.Result value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);

        writer.WriteStartObject();
        if (!value.IsSuccess && !value.IsFailure)
        {
            writer.WriteBoolean("isUninitialized", true);
            writer.WriteEndObject();
            return;
        }

        writer.WriteBoolean("isSuccess", value.IsSuccess);
        writer.WriteBoolean("isFailure", value.IsFailure);
        if (value.IsFailure)
        {
            writer.WritePropertyName("error");
            WriteErrorObject(writer, value.Error);
        }
        writer.WriteEndObject();
    }

    internal static Error ReadErrorObject(ref Utf8JsonReader reader)
    {
        const string FallbackCode = "Error.Unknown";
        const string FallbackDescription = "Replayed failed Result.";
        var code = FallbackCode;
        var description = FallbackDescription;
        var typeVal = (int)ErrorType.Failure;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.ValueTextEquals("code"u8) || reader.ValueTextEquals("Code"u8))
            {
                reader.Read();
                var rawCode = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                code = string.IsNullOrWhiteSpace(rawCode) ? FallbackCode : rawCode;
            }
            else if (reader.ValueTextEquals("description"u8) || reader.ValueTextEquals("Description"u8))
            {
                reader.Read();
                var rawDescription = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                description = string.IsNullOrWhiteSpace(rawDescription) ? FallbackDescription : rawDescription;
            }
            else if (reader.ValueTextEquals("type"u8) || reader.ValueTextEquals("Type"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var parsed))
                {
                    typeVal = parsed;
                }
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        var candidateType = (ErrorType)typeVal;
        var effectiveType = Enum.IsDefined(candidateType) ? candidateType : ErrorType.Failure;
        return Error.Create(code, description).WithType(effectiveType).Build();
    }

    internal static void WriteErrorObject(Utf8JsonWriter writer, Error error)
    {
        writer.WriteStartObject();
        writer.WriteString("code", error.Code);
        writer.WriteString("description", error.Description);
        writer.WriteNumber("type", (int)error.Type);
        writer.WriteEndObject();
    }
}
