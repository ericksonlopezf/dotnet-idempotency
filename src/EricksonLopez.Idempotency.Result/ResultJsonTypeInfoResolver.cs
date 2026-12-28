// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using EricksonLopez.Result;

namespace EricksonLopez.Idempotency.Result;

/// <summary>
/// Provides a reflection-free, Native AOT-compatible <see cref="IJsonTypeInfoResolver"/> that supplies
/// <see cref="JsonTypeInfo"/> metadata for <see cref="EricksonLopez.Result.Result"/> and statically registered
/// <see cref="Result{TValue}"/> payload types using <see cref="JsonMetadataServices.CreateValueInfo{T}"/>.
/// </summary>
public sealed class ResultJsonTypeInfoResolver : IJsonTypeInfoResolver
{
    private readonly Dictionary<Type, Func<JsonSerializerOptions, JsonTypeInfo>> _factories = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="ResultJsonTypeInfoResolver"/> class pre-registered for
    /// non-generic <see cref="EricksonLopez.Result.Result"/>.
    /// </summary>
    public ResultJsonTypeInfoResolver()
    {
        _factories[typeof(EricksonLopez.Result.Result)] = static options =>
            JsonMetadataServices.CreateValueInfo<EricksonLopez.Result.Result>(options, ResultJsonConverter.Instance);
    }

    /// <summary>
    /// Registers reflection-free serialization metadata for <see cref="Result{TValue}"/> using the active
    /// <see cref="JsonSerializerOptions"/> resolver chain to serialize <typeparamref name="TValue"/>.
    /// </summary>
    /// <typeparam name="TValue">The success value type wrapped by <see cref="Result{TValue}"/>.</typeparam>
    /// <returns>The current <see cref="ResultJsonTypeInfoResolver"/> instance for fluent chaining.</returns>
    public ResultJsonTypeInfoResolver AddResult<TValue>()
    {
        _factories[typeof(Result<TValue>)] = static options =>
            JsonMetadataServices.CreateValueInfo<Result<TValue>>(options, new ResultValueJsonConverter<TValue>());
        return this;
    }

    /// <summary>
    /// Registers reflection-free serialization metadata for <see cref="Result{TValue}"/> bound directly to an
    /// explicit source-generated <see cref="JsonTypeInfo{TValue}"/>.
    /// </summary>
    /// <typeparam name="TValue">The success value type wrapped by <see cref="Result{TValue}"/>.</typeparam>
    /// <param name="valueTypeInfo">The source-generated <see cref="JsonTypeInfo{TValue}"/> for <typeparamref name="TValue"/>.</param>
    /// <returns>The current <see cref="ResultJsonTypeInfoResolver"/> instance for fluent chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="valueTypeInfo"/> is <see langword="null"/>.</exception>
    public ResultJsonTypeInfoResolver AddResult<TValue>(JsonTypeInfo<TValue> valueTypeInfo)
    {
        var converter = new ResultValueJsonConverter<TValue>(valueTypeInfo);
        _factories[typeof(Result<TValue>)] = options =>
            JsonMetadataServices.CreateValueInfo<Result<TValue>>(options, converter);
        return this;
    }

    /// <inheritdoc />
    public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(options);
        return _factories.TryGetValue(type, out var factory) ? factory(options) : null;
    }
}
