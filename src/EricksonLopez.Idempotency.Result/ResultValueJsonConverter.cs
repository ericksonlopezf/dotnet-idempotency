// Copyright © Erickson Lopez. MIT License.
using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using EricksonLopez.Result;

namespace EricksonLopez.Idempotency.Result;

/// <summary>
/// Provides a reflection-free, Native AOT-compatible <see cref="JsonConverter{T}"/> for
/// <see cref="Result{TValue}"/> instances.
/// </summary>
/// <typeparam name="TValue">The inner success value type.</typeparam>
public sealed class ResultValueJsonConverter<TValue> : JsonConverter<Result<TValue>>
{
    private readonly JsonTypeInfo<TValue>? _explicitValueTypeInfo;

    /// <summary>
    /// Initializes a new instance of the <see cref="ResultValueJsonConverter{TValue}"/> class that resolves
    /// <see cref="JsonTypeInfo{TValue}"/> from the active <see cref="JsonSerializerOptions"/>.
    /// </summary>
    public ResultValueJsonConverter()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ResultValueJsonConverter{TValue}"/> class bound to an explicit
    /// source-generated <see cref="JsonTypeInfo{TValue}"/>.
    /// </summary>
    /// <param name="valueTypeInfo">The source-generated <see cref="JsonTypeInfo{TValue}"/> for <typeparamref name="TValue"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="valueTypeInfo"/> is <see langword="null"/>.</exception>
    public ResultValueJsonConverter(JsonTypeInfo<TValue> valueTypeInfo)
    {
        _explicitValueTypeInfo = valueTypeInfo ?? throw new ArgumentNullException(nameof(valueTypeInfo));
    }

    /// <inheritdoc />
    [SuppressMessage("EricksonLopez.Result", "RESULT012", Justification = "Preserves deserialization of explicit uninitialized wire markers ('isUninitialized': true) to default(Result<TValue>) for idempotency replay compatibility.")]
    public override Result<TValue> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected StartObject token when deserializing Result<T>.");
        }

        var valueTypeInfo = ResolveValueTypeInfo(options);
        var hasIsSuccess = false;
        var isSuccess = false;
        var isUninitialized = false;
        TValue? payload = default;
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
            else if (reader.ValueTextEquals("value"u8) || reader.ValueTextEquals("Value"u8))
            {
                reader.Read();
                payload = JsonSerializer.Deserialize(ref reader, valueTypeInfo);
            }
            else if (reader.ValueTextEquals("error"u8) || reader.ValueTextEquals("Error"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    error = ResultJsonConverter.ReadErrorObject(ref reader);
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

        if (isSuccess)
        {
            return Result<TValue>.Success(payload!);
        }

        return Result<TValue>.Failure(error ?? Error.Failure("Idempotency.DeserializedFailure", "Replayed failed Result<T>."));
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, Result<TValue> value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(options);

        writer.WriteStartObject();
        if (!value.IsSuccess && !value.IsFailure)
        {
            writer.WriteBoolean("isUninitialized", true);
            writer.WriteEndObject();
            return;
        }

        writer.WriteBoolean("isSuccess", value.IsSuccess);
        writer.WriteBoolean("isFailure", value.IsFailure);
        if (value.IsSuccess)
        {
            var valueTypeInfo = ResolveValueTypeInfo(options);
            writer.WritePropertyName("value");
            JsonSerializer.Serialize(writer, value.Value, valueTypeInfo);
        }
        else
        {
            writer.WritePropertyName("error");
            ResultJsonConverter.WriteErrorObject(writer, value.Error);
        }

        writer.WriteEndObject();
    }

    private JsonTypeInfo<TValue> ResolveValueTypeInfo(JsonSerializerOptions options)
    {
        if (_explicitValueTypeInfo is not null)
        {
            return _explicitValueTypeInfo;
        }

        if (options.TryGetTypeInfo(typeof(TValue), out var rawTypeInfo) && rawTypeInfo is JsonTypeInfo<TValue> typedInfo)
        {
            return typedInfo;
        }

        throw new NotSupportedException(
            $"No JsonTypeInfo<{typeof(TValue).Name}> metadata was registered in JsonSerializerOptions. Register the source-generated JsonSerializerContext for '{typeof(TValue).Name}' in IdempotencyOptions.JsonTypeInfoResolvers.");
    }
}
