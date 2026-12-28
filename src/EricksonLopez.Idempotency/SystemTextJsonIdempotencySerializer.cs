// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Provides a Native AOT compatible implementation of <see cref="IIdempotencySerializer"/> using <see cref="System.Text.Json"/>.
/// </summary>
/// <remarks>
/// When runtime reflection is disabled (<c>PublishAot=true</c>), this serializer strictly uses source-generated
/// <see cref="IdempotencyJsonContext"/> metadata combined with any <see cref="IdempotencyOptions.JsonTypeInfoResolvers"/>
/// registered by the application, never instantiating <see cref="DefaultJsonTypeInfoResolver"/>.
/// </remarks>
public sealed class SystemTextJsonIdempotencySerializer : IIdempotencySerializer
{
    private readonly JsonSerializerOptions _options;

    /// <summary>
    /// Gets the underlying <see cref="JsonSerializerOptions"/> configured for this serializer instance.
    /// </summary>
    public JsonSerializerOptions SerializerOptions => _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="SystemTextJsonIdempotencySerializer"/> class using default serializer options.
    /// </summary>
    public SystemTextJsonIdempotencySerializer()
        : this((IdempotencyOptions?)null)
    {
    }

    /// <summary>
    /// Creates a new <see cref="SystemTextJsonIdempotencySerializer"/> combining <see cref="IdempotencyJsonContext"/>
    /// with any additional <see cref="IdempotencyOptions.JsonTypeInfoResolvers"/> configured on <paramref name="idempotencyOptions"/>.
    /// </summary>
    /// <param name="idempotencyOptions">The optional idempotency options containing additional <see cref="IJsonTypeInfoResolver"/> instances.</param>
    /// <returns>A configured <see cref="SystemTextJsonIdempotencySerializer"/> instance.</returns>
    public static SystemTextJsonIdempotencySerializer Create(IdempotencyOptions? idempotencyOptions) =>
        new(idempotencyOptions);

    private SystemTextJsonIdempotencySerializer(IdempotencyOptions? idempotencyOptions)
    {
        var resolvers = new List<IJsonTypeInfoResolver> { IdempotencyJsonContext.Default };
        if (idempotencyOptions?.JsonTypeInfoResolvers is { Count: > 0 } extraResolvers)
        {
            foreach (var resolver in extraResolvers)
            {
                if (resolver is not null && !resolvers.Contains(resolver))
                {
                    resolvers.Add(resolver);
                }
            }
        }

        if (JsonSerializer.IsReflectionEnabledByDefault)
        {
            resolvers.Add(CreateReflectionFallbackResolver());
        }

        _options = new JsonSerializerOptions
        {
            TypeInfoResolver = resolvers.Count == 1 ? resolvers[0] : JsonTypeInfoResolver.Combine(resolvers.ToArray()),
            PropertyNameCaseInsensitive = true
        };

        if (JsonSerializer.IsReflectionEnabledByDefault)
        {
            RegisterReflectionConverters(_options);
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SystemTextJsonIdempotencySerializer"/> class with custom options.
    /// </summary>
    /// <param name="options">The custom serializer options.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public SystemTextJsonIdempotencySerializer(JsonSerializerOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <inheritdoc />
    [UnconditionalSuppressMessage("Trimming", "IL2026:MembersAnnotatedWithRequiresUnreferencedCode", Justification = "Guarded by JsonSerializer.IsReflectionEnabledByDefault; AOT builds bind exclusively to source-generated IJsonTypeInfoResolver instances.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode", Justification = "Guarded by JsonSerializer.IsReflectionEnabledByDefault; AOT builds bind exclusively to source-generated IJsonTypeInfoResolver instances.")]
    public byte[] Serialize<T>(T value) =>
        TryResolveTypeInfo<T>(out var typeInfo)
            ? JsonSerializer.SerializeToUtf8Bytes(value, typeInfo)
            : JsonSerializer.SerializeToUtf8Bytes(value, _options);

    /// <inheritdoc />
    [UnconditionalSuppressMessage("Trimming", "IL2026:MembersAnnotatedWithRequiresUnreferencedCode", Justification = "Guarded by JsonSerializer.IsReflectionEnabledByDefault; AOT builds bind exclusively to source-generated IJsonTypeInfoResolver instances.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode", Justification = "Guarded by JsonSerializer.IsReflectionEnabledByDefault; AOT builds bind exclusively to source-generated IJsonTypeInfoResolver instances.")]
    public T? Deserialize<T>(ReadOnlyMemory<byte> bytes) =>
        TryResolveTypeInfo<T>(out var typeInfo)
            ? JsonSerializer.Deserialize(bytes.Span, typeInfo)
            : JsonSerializer.Deserialize<T>(bytes.Span, _options);

    private bool TryResolveTypeInfo<T>([NotNullWhen(true)] out JsonTypeInfo<T>? typeInfo)
    {
        if (_options.TypeInfoResolver is not null &&
            _options.TryGetTypeInfo(typeof(T), out var rawTypeInfo) &&
            rawTypeInfo is JsonTypeInfo<T> resolved)
        {
            typeInfo = resolved;
            return true;
        }

        if (!JsonSerializer.IsReflectionEnabledByDefault)
        {
            throw new NotSupportedException(
                $"No source-generated JsonTypeInfo metadata was registered for '{typeof(T)}' in IdempotencyOptions.JsonTypeInfoResolvers and reflection-based JSON serialization is disabled.");
        }

        typeInfo = null;
        return false;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:MembersAnnotatedWithRequiresUnreferencedCode", Justification = "Invoked strictly when JsonSerializer.IsReflectionEnabledByDefault is true; trimmed away under PublishAot.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode", Justification = "Invoked strictly when JsonSerializer.IsReflectionEnabledByDefault is true; trimmed away under PublishAot.")]
    private static void RegisterReflectionConverters(JsonSerializerOptions options) =>
        options.Converters.Add(new ReflectionResultJsonConverterFactory());

    [UnconditionalSuppressMessage("Trimming", "IL2026:MembersAnnotatedWithRequiresUnreferencedCode", Justification = "Invoked strictly when JsonSerializer.IsReflectionEnabledByDefault is true; trimmed away under PublishAot.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode", Justification = "Invoked strictly when JsonSerializer.IsReflectionEnabledByDefault is true; trimmed away under PublishAot.")]
    private static DefaultJsonTypeInfoResolver CreateReflectionFallbackResolver()
    {
        var defaultResolver = new DefaultJsonTypeInfoResolver();
        defaultResolver.Modifiers.Add(ModifyReflectionTypeInfo);
        return defaultResolver;
    }

    [RequiresUnreferencedCode("JIT reflection fallback modifier; never executed when JsonSerializer.IsReflectionEnabledByDefault is false.")]
    [RequiresDynamicCode("JIT reflection fallback modifier; never executed when JsonSerializer.IsReflectionEnabledByDefault is false.")]
    private static void ModifyReflectionTypeInfo(JsonTypeInfo typeInfo)
    {
        var isSuccessProp = typeInfo.Properties.FirstOrDefault(p => p.Name.Equals("IsSuccess", StringComparison.OrdinalIgnoreCase));
        var isFailureProp = typeInfo.Properties.FirstOrDefault(p => p.Name.Equals("IsFailure", StringComparison.OrdinalIgnoreCase));
        if (isSuccessProp != null && isFailureProp != null)
        {
            foreach (var prop in typeInfo.Properties)
            {
                var defaultValue = prop.PropertyType.IsValueType && Nullable.GetUnderlyingType(prop.PropertyType) == null
                    ? Activator.CreateInstance(prop.PropertyType)
                    : null;
                if (prop.Name.Equals("Error", StringComparison.OrdinalIgnoreCase))
                {
                    var originalGetter = prop.Get;
                    prop.Get = obj =>
                    {
                        if (obj != null && isSuccessProp.Get?.Invoke(obj) is true)
                        {
                            return defaultValue;
                        }
                        return originalGetter != null && obj != null ? originalGetter(obj) : defaultValue;
                    };
                    prop.ShouldSerialize = (obj, _) => obj != null && isFailureProp.Get?.Invoke(obj) is true;
                }
                else if (prop.Name.Equals("Value", StringComparison.OrdinalIgnoreCase))
                {
                    var originalGetter = prop.Get;
                    prop.Get = obj =>
                    {
                        if (obj != null && isFailureProp.Get?.Invoke(obj) is true)
                        {
                            return defaultValue;
                        }
                        return originalGetter != null && obj != null ? originalGetter(obj) : defaultValue;
                    };
                    prop.ShouldSerialize = (obj, _) => obj != null && isSuccessProp.Get?.Invoke(obj) is true;
                }
            }
        }
    }

    /// <summary>
    /// Reflection-mode converter supporting full round-trip serialization and deserialization of <c>EricksonLopez.Result.Result</c>
    /// and <c>EricksonLopez.Result.Result&lt;T&gt;</c> readonly structs without introducing a direct assembly dependency from Core.
    /// Registered strictly when <see cref="JsonSerializer.IsReflectionEnabledByDefault"/> is <see langword="true"/>.
    /// </summary>
    [RequiresUnreferencedCode("JIT reflection converter; excluded under Native AOT where ResultIdempotencyJsonConverter is used.")]
    [RequiresDynamicCode("JIT reflection converter; excluded under Native AOT where ResultIdempotencyJsonConverter is used.")]
    private sealed class ReflectionResultJsonConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) =>
            typeToConvert.IsValueType &&
            string.Equals(typeToConvert.Namespace, "EricksonLopez.Result", StringComparison.Ordinal) &&
            (string.Equals(typeToConvert.Name, "Result", StringComparison.Ordinal) ||
             (typeToConvert.IsGenericType && string.Equals(typeToConvert.Name, "Result`1", StringComparison.Ordinal)));

        public override JsonConverter? CreateConverter(Type typeToConvert, JsonSerializerOptions options)
        {
            var converterType = typeof(ReflectionResultConverter<>).MakeGenericType(typeToConvert);
            return (JsonConverter?)Activator.CreateInstance(converterType);
        }
    }

    [RequiresUnreferencedCode("JIT reflection converter; excluded under Native AOT where ResultIdempotencyJsonConverter is used.")]
    [RequiresDynamicCode("JIT reflection converter; excluded under Native AOT where ResultIdempotencyJsonConverter is used.")]
    private sealed class ReflectionResultConverter<TResultStruct> : JsonConverter<TResultStruct>
        where TResultStruct : struct
    {
        private static readonly Type _resultType = typeof(TResultStruct);
        private static readonly bool _isGenericResult = _resultType.IsGenericType;
        private static readonly Type? _payloadType = _isGenericResult ? _resultType.GetGenericArguments()[0] : null;
        private static readonly PropertyInfo? _isSuccessProp = _resultType.GetProperty("IsSuccess", BindingFlags.Public | BindingFlags.Instance);
        private static readonly PropertyInfo? _isFailureProp = _resultType.GetProperty("IsFailure", BindingFlags.Public | BindingFlags.Instance);
        private static readonly PropertyInfo? _errorProp = _resultType.GetProperty("Error", BindingFlags.Public | BindingFlags.Instance);
        private static readonly PropertyInfo? _valueProp = _resultType.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
        private static readonly MethodInfo? _failureFactory = _resultType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m => m.Name == "Failure" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.Name == "Error");
        private static readonly MethodInfo? _successFactory = _resultType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m => m.Name == "Success" && m.GetParameters().Length == (_isGenericResult ? 1 : 0));

        public override TResultStruct Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            var root = doc.RootElement;

            var isSuccess = false;
            var hasIsSuccess = false;
            if (root.TryGetProperty("isSuccess", out var sProp) || root.TryGetProperty("IsSuccess", out sProp))
            {
                if (sProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    isSuccess = sProp.GetBoolean();
                    hasIsSuccess = true;
                }
            }

            if (!hasIsSuccess)
            {
                return default;
            }

            if (isSuccess)
            {
                if (!_isGenericResult)
                {
                    return _successFactory != null ? (TResultStruct)_successFactory.Invoke(null, null)! : default;
                }

                object? payload = null;
                if (_payloadType != null && (root.TryGetProperty("value", out var vProp) || root.TryGetProperty("Value", out vProp)))
                {
                    payload = vProp.Deserialize(_payloadType, options);
                }
                else if (_payloadType is { IsValueType: true } && Nullable.GetUnderlyingType(_payloadType) == null)
                {
                    payload = Activator.CreateInstance(_payloadType);
                }

                return _successFactory != null ? (TResultStruct)_successFactory.Invoke(null, [payload])! : default;
            }

            if (_errorProp != null && _failureFactory != null)
            {
                var errorType = _errorProp.PropertyType;
                object? errorObj = null;
                if (root.TryGetProperty("error", out var eProp) || root.TryGetProperty("Error", out eProp))
                {
                    errorObj = ReconstructError(errorType, eProp);
                }

                errorObj ??= ReconstructDefaultError(errorType);
                if (errorObj != null)
                {
                    return (TResultStruct)_failureFactory.Invoke(null, [errorObj])!;
                }
            }

            return default;
        }

        public override void Write(Utf8JsonWriter writer, TResultStruct value, JsonSerializerOptions options)
        {
            object boxed = value;
            var isSuccess = _isSuccessProp?.GetValue(boxed) is true;
            var isFailure = _isFailureProp?.GetValue(boxed) is true;

            writer.WriteStartObject();
            if (!isSuccess && !isFailure)
            {
                writer.WriteBoolean("isUninitialized", true);
                writer.WriteEndObject();
                return;
            }

            writer.WriteBoolean("isSuccess", isSuccess);
            writer.WriteBoolean("isFailure", isFailure);

            if (isSuccess && _isGenericResult && _valueProp != null && _payloadType != null)
            {
                writer.WritePropertyName("value");
                var payload = _valueProp.GetValue(boxed);
                JsonSerializer.Serialize(writer, payload, _payloadType, options);
            }
            else if (isFailure && _errorProp != null)
            {
                writer.WritePropertyName("error");
                var err = _errorProp.GetValue(boxed);
                JsonSerializer.Serialize(writer, err, _errorProp.PropertyType, options);
            }

            writer.WriteEndObject();
        }

        private static object? ReconstructError(Type errorType, JsonElement eProp)
        {
            var code = (eProp.TryGetProperty("code", out var c) || eProp.TryGetProperty("Code", out c)) ? c.GetString() ?? "Error.Unknown" : "Error.Unknown";
            var desc = (eProp.TryGetProperty("description", out var d) || eProp.TryGetProperty("Description", out d)) ? d.GetString() ?? string.Empty : string.Empty;
            var typeVal = (eProp.TryGetProperty("type", out var t) || eProp.TryGetProperty("Type", out t)) && t.ValueKind == JsonValueKind.Number ? t.GetInt32() : 0;

            var factoryName = typeVal switch
            {
                1 => "Validation",
                2 => "NotFound",
                3 => "Conflict",
                4 => "Unauthorized",
                5 => "Forbidden",
                _ => "Failure"
            };

            var factory = errorType.GetMethod(factoryName, BindingFlags.Public | BindingFlags.Static, [typeof(string), typeof(string)])
                ?? errorType.GetMethod("Failure", BindingFlags.Public | BindingFlags.Static, [typeof(string), typeof(string)]);

            return factory?.Invoke(null, [code, desc]);
        }

        private static object? ReconstructDefaultError(Type errorType) =>
            errorType.GetMethod("Failure", BindingFlags.Public | BindingFlags.Static, [typeof(string), typeof(string)])
                ?.Invoke(null, ["Idempotency.DeserializedFailure", "Replayed failed Result."]);
    }
}
