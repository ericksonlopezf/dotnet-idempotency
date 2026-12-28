// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Testing;
using EricksonLopez.Result;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace EricksonLopez.Result
{
    public enum ErrorType
    {
        Failure = 0,
        Validation = 1,
        NotFound = 2,
        Conflict = 3,
        Unauthorized = 4,
        Forbidden = 5
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Test double matching EricksonLopez.Result.Error shape")]
    public readonly record struct Error(string Code, string Description, ErrorType Type)
    {
        public static Error Failure(string code, string description) => new(code, description, ErrorType.Failure);
        public static Error Validation(string code, string description) => new(code, description, ErrorType.Validation);
        public static Error NotFound(string code, string description) => new(code, description, ErrorType.NotFound);
        public static Error Conflict(string code, string description) => new(code, description, ErrorType.Conflict);
        public static Error Unauthorized(string code, string description) => new(code, description, ErrorType.Unauthorized);
        public static Error Forbidden(string code, string description) => new(code, description, ErrorType.Forbidden);
    }

    public readonly struct Wrapper<T>
    {
        public T Value { get; init; }
    }

    public sealed class FakeResultClass
    {
        public bool IsFailure => true;
    }

    public readonly struct Result
    {
        public bool IsSuccess { get; }
        public bool IsFailure { get; }
        public Error Error { get; }

        private Result(bool isSuccess, bool isFailure, Error error)
        {
            IsSuccess = isSuccess;
            IsFailure = isFailure;
            Error = error;
        }

        public static int DummyNoArgs() => 0;
        public static int DummyOneArg(int unused) => unused;
        public static Result Success() => new(true, false, default);
        public static Result Failure(Error error) => new(false, true, error);
    }

    public readonly struct Result<T>
    {
        [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Test double verifying static reflection factory lookup")]
        public static int DummyOneArg(int unused) => unused;
        public bool IsSuccess { get; }
        public bool IsFailure { get; }
        public T? Value { get; }
        public Error Error { get; }

        private Result(bool isSuccess, bool isFailure, T? value, Error error)
        {
            IsSuccess = isSuccess;
            IsFailure = isFailure;
            Value = value;
            Error = error;
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Test double matching EricksonLopez.Result.Result<T> shape")]
        public static Result<T> Success(T value) => new(true, false, value, default);
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Test double matching EricksonLopez.Result.Result<T> shape")]
        public static Result<T> Failure(Error error) => new(false, true, default, error);
    }
}

namespace EricksonLopez.Idempotency.Tests
{
    namespace FakeResultNs
    {
        public readonly struct Result
        {
            public bool IsSuccess { get; init; }
        }
    }

    public sealed record KillOrderDto(string OrderId, int Quantity);

    public sealed class ReflectionShapeResultModel
    {
        public bool IsSuccess { get; set; }
        public bool IsFailure { get; set; }
        public int Value { get; set; }
        public string? Error { get; set; }
    }

    public sealed class ReflectionWriteOnlyResultModel
    {
        private int _val;
        private string? _err;
        public bool IsSuccess { get; set; }
        public bool IsFailure { get; set; }
        public int Value { set => _val = value; }
        public string? Error { set => _err = value; }
        public int ReadValForNoWarn() => _val;
        public string? ReadErrForNoWarn() => _err;
    }

    [JsonSerializable(typeof(KillOrderDto))]
    internal sealed partial class KillCustomJsonContext : JsonSerializerContext
    {
    }

    public sealed class CoreMutationKillTests
    {
        [Fact]
        public void SystemTextJsonIdempotencySerializer_CreateAndReflectionResultConverter_RoundtripsAllResultStatesAndErrorTypes()
        {
            var opts = new IdempotencyOptions();
            opts.JsonTypeInfoResolvers.Add(null!);
            opts.JsonTypeInfoResolvers.Add(IdempotencyJsonContext.Default); // duplicate filtered out
            opts.JsonTypeInfoResolvers.Add(KillCustomJsonContext.Default);
            opts.JsonTypeInfoResolvers.Add(KillCustomJsonContext.Default); // duplicate custom filtered out

            var serializer = SystemTextJsonIdempotencySerializer.Create(opts);
            serializer.SerializerOptions.PropertyNameCaseInsensitive.Should().BeTrue();

            // 1. Source-generated DTO fast-path
            var dtoBytes = serializer.Serialize(new KillOrderDto("ord-1", 5));
            var dtoBack = serializer.Deserialize<KillOrderDto>(dtoBytes);
            dtoBack.Should().Be(new KillOrderDto("ord-1", 5));

            // 2. Reflection modifier omits Value on failure and Error on success, plus null-target and write-only guards (kills L167, L180)
            var classResSucc = new ReflectionShapeResultModel { IsSuccess = true, IsFailure = false, Value = 42, Error = "ignored" };
            var classJsonSucc = Encoding.UTF8.GetString(serializer.Serialize(classResSucc));
            classJsonSucc.Should().Contain("\"Value\":42");
            classJsonSucc.Should().NotContain("ignored");

            var classResFail = new ReflectionShapeResultModel { IsSuccess = false, IsFailure = true, Value = 99, Error = "boom" };
            var classJsonFail = Encoding.UTF8.GetString(serializer.Serialize(classResFail));
            classJsonFail.Should().Contain("boom");
            classJsonFail.Should().NotContain("99");

            var reflShapeTypeInfo = serializer.SerializerOptions.GetTypeInfo(typeof(ReflectionShapeResultModel));
            foreach (var p in reflShapeTypeInfo.Properties)
            {
                if (p.Name == "Error")
                {
                    p.Get!(null!).Should().BeNull();
                }
                else if (p.Name == "Value")
                {
                    p.Get!(null!).Should().Be(0);
                }
            }

            var writeOnlyModel = new ReflectionWriteOnlyResultModel { IsSuccess = false, IsFailure = true, Value = 5, Error = "wo" };
            writeOnlyModel.ReadValForNoWarn().Should().Be(5);
            writeOnlyModel.ReadErrForNoWarn().Should().Be("wo");
            var woJson = Encoding.UTF8.GetString(serializer.Serialize(writeOnlyModel));
            woJson.Should().Contain("\"Error\":null");

            // 3. Non-generic Result: Success (never emits "error", kills L310), Failure, Uninitialized
            var ngSuccBytes = serializer.Serialize(EricksonLopez.Result.Result.Success());
            var ngSuccJson = Encoding.UTF8.GetString(ngSuccBytes);
            ngSuccJson.Should().Contain("\"isSuccess\":true");
            ngSuccJson.Should().NotContain("\"error\"");
            var ngSuccBack = serializer.Deserialize<EricksonLopez.Result.Result>(ngSuccBytes);
            ngSuccBack.IsSuccess.Should().BeTrue();
            ngSuccBack.IsFailure.Should().BeFalse();

            var ngUninitBytes = serializer.Serialize(default(EricksonLopez.Result.Result));
            Encoding.UTF8.GetString(ngUninitBytes).Should().Contain("\"isUninitialized\":true");
            var ngUninitBack = serializer.Deserialize<EricksonLopez.Result.Result>(ngUninitBytes);
            ngUninitBack.IsSuccess.Should().BeFalse();
            ngUninitBack.IsFailure.Should().BeFalse();

            // 4. Generic Result<T>: Success, Failure across all ErrorTypes, Uninitialized, PascalCase & missing payload
            var gSuccBytes = serializer.Serialize(EricksonLopez.Result.Result<int>.Success(77));
            var gSuccBack = serializer.Deserialize<EricksonLopez.Result.Result<int>>(gSuccBytes);
            gSuccBack.IsSuccess.Should().BeTrue();
            gSuccBack.Value.Should().Be(77);

            Error[] allErrors =
            [
                Error.Failure("E0", "fail"),
                Error.Validation("E1", "val"),
                Error.NotFound("E2", "nf"),
                Error.Conflict("E3", "conf"),
                Error.Unauthorized("E4", "unauth"),
                Error.Forbidden("E5", "forb")
            ];
            foreach (var err in allErrors)
            {
                var failBytes = serializer.Serialize(EricksonLopez.Result.Result<int>.Failure(err));
                var failBack = serializer.Deserialize<EricksonLopez.Result.Result<int>>(failBytes);
                failBack.IsFailure.Should().BeTrue();
                failBack.Error.Should().Be(err);
            }

            // PascalCase JSON without value (ValueType default) and PascalCase "Value": 88, plus ReconstructDefaultError exact Description
            var pascalSuccWithValue = serializer.Deserialize<EricksonLopez.Result.Result<int>>(Encoding.UTF8.GetBytes("{\"IsSuccess\":true,\"Value\":88}"));
            pascalSuccWithValue.IsSuccess.Should().BeTrue();
            pascalSuccWithValue.Value.Should().Be(88);

            var pascalSucc = Encoding.UTF8.GetBytes("{\"IsSuccess\":true}");
            var pascalSuccBack = serializer.Deserialize<EricksonLopez.Result.Result<int>>(pascalSucc);
            pascalSuccBack.IsSuccess.Should().BeTrue();
            pascalSuccBack.Value.Should().Be(0);

            var pascalFailNoError = Encoding.UTF8.GetBytes("{\"IsSuccess\":false}");
            var pascalFailBack = serializer.Deserialize<EricksonLopez.Result.Result<int>>(pascalFailNoError);
            pascalFailBack.IsFailure.Should().BeTrue();
            pascalFailBack.Error.Code.Should().Be("Idempotency.DeserializedFailure");
            pascalFailBack.Error.Description.Should().Be("Replayed failed Result.");

            var pascalFailExplicitError = Encoding.UTF8.GetBytes("{\"IsSuccess\":false,\"Error\":{\"Code\":\"C1\",\"Description\":\"D1\",\"Type\":3}}");
            var pascalFailExplicitBack = serializer.Deserialize<EricksonLopez.Result.Result<int>>(pascalFailExplicitError);
            pascalFailExplicitBack.Error.Should().Be(Error.Conflict("C1", "D1"));

            // Additional serializer edge cases to eliminate surviving mutants
            var defaultSer = new SystemTextJsonIdempotencySerializer();
            defaultSer.SerializerOptions.PropertyNameCaseInsensitive.Should().BeTrue();
            defaultSer.SerializerOptions.PropertyNamingPolicy.Should().BeNull();
            defaultSer.SerializerOptions.DefaultIgnoreCondition.Should().Be(JsonIgnoreCondition.Never);
            defaultSer.SerializerOptions.TypeInfoResolver.Should().NotBeNull();
            var defaultProblemTypeInfo = defaultSer.SerializerOptions.TypeInfoResolver!.GetTypeInfo(typeof(IdempotencyProblemDetails), defaultSer.SerializerOptions);
            defaultProblemTypeInfo.Should().NotBeNull();
            defaultProblemTypeInfo!.OriginatingResolver.Should().BeSameAs(IdempotencyJsonContext.Default);
            var nullCreated = SystemTextJsonIdempotencySerializer.Create(null);
            nullCreated.SerializerOptions.TypeInfoResolver!.GetTypeInfo(typeof(IdempotencyProblemDetails), nullCreated.SerializerOptions).Should().NotBeNull();
            ((Action)(() => _ = new SystemTextJsonIdempotencySerializer(null!))).Should().Throw<ArgumentNullException>();

            // Fast-path TypeInfoResolver non-null vs null TypeInfoResolver fallback
            var customOptsOnly = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = KillCustomJsonContext.Default };
            var customResolverSer = new SystemTextJsonIdempotencySerializer(customOptsOnly);
            var fastBytes = customResolverSer.Serialize(new KillOrderDto("fast", 2));
            customResolverSer.Deserialize<KillOrderDto>(fastBytes).Should().Be(new KillOrderDto("fast", 2));

            var noResolverSer = new SystemTextJsonIdempotencySerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = null });
            var fallbackDtoBytes = noResolverSer.Serialize(new KillOrderDto("no-res", 3));
            noResolverSer.Deserialize<KillOrderDto>(fallbackDtoBytes).Should().Be(new KillOrderDto("no-res", 3));

            // Reflection shape when BOTH IsSuccess == false and IsFailure == false -> both Value and Error omitted
            var classResUninit = new ReflectionShapeResultModel { IsSuccess = false, IsFailure = false, Value = 99, Error = "ignored" };
            var classJsonUninit = Encoding.UTF8.GetString(serializer.Serialize(classResUninit));
            classJsonUninit.Should().NotContain("99");
            classJsonUninit.Should().NotContain("ignored");

            // Negative CanConvert paths (different namespace struct named Result, generic struct in EricksonLopez.Result != Result`1, Error struct)
            var fakeNsBytes = serializer.Serialize(new FakeResultNs.Result { IsSuccess = true });
            Encoding.UTF8.GetString(fakeNsBytes).Should().NotContain("isUninitialized");
            serializer.Deserialize<FakeResultNs.Result>(fakeNsBytes).IsSuccess.Should().BeTrue();

            var wrapperBytes = serializer.Serialize(new Wrapper<int> { Value = 11 });
            serializer.Deserialize<Wrapper<int>>(wrapperBytes).Value.Should().Be(11);

            var errRoundtrip = serializer.Deserialize<Error>(serializer.Serialize(Error.Validation("V1", "bad")));
            errRoundtrip.Should().Be(Error.Validation("V1", "bad"));

            // Generic Result<T> success JSON omits error & sets isFailure=false; uninitialized Result<T> emits isUninitialized=true
            Encoding.UTF8.GetString(gSuccBytes).Should().NotContain("\"error\"");
            Encoding.UTF8.GetString(gSuccBytes).Should().Contain("\"isFailure\":false");

            var gUninitBytes = serializer.Serialize(default(EricksonLopez.Result.Result<int>));
            Encoding.UTF8.GetString(gUninitBytes).Should().Contain("\"isUninitialized\":true");
            var gUninitBack = serializer.Deserialize<EricksonLopez.Result.Result<int>>(gUninitBytes);
            gUninitBack.IsSuccess.Should().BeFalse();
            gUninitBack.IsFailure.Should().BeFalse();

            // Reference payload type & Nullable<int> without "value" -> payload remains null (no Activator.CreateInstance)
            var strSuccBack = serializer.Deserialize<EricksonLopez.Result.Result<string>>(Encoding.UTF8.GetBytes("{\"isSuccess\":true}"));
            strSuccBack.IsSuccess.Should().BeTrue();
            strSuccBack.Value.Should().BeNull();

            var nullableSuccBack = serializer.Deserialize<EricksonLopez.Result.Result<int?>>(Encoding.UTF8.GetBytes("{\"isSuccess\":true}"));
            nullableSuccBack.IsSuccess.Should().BeTrue();
            nullableSuccBack.Value.Should().BeNull();

            // Non-object JSON throws JsonException
            ((Action)(() => serializer.Deserialize<EricksonLopez.Result.Result<int>>(Encoding.UTF8.GetBytes("[]"))))
                .Should().Throw<JsonException>();

            // IsFailure=true with no IsSuccess -> uninitialized (requires hasIsSuccess)
            var explicitNoIsSuccess = serializer.Deserialize<EricksonLopez.Result.Result<int>>(Encoding.UTF8.GetBytes("{\"isFailure\":true,\"error\":{\"code\":\"C1\",\"description\":\"D1\",\"type\":3}}"));
            explicitNoIsSuccess.IsSuccess.Should().BeFalse();
            explicitNoIsSuccess.IsFailure.Should().BeFalse();

            // CamelCase error fallback fields (null values & missing fields & non-number type & unknown enum int -> Failure fallback)
            var missingCodeErr = serializer.Deserialize<EricksonLopez.Result.Result<int>>(Encoding.UTF8.GetBytes("{\"isSuccess\":false,\"error\":{\"description\":\"only-desc\",\"type\":\"not-a-number\"}}"));
            missingCodeErr.IsFailure.Should().BeTrue();
            missingCodeErr.Error.Code.Should().Be("Error.Unknown");
            missingCodeErr.Error.Description.Should().Be("only-desc");
            missingCodeErr.Error.Type.Should().Be(ErrorType.Failure);

            var nullFieldsErr = serializer.Deserialize<EricksonLopez.Result.Result<int>>(Encoding.UTF8.GetBytes("{\"isSuccess\":false,\"error\":{\"code\":null,\"description\":null}}"));
            nullFieldsErr.Error.Code.Should().Be("Error.Unknown");
            nullFieldsErr.Error.Description.Should().BeEmpty();

            var camelTypeErr = serializer.Deserialize<EricksonLopez.Result.Result<int>>(Encoding.UTF8.GetBytes("{\"isSuccess\":false,\"error\":{\"code\":\"C8\",\"description\":\"camel-desc\",\"type\":3}}"));
            camelTypeErr.Error.Should().Be(Error.Conflict("C8", "camel-desc"));

            var unknownTypeErr = serializer.Deserialize<EricksonLopez.Result.Result<int>>(Encoding.UTF8.GetBytes("{\"isSuccess\":false,\"error\":{\"code\":\"C9\",\"description\":\"D9\",\"type\":999}}"));
            unknownTypeErr.Error.Should().Be(Error.Failure("C9", "D9"));

            var pascalTypeErr = serializer.Deserialize<EricksonLopez.Result.Result<int>>(Encoding.UTF8.GetBytes("{\"IsSuccess\":false,\"Error\":{\"Code\":\"C10\",\"Description\":\"D10\",\"Type\":0}}"));
            pascalTypeErr.Error.Should().Be(Error.Failure("C10", "D10"));

            var noDescErr = serializer.Deserialize<EricksonLopez.Result.Result<int>>(Encoding.UTF8.GetBytes("{\"isSuccess\":false,\"error\":{\"code\":\"C-no-desc\"}}"));
            noDescErr.Error.Code.Should().Be("C-no-desc");
            noDescErr.Error.Description.Should().BeEmpty();

            // Create(opts) resolver deduplication & null filtering verified via probe resolver
            var probeResolver = new SpyProbeResolver();
            var dedupOpts = new IdempotencyOptions();
            dedupOpts.JsonTypeInfoResolvers.Add(null!);
            dedupOpts.JsonTypeInfoResolvers.Add(probeResolver);
            dedupOpts.JsonTypeInfoResolvers.Add(probeResolver);
            var dedupSer = SystemTextJsonIdempotencySerializer.Create(dedupOpts);
            dedupSer.SerializerOptions.TryGetTypeInfo(typeof(UnresolvableProbeType), out _);
            probeResolver.ProbeCalls.Should().Be(1, "null resolvers ignored and duplicate resolvers deduplicated");

            // Spy IJsonTypeInfoResolver verifies fast-path GetTypeInfo usage when TypeInfoResolver != null
            var spyResolver = new SpyTypeInfoResolver();
            var spySer = new SystemTextJsonIdempotencySerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = spyResolver });
            var spyBytes = spySer.Serialize(new KillOrderDto("spy", 9));
            spySer.Deserialize<KillOrderDto>(spyBytes).Should().Be(new KillOrderDto("spy", 9));
            spyResolver.Calls.Should().BeGreaterThanOrEqualTo(2);
        }

        [Fact]
        public async Task IdempotencyEngine_SerializedResultFailureAndFallbackTtl_EnforcesFailurePolicyAndCacheBounds()
        {
            var store = new InMemoryIdempotencyStore();
            var fallback = new MemoryFallbackCache();
            var options = new IdempotencyOptions
            {
                CacheOnlySuccessResponses = true,
                DefaultRetentionDuration = TimeSpan.FromMinutes(10),
                StoreResilience = new StoreResilienceOptions
                {
                    EnableFallbackCache = true,
                    FallbackCacheRetention = TimeSpan.FromMinutes(5)
                }
            };
            var engine = new IdempotencyEngine(
                store,
                new DefaultIdempotencyPolicy(options),
                SystemTextJsonIdempotencySerializer.Create(options),
                new AsyncLocalIdempotencyContextAccessor(),
                NullLogger<IdempotencyEngine>.Instance,
                fallback,
                options);

            var tenant = Guid.NewGuid();
            var key = new IdempotencyKey("eng-res-1");
            const string scopeWithDelims = "orders:v1%prod";

            // First execution returns failed Result<T> -> must mark failed & NOT replay
            var execCount = 0;
            var res1 = await engine.ExecuteAsync(
                tenant, scopeWithDelims, key, "fp-r",
                _ =>
                {
                    execCount++;
                    return Task.FromResult(execCount == 1
                        ? EricksonLopez.Result.Result<int>.Failure(Error.Conflict("ORD.ERR", "try again"))
                        : EricksonLopez.Result.Result<int>.Success(42));
                });
            res1.IsFailure.Should().BeTrue();
            execCount.Should().Be(1);

            // Retry executes again and succeeds
            var res2 = await engine.ExecuteAsync(
                tenant, scopeWithDelims, key, "fp-r",
                _ =>
                {
                    execCount++;
                    return Task.FromResult(EricksonLopez.Result.Result<int>.Success(42));
                });
            res2.IsSuccess.Should().BeTrue();
            res2.Value.Should().Be(42);
            execCount.Should().Be(2);

            // Verify fallback cache got populated with escaped key (retention capped to 5m <= 10m)
            var escapedFallbackKey = $"{tenant:D}:orders%3Av1%25prod:eng-res-1";
            fallback.TryGet(escapedFallbackKey, out var cachedFallback).Should().BeTrue();
            cachedFallback.Should().NotBeNull();
            var nowBefore = cachedFallback!.CreatedAtUtc;
            cachedFallback.RetentionExpiresAtUtc.Should().BeCloseTo(nowBefore.Add(TimeSpan.FromMinutes(5)), TimeSpan.FromSeconds(5));

            // Scope starting at index 0 with ':' (kills IndexOfAny <= 0) & FallbackCacheRetention > DefaultRetentionDuration (clamped) & Zero & disabled
            var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
            var clockFallback = new MemoryFallbackCache(clock, maxCapacity: 100);
            var clampedOptions = new IdempotencyOptions
            {
                DefaultRetentionDuration = TimeSpan.FromMinutes(4),
                StoreResilience = new StoreResilienceOptions { EnableFallbackCache = true, FallbackCacheRetention = TimeSpan.FromMinutes(20) }
            };
            var clampedEngine = new IdempotencyEngine(store, new DefaultIdempotencyPolicy(clampedOptions), SystemTextJsonIdempotencySerializer.Create(clampedOptions), new AsyncLocalIdempotencyContextAccessor(), NullLogger<IdempotencyEngine>.Instance, clockFallback, clampedOptions, clock);
            await clampedEngine.ExecuteAsync(tenant, ":leading", new IdempotencyKey("eng-clamp"), "fp", _ => Task.FromResult(EricksonLopez.Result.Result<int>.Success(7)));
            clockFallback.TryGet($"{tenant:D}:%3Aleading:eng-clamp", out var clampedEntry).Should().BeTrue();
            clampedEntry!.RetentionExpiresAtUtc.Should().Be(clock.GetUtcNow().Add(TimeSpan.FromMinutes(4)));

            var zeroFallbackOptions = new IdempotencyOptions
            {
                DefaultRetentionDuration = TimeSpan.FromMinutes(4),
                StoreResilience = new StoreResilienceOptions { EnableFallbackCache = true, FallbackCacheRetention = TimeSpan.FromMinutes(4) }
            };
            zeroFallbackOptions.StoreResilience.FallbackCacheRetention = TimeSpan.Zero;
            var zeroFallbackEngine = new IdempotencyEngine(store, new DefaultIdempotencyPolicy(zeroFallbackOptions), SystemTextJsonIdempotencySerializer.Create(zeroFallbackOptions), new AsyncLocalIdempotencyContextAccessor(), NullLogger<IdempotencyEngine>.Instance, clockFallback, zeroFallbackOptions, clock);
            await zeroFallbackEngine.ExecuteAsync(tenant, "zero-fb", new IdempotencyKey("eng-zero"), "fp", _ => Task.FromResult(EricksonLopez.Result.Result<int>.Success(8)));
            clockFallback.TryGet($"{tenant:D}:zero-fb:eng-zero", out var zeroEntry).Should().BeTrue();
            zeroEntry!.RetentionExpiresAtUtc.Should().Be(clock.GetUtcNow().Add(TimeSpan.FromMinutes(4)));

            // EnableFallbackCache = false must NOT populate fallback cache; BuildCompositeCacheKey plain scope exact
            IdempotencyEngine.BuildCompositeCacheKey(tenant, "plain", "k").Should().Be($"{tenant:D}:plain:k");
            var noFbOptions = new IdempotencyOptions
            {
                DefaultRetentionDuration = TimeSpan.FromMinutes(4),
                StoreResilience = new StoreResilienceOptions { EnableFallbackCache = false }
            };
            var noFbEngine = new IdempotencyEngine(store, new DefaultIdempotencyPolicy(noFbOptions), SystemTextJsonIdempotencySerializer.Create(noFbOptions), new AsyncLocalIdempotencyContextAccessor(), NullLogger<IdempotencyEngine>.Instance, clockFallback, noFbOptions, clock);
            await noFbEngine.ExecuteAsync(tenant, "plain", new IdempotencyKey("eng-nofb"), "fp", _ => Task.FromResult(EricksonLopez.Result.Result<int>.Success(9)));
            clockFallback.TryGet($"{tenant:D}:plain:eng-nofb", out _).Should().BeFalse();

            // Exact equality FallbackCacheRetention == DefaultRetentionDuration
            var eqFbOptions = new IdempotencyOptions
            {
                DefaultRetentionDuration = TimeSpan.FromMinutes(4),
                StoreResilience = new StoreResilienceOptions { EnableFallbackCache = true, FallbackCacheRetention = TimeSpan.FromMinutes(4) }
            };
            var eqFbEngine = new IdempotencyEngine(store, new DefaultIdempotencyPolicy(eqFbOptions), SystemTextJsonIdempotencySerializer.Create(eqFbOptions), new AsyncLocalIdempotencyContextAccessor(), NullLogger<IdempotencyEngine>.Instance, clockFallback, eqFbOptions, clock);
            await eqFbEngine.ExecuteAsync(tenant, "eq-fb", new IdempotencyKey("eng-eq"), "fp", _ => Task.FromResult(EricksonLopez.Result.Result<int>.Success(10)));
            clockFallback.TryGet($"{tenant:D}:eq-fb:eng-eq", out var eqFbEntry).Should().BeTrue();
            eqFbEntry!.RetentionExpiresAtUtc.Should().Be(clock.GetUtcNow().Add(TimeSpan.FromMinutes(4)));
        }

        [Fact]
        public async Task IdempotencyEngine_CustomSerializerResultMonadPayloads_DistinguishesFailuresFromSuccessAndMalformed()
        {
            var options = new IdempotencyOptions { CacheOnlySuccessResponses = true };
            var policy = new DefaultIdempotencyPolicy(options);

            (string Name, byte[] Json, bool ExpectFailureCached)[] cases =
            [
                ("empty", Array.Empty<byte>(), false),
                ("array", Encoding.UTF8.GetBytes("[1,2]"), false),
                ("malformed", Encoding.UTF8.GetBytes("{\"a\":"), false),
                ("nested_skip_then_isFailure", Encoding.UTF8.GetBytes("{\"nested\":{\"x\":1},\"isFailure\":true}"), true),
                ("pascal_IsFailure", Encoding.UTF8.GetBytes("{\"IsFailure\":true}"), true),
                ("pascal_IsSuccess_false", Encoding.UTF8.GetBytes("{\"IsSuccess\":false}"), true),
                ("isUninitialized_true", Encoding.UTF8.GetBytes("{\"isUninitialized\":true}"), true),
                ("nested_no_failure", Encoding.UTF8.GetBytes("{\"nested\":{\"x\":1}}"), false),
                ("eof_after_start", Encoding.UTF8.GetBytes("{"), false),
                ("success_only", Encoding.UTF8.GetBytes("{\"isSuccess\":true,\"isFailure\":false}"), false)
            ];

            foreach (var c in cases)
            {
                var store = new InMemoryIdempotencyStore();
                var engine = new IdempotencyEngine(
                    store,
                    policy,
                    new FixedBytesResultSerializer(c.Json),
                    new AsyncLocalIdempotencyContextAccessor(),
                    NullLogger<IdempotencyEngine>.Instance,
                    fallbackCache: null,
                    options: options);

                var calls = 0;
                var key = new IdempotencyKey($"k-{c.Name}");
                var tenant = Guid.NewGuid();
                await engine.ExecuteAsync(tenant, "monad", key, "fp", _ => { calls++; return Task.FromResult(EricksonLopez.Result.Result<int>.Success(1)); });
                await engine.ExecuteAsync(tenant, "monad", key, "fp", _ => { calls++; return Task.FromResult(EricksonLopez.Result.Result<int>.Success(1)); });

                var expectedCalls = c.ExpectFailureCached ? 2 : 1;
                calls.Should().Be(expectedCalls, $"payload '{c.Name}' expected ExpectFailureCached={c.ExpectFailureCached}");
            }
            // Class inside namespace EricksonLopez.Result must NOT be treated as Result value-type monad (kills L618)
            var clsStore = new InMemoryIdempotencyStore();
            var clsEngine = new IdempotencyEngine(clsStore, policy, new FixedBytesResultSerializer(Encoding.UTF8.GetBytes("{\"isFailure\":true}")), new AsyncLocalIdempotencyContextAccessor(), NullLogger<IdempotencyEngine>.Instance, fallbackCache: null, options: options);
            var clsCalls = 0;
            var clsKey = new IdempotencyKey("k-class-monad");
            var clsTenant = Guid.NewGuid();
            await clsEngine.ExecuteAsync(clsTenant, "monad", clsKey, "fp", _ => { clsCalls++; return Task.FromResult(new FakeResultClass()); });
            await clsEngine.ExecuteAsync(clsTenant, "monad", clsKey, "fp", _ => { clsCalls++; return Task.FromResult(new FakeResultClass()); });
            clsCalls.Should().Be(1);
        }

        [Fact]
        public async Task IdempotencyEngine_PipelineValidationDiagnosticsFallbackAndTxPrecedence_EnforceAllContractPaths()
        {
            var store = new InMemoryIdempotencyStore();
            var accessor = new AsyncLocalIdempotencyContextAccessor();
            var fallback = new MemoryFallbackCache();
            var options = new IdempotencyOptions
            {
                EnableSensitiveDataLogging = true,
                CacheOnlySuccessResponses = true,
                DefaultLeaseDuration = TimeSpan.FromSeconds(10),
                DefaultRetentionDuration = TimeSpan.FromSeconds(20),
                StoreResilience = new StoreResilienceOptions
                {
                    Mode = StoreFailureMode.FallbackCache,
                    EnableFallbackCache = true
                }
            };
            var policy = new DefaultIdempotencyPolicy(options);
            var logger = new SpyEngineLogger();
            var engine = new IdempotencyEngine(store, policy, SystemTextJsonIdempotencySerializer.Create(options), accessor, logger, fallback, options);

            // Capture Activities & Metrics
            var capturedActivities = new List<Activity>();
            using var actListener = new ActivityListener
            {
                ShouldListenTo = src => src.Name == IdempotencyDiagnostics.ServiceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a => { lock (capturedActivities) { capturedActivities.Add(a); } }
            };
            ActivitySource.AddActivityListener(actListener);

            var metricCounts = new Dictionary<string, long>(StringComparer.Ordinal);
            var storageOps = new List<string>();
            using var meterListener = new MeterListener();
            meterListener.InstrumentPublished = (inst, ml) => { if (inst.Meter.Name == IdempotencyDiagnostics.ServiceName) ml.EnableMeasurementEvents(inst); };
            meterListener.SetMeasurementEventCallback<long>((inst, val, _, _) => { lock (metricCounts) { metricCounts[inst.Name] = metricCounts.GetValueOrDefault(inst.Name) + val; } });
            meterListener.SetMeasurementEventCallback<double>((inst, _, tags, _) =>
            {
                if (inst.Name == "idempotency.storage_latency")
                {
                    foreach (var t in tags) if (t.Key == "storage.operation") { lock (storageOps) { storageOps.Add(t.Value?.ToString() ?? ""); } }
                }
            });
            meterListener.Start();

            var tid = Guid.NewGuid();
            var k1 = new IdempotencyKey("eng-p1");

            // 1. Guards: null delegate, whitespace scope, invalid durations, unkeyed null response, nested previousContext restoration (non-AsyncLocal)
            await ((Func<Task>)(() => engine.ExecutePipelineAsync(tid, "s", k1, "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), null!)))
                .Should().ThrowAsync<ArgumentNullException>();
            await ((Func<Task>)(() => engine.ExecutePipelineAsync(tid, " ", k1, "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), _ => Task.FromResult(new ExecutionResponse { StatusCode = 200 }))))
                .Should().ThrowAsync<ArgumentException>();

            // Positive policy resolves TimeSpan.Zero inputs & tags activity status = "processing" during execution (kills L136, L137, L150)
            var zeroDurationResolved = await engine.ExecutePipelineAsync(tid, "zero-dur-ok", new IdempotencyKey("zd-1"), "fp", TimeSpan.Zero, TimeSpan.Zero, _ =>
            {
                Activity.Current?.GetTagItem("idempotency.status").Should().Be("processing");
                return Task.FromResult(new ExecutionResponse { StatusCode = 200 });
            });
            zeroDurationResolved.Outcome.Should().Be(IdempotencyPipelineOutcome.Executed);

            var zeroLeasePolicy = new FixedDurationPolicy(TimeSpan.Zero, TimeSpan.FromSeconds(10));
            var badLeaseEngine = new IdempotencyEngine(store, zeroLeasePolicy, SystemTextJsonIdempotencySerializer.Create(options), accessor, logger, fallback, options);
            await ((Func<Task>)(() => badLeaseEngine.ExecutePipelineAsync(tid, "s", k1, "fp", TimeSpan.Zero, TimeSpan.FromSeconds(10), _ => Task.FromResult(new ExecutionResponse { StatusCode = 200 }))))
                .Should().ThrowAsync<ArgumentOutOfRangeException>()
                .WithMessage("Resolved leaseDuration must be greater than TimeSpan.Zero.*");

            var zeroRetPolicy = new FixedDurationPolicy(TimeSpan.FromSeconds(10), TimeSpan.Zero);
            var badRetEngine = new IdempotencyEngine(store, zeroRetPolicy, SystemTextJsonIdempotencySerializer.Create(options), accessor, logger, fallback, options);
            await ((Func<Task>)(() => badRetEngine.ExecutePipelineAsync(tid, "s", k1, "fp", TimeSpan.FromSeconds(5), TimeSpan.Zero, _ => Task.FromResult(new ExecutionResponse { StatusCode = 200 }))))
                .Should().ThrowAsync<ArgumentOutOfRangeException>()
                .WithMessage("Resolved retentionDuration must be greater than TimeSpan.Zero.*");
            await ((Func<Task>)(() => badRetEngine.ExecutePipelineAsync(tid, "s", k1, "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(-1), _ => Task.FromResult(new ExecutionResponse { StatusCode = 200 }))))
                .Should().ThrowAsync<ArgumentOutOfRangeException>()
                .WithMessage("Resolved retentionDuration must be greater than TimeSpan.Zero.*");

            await ((Func<Task>)(() => engine.ExecutePipelineAsync(tid, "s", k1, "fp", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5), _ => Task.FromResult(new ExecutionResponse { StatusCode = 200 }))))
                .Should().ThrowAsync<ArgumentOutOfRangeException>()
                .WithMessage("Resolved retentionDuration must be greater than or equal to leaseDuration.*");

            // Exact equality retention == lease succeeds + unkeyed null throws + nested previousContext restored without AsyncLocal help (kills L129, L130, L476, L477)
            await ((Func<Task>)(() => engine.ExecutePipelineAsync(tid, "s", default, "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), _ => Task.FromResult<ExecutionResponse>(null!))))
                .Should().ThrowAsync<ArgumentNullException>();

            var plainAccessor = new PlainContextAccessor();
            var plainEngine = new IdempotencyEngine(store, policy, SystemTextJsonIdempotencySerializer.Create(options), plainAccessor, logger, fallback, options);
            var outerRes = await plainEngine.ExecutePipelineAsync(tid, "nested", new IdempotencyKey("outer-k"), "fp-o", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), async outerCtx =>
            {
                await plainEngine.ExecutePipelineAsync(tid, "nested", default, "fp-inner", TimeSpan.Zero, TimeSpan.Zero, _ => Task.FromResult(new ExecutionResponse { StatusCode = 200 }));
                plainAccessor.IdempotencyContext.Should().BeSameAs(outerCtx, "unkeyed inner call must restore previous outer context");
                await plainEngine.ExecutePipelineAsync(tid, "nested", new IdempotencyKey("inner-k"), "fp-inner-k", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), _ => Task.FromResult(new ExecutionResponse { StatusCode = 200 }));
                plainAccessor.IdempotencyContext.Should().BeSameAs(outerCtx, "keyed inner call must restore previous outer context");
                return new ExecutionResponse { StatusCode = 200 };
            });
            outerRes.Outcome.Should().Be(IdempotencyPipelineOutcome.Executed);
            plainAccessor.IdempotencyContext.Should().BeNull();

            // EnableSensitiveDataLogging true vs false telemetry key tag assertions (kills L142)
            capturedActivities.Should().Contain(a => Equals(a.GetTagItem("idempotency.key"), "zd-1"));
            var maskedOpts = new IdempotencyOptions { EnableSensitiveDataLogging = false };
            var maskedEngine = new IdempotencyEngine(store, new DefaultIdempotencyPolicy(maskedOpts), SystemTextJsonIdempotencySerializer.Create(maskedOpts), accessor, logger, null, maskedOpts);
            await maskedEngine.ExecutePipelineAsync(tid, "masked-s", new IdempotencyKey("secret-key-99"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), _ => Task.FromResult(new ExecutionResponse { StatusCode = 200 }));
            capturedActivities.Should().Contain(a => Equals(a.GetTagItem("idempotency.key"), "se****99"));

            // 2. Fallback cache hit (replay + mismatch) + FailOpenWithAudit null response + cancelled OCE rethrow + exact metric deltas
            var outageEngine = new IdempotencyEngine(new ThrowingPipelineStore(new TimeoutException("down")), policy, SystemTextJsonIdempotencySerializer.Create(options), accessor, logger, fallback, options);
            IdempotencyEngine.BuildCompositeCacheKey(tid, "a:b%c", "k1").Should().Be($"{tid:D}:a%3Ab%25c:k1");
            var fbKeyHit = IdempotencyEngine.BuildCompositeCacheKey(tid, "fb-s", "fb-k1");
            fallback.Set(fbKeyHit, new FallbackCacheEntry("fp-match", 202, new Dictionary<string, string[]> { ["X-F"] = ["1"] }, new byte[] { 5, 6 }, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5)), TimeSpan.FromMinutes(5));

            long dupBefore, repBefore, misBefore;
            lock (metricCounts) { dupBefore = metricCounts.GetValueOrDefault("idempotency.duplicates"); repBefore = metricCounts.GetValueOrDefault("idempotency.replayed"); }
            var fbHit = await outageEngine.ExecutePipelineAsync(tid, "fb-s", new IdempotencyKey("fb-k1"), "fp-match", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), _ => Task.FromResult(new ExecutionResponse { StatusCode = 200 }));
            fbHit.Outcome.Should().Be(IdempotencyPipelineOutcome.Replayed);
            fbHit.StatusCode.Should().Be(202);
            capturedActivities.Should().Contain(a => Equals(a.GetTagItem("idempotency.status"), "replayed") && Equals(a.GetTagItem("idempotency.replayed"), true) && Equals(a.GetTagItem("http.status_code"), 202) && a.Status == ActivityStatusCode.Ok);
            lock (metricCounts)
            {
                (metricCounts.GetValueOrDefault("idempotency.duplicates") - dupBefore).Should().BeGreaterThanOrEqualTo(1);
                (metricCounts.GetValueOrDefault("idempotency.replayed") - repBefore).Should().BeGreaterThanOrEqualTo(1);
            }

            lock (metricCounts) { misBefore = metricCounts.GetValueOrDefault("idempotency.fingerprint_mismatch"); }
            var fbMis = await outageEngine.ExecutePipelineAsync(tid, "fb-s", new IdempotencyKey("fb-k1"), "fp-WRONG", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), _ => Task.FromResult(new ExecutionResponse { StatusCode = 200 }));
            fbMis.Outcome.Should().Be(IdempotencyPipelineOutcome.FingerprintMismatch);
            capturedActivities.Should().Contain(a => Equals(a.GetTagItem("idempotency.status"), "fingerprint_mismatch") && a.Status == ActivityStatusCode.Error && a.StatusDescription == "Fingerprint mismatch");
            lock (metricCounts) { (metricCounts.GetValueOrDefault("idempotency.fingerprint_mismatch") - misBefore).Should().BeGreaterThanOrEqualTo(1); }

            // FailOpenWithAudit executes degraded & rejects null response + exact executions delta (kills L204)
            var failOpenOpts = new IdempotencyOptions { EnableSensitiveDataLogging = true, StoreResilience = new StoreResilienceOptions { Mode = StoreFailureMode.FailOpenWithAudit, EnableFallbackCache = false } };
            var failOpenEngine = new IdempotencyEngine(new ThrowingPipelineStore(new TimeoutException("down")), new DefaultIdempotencyPolicy(failOpenOpts), SystemTextJsonIdempotencySerializer.Create(failOpenOpts), accessor, logger, fallback, failOpenOpts);
            long execBefore;
            lock (metricCounts) { execBefore = metricCounts.GetValueOrDefault("idempotency.executions"); }
            var degradedOk = await failOpenEngine.ExecutePipelineAsync(tid, "fo-s", new IdempotencyKey("fo-k1"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), _ => Task.FromResult(new ExecutionResponse { StatusCode = 201 }));
            degradedOk.StatusCode.Should().Be(201);
            capturedActivities.Should().Contain(a => Equals(a.GetTagItem("idempotency.status"), "degraded_fail_open") && Equals(a.GetTagItem("http.status_code"), 201));
            lock (metricCounts) { (metricCounts.GetValueOrDefault("idempotency.executions") - execBefore).Should().BeGreaterThanOrEqualTo(1); }

            await ((Func<Task>)(() => failOpenEngine.ExecutePipelineAsync(tid, "fo-s", new IdempotencyKey("fo-k2"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), _ => Task.FromResult<ExecutionResponse>(null!))))
                .Should().ThrowAsync<ArgumentNullException>();

            // When EnableFallbackCache = false, existing cached entry in fallback MUST be ignored even if fallback != null (kills L158)
            var disabledFbCheck = await failOpenEngine.ExecutePipelineAsync(tid, "fb-s", new IdempotencyKey("fb-k1"), "fp-match", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), _ => Task.FromResult(new ExecutionResponse { StatusCode = 201 }));
            disabledFbCheck.Outcome.Should().Be(IdempotencyPipelineOutcome.Executed);
            disabledFbCheck.StatusCode.Should().Be(201);

            // Truncated JSON for Result struct must return false (cached as 200 -> 1 call, NOT 422 -> 2 calls; kills L648)
            var truncStore = new InMemoryIdempotencyStore();
            var truncEngine = new IdempotencyEngine(truncStore, policy, new FixedBytesResultSerializer(Encoding.UTF8.GetBytes("{\"isFailure\":")), accessor, logger, null, options);
            var truncCalls = 0;
            await truncEngine.ExecuteAsync(tid, "trunc-s", new IdempotencyKey("tk-1"), "fp", _ => { truncCalls++; return Task.FromResult(EricksonLopez.Result.Result.Success()); });
            await truncEngine.ExecuteAsync(tid, "trunc-s", new IdempotencyKey("tk-1"), "fp", _ => { truncCalls++; return Task.FromResult(EricksonLopez.Result.Result.Success()); });
            truncCalls.Should().Be(1);

            // Cancelled OperationCanceledException must NOT enter store outage handler
            using var canceledCts = new CancellationTokenSource();
            canceledCts.Cancel();
            var oceEngine = new IdempotencyEngine(new ThrowingPipelineStore(new OperationCanceledException(canceledCts.Token)), new DefaultIdempotencyPolicy(failOpenOpts), SystemTextJsonIdempotencySerializer.Create(failOpenOpts), accessor, logger, fallback, failOpenOpts);
            await ((Func<Task>)(() => oceEngine.ExecutePipelineAsync(tid, "oce-s", new IdempotencyKey("oce-k"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), _ => Task.FromResult(new ExecutionResponse { StatusCode = 200 }), canceledCts.Token)))
                .Should().ThrowAsync<OperationCanceledException>();

            // 3. CompletedReplay with null CachedResponse logs warning
            var nullReplayStore = new StaticClaimStore(new IdempotencyClaimResult(ClaimResultStatus.CompletedReplay, null, null, null, null));
            var nullReplayEngine = new IdempotencyEngine(nullReplayStore, policy, SystemTextJsonIdempotencySerializer.Create(options), accessor, logger, null, options);
            logger.LogCount = 0;
            var nullRepRes = await nullReplayEngine.ExecutePipelineAsync(tid, "nr-s", new IdempotencyKey("nr-k"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), _ => Task.FromResult(new ExecutionResponse { StatusCode = 200 }));
            nullRepRes.Outcome.Should().Be(IdempotencyPipelineOutcome.Replayed);
            logger.LogCount.Should().BeGreaterThan(0);

            // 4. ExecuteAsync post-execution serialization failure skips MarkFailedAsync (L284 / L534-535)
            var trackFailStore = new TrackingFailStore();
            var badSerEngine = new IdempotencyEngine(trackFailStore, policy, new ThrowingSerializer(new InvalidOperationException("ser boom")), accessor, logger, null, options);
            var serEx = await ((Func<Task>)(() => badSerEngine.ExecuteAsync(tid, "ser-s", new IdempotencyKey("ser-k"), "fp", _ => Task.FromResult(42))))
                .Should().ThrowAsync<InvalidOperationException>();
            serEx.Which.Data["Idempotency.PostExecutionSerializationFailure"].Should().Be(true);
            trackFailStore.MarkFailedCalls.Should().Be(0);

            // 5. Transactional failure & completion precedence + RollbackAsync on non-tx store & closed connection (L321-335, L372-412)
            var failMarkExEngine = new IdempotencyEngine(new ThrowingMarkFailStore(), policy, SystemTextJsonIdempotencySerializer.Create(options), accessor, logger, null, options);
            logger.LogCount = 0;
            long failedBefore;
            lock (metricCounts) { failedBefore = metricCounts.GetValueOrDefault("idempotency.failed"); }
            var uncached = await failMarkExEngine.ExecutePipelineAsync(tid, "uf-s", new IdempotencyKey("uf-k"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), _ => Task.FromResult(new ExecutionResponse { StatusCode = 500 }));
            uncached.Outcome.Should().Be(IdempotencyPipelineOutcome.UncachedFailure);
            logger.LogCount.Should().BeGreaterThan(0);
            capturedActivities.Should().Contain(a => Equals(a.GetTagItem("idempotency.status"), "uncached_failure"));
            lock (metricCounts) { (metricCounts.GetValueOrDefault("idempotency.failed") - failedBefore).Should().BeGreaterThanOrEqualTo(1); }

            // Non-transactional store + TransactionContext rollback on both failure (500 -> rolls back + logs + UncachedFailure) and completion (200 -> throws exact message)
            var nonTxCtx1 = new SpyTransactionContext(new CapturingDbConnection(), new FakeTx());
            logger.LogCount = 0;
            logger.Messages.Clear();
            var nonTxFailRes = await engine.ExecutePipelineAsync(tid, "tx-nontx-fail", new IdempotencyKey("txf-1"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), _ => Task.FromResult(new ExecutionResponse { StatusCode = 500, TransactionContext = nonTxCtx1 }));
            nonTxFailRes.Outcome.Should().Be(IdempotencyPipelineOutcome.UncachedFailure);
            nonTxCtx1.RollbackCount.Should().Be(1);
            logger.LogCount.Should().BeGreaterThan(0);
            logger.Messages.Should().Contain(m => m.Contains("Transactional idempotency failure update requires", StringComparison.Ordinal));

            // Tx-only (failConn == null && failTxContext == null && failTx != null) on 500 also enters transactional validation & logs failure (kills L326, L335)
            logger.Messages.Clear();
            await engine.ExecutePipelineAsync(tid, "tx-txonly-fail", new IdempotencyKey("txf-txonly"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), _ => Task.FromResult(new ExecutionResponse { StatusCode = 500, Transaction = new FakeTx() }));
            logger.Messages.Should().Contain(m => m.Contains("Transactional idempotency failure update requires", StringComparison.Ordinal));

            var nonTxCtx2 = new SpyTransactionContext(new CapturingDbConnection(), new FakeTx());
            await ((Func<Task>)(() => engine.ExecutePipelineAsync(tid, "tx-nontx-comp", new IdempotencyKey("txc-1"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), _ => Task.FromResult(new ExecutionResponse { StatusCode = 200, TransactionContext = nonTxCtx2 }))))
                .Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*does not implement ITransactionalIdempotencyStore*");
            nonTxCtx2.RollbackCount.Should().Be(1);

            // ITransactionalIdempotencyStore: closed conn triggers rollback, open conn routes ALL 3 Precedence tiers (response vs txContext vs accessor), HandledTransactionally commits + populates fallback
            var txStore = new SpyTransactionalStore();
            var txEngine = new IdempotencyEngine(txStore, policy, SystemTextJsonIdempotencySerializer.Create(options), accessor, logger, fallback, options);

            var closedConn = new ClosedDbConnection();
            var closedTxCtx = new SpyTransactionContext(closedConn, new FakeTx());
            logger.LogCount = 0;
            var closedFailRes = await txEngine.ExecutePipelineAsync(tid, "tx-closed-fail", new IdempotencyKey("txcf-1"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), ctx => { accessor.IdempotencyContext = ctx.WithTransaction(closedTxCtx); return Task.FromResult(new ExecutionResponse { StatusCode = 500 }); });
            closedFailRes.Outcome.Should().Be(IdempotencyPipelineOutcome.UncachedFailure);
            closedTxCtx.RollbackCount.Should().Be(1);
            logger.LogCount.Should().BeGreaterThan(0);

            var closedTxCtx2 = new SpyTransactionContext(closedConn, new FakeTx());
            await ((Func<Task>)(() => txEngine.ExecutePipelineAsync(tid, "tx-closed-comp", new IdempotencyKey("txcc-1"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), _ => Task.FromResult(new ExecutionResponse { StatusCode = 200, TransactionContext = closedTxCtx2 }))))
                .Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*shared database connection supplied*");
            closedTxCtx2.RollbackCount.Should().Be(1);

            // Full 3-tier Tx precedence for BOTH 500 failure and 200 completion:
            // Tier 1: response.Connection/Transaction overrides accessor & response.TransactionContext
            var openConnA = new CapturingDbConnection();
            var openConnB = new CapturingDbConnection();
            var openConnC = new CapturingDbConnection();
            var txA = new FakeTx();
            var txB = new FakeTx();
            var txC = new FakeTx();
            var accTxCtx = new SpyTransactionContext(openConnA, txA);
            var respTxCtx = new SpyTransactionContext(openConnC, txC);

            await txEngine.ExecutePipelineAsync(tid, "tx-prec-fail-1", new IdempotencyKey("txpf-1"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), ctx =>
            {
                accessor.IdempotencyContext = ctx.WithTransaction(accTxCtx);
                return Task.FromResult(new ExecutionResponse { StatusCode = 500, TransactionContext = respTxCtx, Connection = openConnB, Transaction = txB });
            });
            txStore.LastConn.Should().BeSameAs(openConnB);
            txStore.LastTx.Should().BeSameAs(txB);

            // Tier 2 (500): response.TransactionContext overrides accessor.TransactionContext when response.Connection/Transaction are null
            await txEngine.ExecutePipelineAsync(tid, "tx-prec-fail-2", new IdempotencyKey("txpf-2"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), ctx =>
            {
                accessor.IdempotencyContext = ctx.WithTransaction(accTxCtx);
                return Task.FromResult(new ExecutionResponse { StatusCode = 500, TransactionContext = respTxCtx });
            });
            txStore.LastConn.Should().BeSameAs(openConnC);
            txStore.LastTx.Should().BeSameAs(txC);

            // Tier 3 (500): accessor.Connection/Transaction used when response & TransactionContext are null
            await txEngine.ExecutePipelineAsync(tid, "tx-prec-fail-3", new IdempotencyKey("txpf-3"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), ctx =>
            {
                accessor.IdempotencyContext = ctx.WithTransaction(openConnA, txA);
                return Task.FromResult(new ExecutionResponse { StatusCode = 500 });
            });
            txStore.LastConn.Should().BeSameAs(openConnA);
            txStore.LastTx.Should().BeSameAs(txA);

            // Same 3 tiers for 200 completion:
            await txEngine.ExecutePipelineAsync(tid, "tx-prec-comp-1", new IdempotencyKey("txpc-1"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), ctx =>
            {
                accessor.IdempotencyContext = ctx.WithTransaction(accTxCtx);
                return Task.FromResult(new ExecutionResponse { StatusCode = 200, TransactionContext = respTxCtx, Connection = openConnB, Transaction = txB });
            });
            txStore.LastConn.Should().BeSameAs(openConnB);
            txStore.LastTx.Should().BeSameAs(txB);

            await txEngine.ExecutePipelineAsync(tid, "tx-prec-comp-2", new IdempotencyKey("txpc-2"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), ctx =>
            {
                accessor.IdempotencyContext = ctx.WithTransaction(accTxCtx);
                return Task.FromResult(new ExecutionResponse { StatusCode = 200, TransactionContext = respTxCtx });
            });
            txStore.LastConn.Should().BeSameAs(openConnC);
            txStore.LastTx.Should().BeSameAs(txC);

            await txEngine.ExecutePipelineAsync(tid, "tx-prec-comp-3", new IdempotencyKey("txpc-3"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), ctx =>
            {
                accessor.IdempotencyContext = ctx.WithTransaction(openConnA, txA);
                return Task.FromResult(new ExecutionResponse { StatusCode = 200 });
            });
            txStore.LastConn.Should().BeSameAs(openConnA);
            txStore.LastTx.Should().BeSameAs(txA);

            // Tier 2b (200): accessor.TransactionContext used when response.TransactionContext == null (kills L372)
            await txEngine.ExecutePipelineAsync(tid, "tx-prec-comp-4", new IdempotencyKey("txpc-4"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), ctx =>
            {
                accessor.IdempotencyContext = ctx.WithTransaction(accTxCtx);
                return Task.FromResult(new ExecutionResponse { StatusCode = 200 });
            });
            txStore.LastConn.Should().BeSameAs(accTxCtx.Connection);
            txStore.LastTx.Should().BeSameAs(accTxCtx.Transaction);

            // HandledTransactionally commits + populates fallback + exact completed counter & activity on isolated scope (kills L385, L386, L387)
            var commitTxCtx = new SpyTransactionContext(openConnA, txA);
            long compBefore;
            lock (metricCounts) { compBefore = metricCounts.GetValueOrDefault("idempotency.completed"); }
            await txEngine.ExecutePipelineAsync(tid, "tx-handled-only", new IdempotencyKey("txh-1"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), _ => Task.FromResult(new ExecutionResponse
            {
                StatusCode = 200,
                TransactionContext = commitTxCtx,
                HandledTransactionally = true
            }));
            commitTxCtx.CommitCount.Should().Be(1);
            fallback.TryGet(IdempotencyEngine.BuildCompositeCacheKey(tid, "tx-handled-only", "txh-1"), out _).Should().BeTrue();
            var txHandledScope = ScopeHasher.Normalize("tx-handled-only");
            capturedActivities.Should().Contain(a => Equals(a.GetTagItem("idempotency.scope"), txHandledScope) && Equals(a.GetTagItem("idempotency.status"), "completed") && a.Status == ActivityStatusCode.Ok);
            lock (metricCounts) { (metricCounts.GetValueOrDefault("idempotency.completed") - compBefore).Should().BeGreaterThanOrEqualTo(1); }

            // FallbackCacheRetention < retentionDuration caps entry TTL (kills L607)
            var fbClock = new TestTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
            var fbShortOpts = new IdempotencyOptions
            {
                StoreResilience = new StoreResilienceOptions
                {
                    EnableFallbackCache = true,
                    FallbackCacheRetention = TimeSpan.FromSeconds(5)
                }
            };
            var fbShortCache = new MemoryFallbackCache(fbClock, maxCapacity: 10);
            var fbShortEngine = new IdempotencyEngine(new InMemoryIdempotencyStore(), new DefaultIdempotencyPolicy(fbShortOpts), SystemTextJsonIdempotencySerializer.Create(fbShortOpts), accessor, logger, fbShortCache, fbShortOpts, fbClock);
            await fbShortEngine.ExecutePipelineAsync(tid, "fb-ttl", new IdempotencyKey("ft-1"), "fp", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), _ => Task.FromResult(new ExecutionResponse { StatusCode = 200 }));
            fbShortCache.TryGet(IdempotencyEngine.BuildCompositeCacheKey(tid, "fb-ttl", "ft-1"), out var shortEntry).Should().BeTrue();
            shortEntry!.RetentionExpiresAtUtc.Should().Be(fbClock.GetUtcNow().AddSeconds(5));

            metricCounts.GetValueOrDefault("idempotency.store_outage").Should().BeGreaterThan(0);
            metricCounts.GetValueOrDefault("idempotency.duplicates").Should().BeGreaterThan(0);
            metricCounts.GetValueOrDefault("idempotency.replayed").Should().BeGreaterThan(0);
            storageOps.Should().Contain(["try_acquire", "mark_failed"]);
        }

        [Fact]
        public void IdempotencyOptionsValidator_AllInvalidFields_ReportsExpectedValidationFailures()
        {
            var validator = new IdempotencyOptionsValidator();
            validator.Validate(null, null!).Failed.Should().BeTrue();

            var opts = new IdempotencyOptions();
            opts.ResponseHeadersAllowlist.Add(":authority");
            opts.ResponseHeadersAllowlist.Add("Authorization");
            opts.StoreResilience.Mode = (StoreFailureMode)250;
            opts.StoreResilience.StoreUnavailableRetryAfterSeconds = 0;
            opts.StoreResilience.DefaultInFlightRetryAfterSeconds = 0;
            opts.StoreResilience.MaxFallbackCacheEntries = 0;
            opts.StoreResilience.FallbackCacheRetention = TimeSpan.Zero;

            var res1 = validator.Validate(null, opts);
            res1.Failed.Should().BeTrue();
            res1.Failures.Should().HaveCount(7);
            res1.Failures.Should().Contain(f => f.Contains("pseudo-header ':authority'", StringComparison.Ordinal));
            res1.Failures.Should().Contain(f => f.Contains("StoreFailureMode") || f.Contains("Mode"));
            res1.Failures.Should().Contain(f => f.Contains("StoreUnavailableRetryAfterSeconds"));
            res1.Failures.Should().Contain(f => f.Contains("DefaultInFlightRetryAfterSeconds"));
            res1.Failures.Should().Contain(f => f.Contains("MaxFallbackCacheEntries"));
            res1.Failures.Should().Contain(f => f.Contains("FallbackCacheRetention"));

            var emptyListValid = new IdempotencyOptions();
            emptyListValid.ResponseHeadersAllowlist.Clear();
            validator.Validate(null, emptyListValid).Succeeded.Should().BeTrue();

            var nullAllowItem = new IdempotencyOptions();
            nullAllowItem.ResponseHeadersAllowlist.Add(null!);
            validator.Validate(null, nullAllowItem).Failures.Should().Contain(f => f.Contains("ResponseHeadersAllowlist", StringComparison.Ordinal));

            opts.ResponseHeadersAllowlist.Clear();
            opts.ResponseHeadersAllowlist.Add("X-Valid-Header_1!#$%&'*+-.^`|~");
            opts.HeaderName = "Bad Header\t";
            opts.StoreResilience = null!;
            var res2 = validator.Validate(null, opts);
            res2.Failed.Should().BeTrue();
            res2.Failures.Should().Contain(f => f.Contains("RFC 9110"));
            res2.Failures.Should().Contain(f => f.Contains("StoreResilience configuration cannot be null"));

            var valid = new IdempotencyOptions { HeaderName = "X-Idem-Valid_123" };
            validator.Validate(null, valid).Succeeded.Should().BeTrue();

            // RFC 9110 exact boundary characters and special token chars tested individually
            foreach (var ch in "09AZaz!#$%&'*+-.^_`|~")
            {
                var tokenOpts = new IdempotencyOptions { HeaderName = $"X{ch}" };
                validator.Validate(null, tokenOpts).Succeeded.Should().BeTrue($"character '{ch}' is valid RFC 9110 tchar");
            }

            foreach (var bad in new[] { "/", ":", "@", "[", "{", "~ " })
            {
                var badOpts = new IdempotencyOptions { HeaderName = $"X{bad}" };
                validator.Validate(null, badOpts).Failed.Should().BeTrue($"character '{bad}' is not valid RFC 9110 tchar");
            }

            // Allowlist empty string checks
            var emptyAllowOpts = new IdempotencyOptions();
            emptyAllowOpts.ResponseHeadersAllowlist.Add(string.Empty);
            validator.Validate(null, emptyAllowOpts).Failures.Should().Contain(f => f.Contains("''", StringComparison.Ordinal));

            // Backing-field zero/negative boundaries for DefaultRetentionDuration, DefaultLeaseDuration, MaxResponseBodySizeBytes, CommandTimeout
            static void SetPrivateField(object target, string fieldName, object value)
            {
                var fi = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
                fi.Should().NotBeNull($"field {fieldName} must exist");
                fi!.SetValue(target, value);
            }

            var zeroRet = new IdempotencyOptions();
            SetPrivateField(zeroRet, "_defaultRetentionDuration", TimeSpan.Zero);
            validator.Validate(null, zeroRet).Failures.Should().Contain(f => f.Contains("DefaultRetentionDuration") && f.Contains("positive"));

            var leaseEqRet = new IdempotencyOptions();
            SetPrivateField(leaseEqRet, "_defaultLeaseDuration", leaseEqRet.DefaultRetentionDuration);
            validator.Validate(null, leaseEqRet).Succeeded.Should().BeTrue("DefaultRetentionDuration == DefaultLeaseDuration is permitted (<)");

            var leaseGtRet = new IdempotencyOptions();
            SetPrivateField(leaseGtRet, "_defaultLeaseDuration", leaseGtRet.DefaultRetentionDuration.Add(TimeSpan.FromTicks(1)));
            validator.Validate(null, leaseGtRet).Failed.Should().BeTrue();

            var zeroMaxBody = new IdempotencyOptions();
            SetPrivateField(zeroMaxBody, "_maxResponseBodySizeBytes", 0);
            validator.Validate(null, zeroMaxBody).Failures.Should().Contain(f => f.Contains("MaxResponseBodySizeBytes"));

            var zeroCmd = new IdempotencyOptions();
            SetPrivateField(zeroCmd, "_commandTimeout", TimeSpan.Zero);
            validator.Validate(null, zeroCmd).Failures.Should().Contain(f => f.Contains("CommandTimeout"));

            var nullAllowListOpts = new IdempotencyOptions();
            SetPrivateField(nullAllowListOpts, "<ResponseHeadersAllowlist>k__BackingField", null!);
            validator.Validate(null, nullAllowListOpts).Succeeded.Should().BeTrue();
        }

        [Fact]
        public void MemoryFallbackCache_ExpirationCapacityEvictionAndLeases_EnforceAllBounds()
        {
            var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
            var defaultCapCache = new MemoryFallbackCache(Options.Create(new IdempotencyOptions()), clock);
            defaultCapCache.Should().NotBeNull();

            // MaxFallbackCacheEntries from IOptions<IdempotencyOptions> governs capacity (kills L40)
            var capOptCache = new MemoryFallbackCache(Options.Create(new IdempotencyOptions { StoreResilience = new StoreResilienceOptions { MaxFallbackCacheEntries = 2 } }), clock);
            capOptCache.Set("co-1", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(5)), TimeSpan.FromMinutes(5));
            clock.Advance(TimeSpan.FromSeconds(1));
            capOptCache.Set("co-2", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(5)), TimeSpan.FromMinutes(5));
            clock.Advance(TimeSpan.FromSeconds(1));
            capOptCache.Set("co-3", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(5)), TimeSpan.FromMinutes(5));
            capOptCache.TryGet("co-1", out _).Should().BeFalse("IOptions.MaxFallbackCacheEntries=2 must evict oldest entry");

            var zeroCapCache = new MemoryFallbackCache(clock, maxCapacity: 0);
            zeroCapCache.Set("z-1", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(1)), TimeSpan.FromMinutes(1));
            zeroCapCache.Set("z-2", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(1)), TimeSpan.FromMinutes(1));
            zeroCapCache.TryGet("z-1", out _).Should().BeTrue("maxCapacity: 0 must fall back to 10_000");

            // Lease default 30s fallback (when <= Zero) & explicit positive lease & completed entry expiration boundary
            var leaseClock = new TestTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
            var leaseCache = new MemoryFallbackCache(leaseClock, maxCapacity: 10);
            leaseCache.TryAcquire("lease-zero", "fp", TimeSpan.Zero, out var lzTok).Should().BeTrue();
            leaseClock.Advance(TimeSpan.FromSeconds(29));
            leaseCache.TryAcquire("lease-zero", "fp", TimeSpan.FromSeconds(5), out _).Should().BeFalse("default 30s lease still active at 29s");
            leaseClock.Advance(TimeSpan.FromSeconds(2));
            leaseCache.TryAcquire("lease-zero", "fp", TimeSpan.FromSeconds(5), out _).Should().BeTrue("default 30s lease expires after 30s");

            leaseCache.TryAcquire("lease-pos", "fp", TimeSpan.FromSeconds(5), out _).Should().BeTrue();
            leaseClock.Advance(TimeSpan.FromSeconds(4));
            leaseCache.TryAcquire("lease-pos", "fp", TimeSpan.FromSeconds(5), out _).Should().BeFalse();
            leaseClock.Advance(TimeSpan.FromSeconds(2));
            leaseCache.TryAcquire("lease-pos", "fp", TimeSpan.FromSeconds(5), out _).Should().BeTrue();

            var compNow = leaseClock.GetUtcNow();
            leaseCache.Set("comp-acq", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), compNow, compNow.AddMinutes(5)), TimeSpan.FromMinutes(5));
            leaseClock.Advance(TimeSpan.FromMinutes(5));
            leaseCache.TryAcquire("comp-acq", "fp", TimeSpan.FromSeconds(5), out _).Should().BeFalse("completed entry still valid at == now");
            leaseClock.Advance(TimeSpan.FromTicks(1));
            leaseCache.TryAcquire("comp-acq", "fp", TimeSpan.FromSeconds(5), out _).Should().BeTrue("completed entry expired at > retention");

            // entry.RetentionExpiresAtUtc > now (15m) vs retentionDuration (2m): entry expiry MUST win (kills L74 false? and <now!)
            var prefClock = new TestTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
            var prefCache = new MemoryFallbackCache(prefClock, maxCapacity: 10);
            var prefNow = prefClock.GetUtcNow();
            prefCache.Set("entry-wins", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), prefNow, prefNow.AddMinutes(15)), TimeSpan.FromMinutes(2));
            prefCache.TryGet("entry-wins", out var prefEntry).Should().BeTrue();
            prefEntry!.RetentionExpiresAtUtc.Should().Be(prefNow.AddMinutes(15));

            // retentionDuration == TimeSpan.Zero with expired entry expiry -> falls back to 24h (NOT 0!) (kills L76)
            prefCache.Set("zero-ret-24h", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), prefNow, prefNow), TimeSpan.Zero);
            prefCache.TryGet("zero-ret-24h", out var zero24Entry).Should().BeTrue();
            zero24Entry!.RetentionExpiresAtUtc.Should().Be(prefNow.AddHours(24));

            // Capacity eviction exact boundaries: RetentionExpiresAtUtc == now and LeaseExpiresAtUtc == now must NOT be pruned (< now!)
            // Seed 2 entries so EnforceCapacity enters the pruning loops when extra-trigger arrives (kills L173, L181)
            var boundClock = new TestTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
            var boundCache = new MemoryFallbackCache(boundClock, maxCapacity: 2);
            var bNow = boundClock.GetUtcNow();
            boundCache.Set("other-older", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), bNow.AddSeconds(-10), bNow.AddMinutes(5)), TimeSpan.FromMinutes(5));
            boundCache.Set("ret-at-now", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), bNow, bNow.AddSeconds(10)), TimeSpan.FromSeconds(10));
            boundClock.Advance(TimeSpan.FromSeconds(1));
            boundCache.TryAcquire("lease-at-now", "fp", TimeSpan.FromSeconds(9), out _).Should().BeTrue();
            boundClock.Advance(TimeSpan.FromSeconds(9)); // now == bNow + 10s == ret-at-now & lease-at-now exact boundary!
            boundCache.TryAcquire("lease-at-now", "fp", TimeSpan.FromSeconds(5), out _).Should().BeFalse("exact LeaseExpiresAtUtc == now still active");
            boundCache.Set("extra-trigger", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), boundClock.GetUtcNow(), boundClock.GetUtcNow().AddMinutes(1)), TimeSpan.FromMinutes(1));
            boundCache.TryAcquire("lease-at-now", "fp", TimeSpan.FromSeconds(5), out _).Should().BeFalse("lease expiring exactly at now must not be pruned by EnforceCapacity");
            boundCache.TryGet("ret-at-now", out var retAtNow).Should().BeTrue();
            retAtNow.Should().NotBeNull();

            // Capacity >= 10 verifies toEvictCount = maxCapacity / 10 >= 1 actually evicts oldest entry (kills L191 toEvictCount - 1)
            var tenClock = new TestTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
            var tenCache = new MemoryFallbackCache(tenClock, maxCapacity: 10);
            for (var i = 0; i < 10; i++)
            {
                tenClock.Advance(TimeSpan.FromSeconds(1));
                tenCache.Set($"t-{i}", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), tenClock.GetUtcNow(), tenClock.GetUtcNow().AddMinutes(5)), TimeSpan.FromMinutes(5));
            }
            tenClock.Advance(TimeSpan.FromSeconds(1));
            tenCache.Set("t-10", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), tenClock.GetUtcNow(), tenClock.GetUtcNow().AddMinutes(5)), TimeSpan.FromMinutes(5));
            tenCache.TryGet("t-0", out _).Should().BeFalse("toEvictCount (1) must evict oldest entry when maxCapacity=10");

            // Capacity eviction exact count (maxCapacity: 2 -> adding 3rd evicts 1, keeping 2) & expired lease pruning
            var evictClock = new TestTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
            var evictCache = new MemoryFallbackCache(evictClock, maxCapacity: 2);
            evictCache.TryAcquire("lease-active-1", "fp", TimeSpan.FromMinutes(5), out _).Should().BeTrue();
            evictClock.Advance(TimeSpan.FromSeconds(1));
            evictCache.TryAcquire("lease-exp-1", "fp", TimeSpan.FromSeconds(2), out _).Should().BeTrue();
            evictClock.Advance(TimeSpan.FromSeconds(3)); // lease-exp-1 expired, lease-active-1 still active
            evictCache.Set("live-after", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), evictClock.GetUtcNow(), evictClock.GetUtcNow().AddMinutes(5)), TimeSpan.FromMinutes(5));
            evictCache.TryAcquire("lease-active-1", "fp", TimeSpan.FromSeconds(5), out _).Should().BeFalse("active lease must not be evicted");
            evictCache.TryGet("live-after", out _).Should().BeTrue();
            var negCapCache = new MemoryFallbackCache(clock, maxCapacity: -5);
            negCapCache.Set("neg-1", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(1)), TimeSpan.FromMinutes(1));
            negCapCache.Set("neg-2", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(1)), TimeSpan.FromMinutes(1));
            negCapCache.TryGet("neg-1", out _).Should().BeTrue("negative maxCapacity must fall back to 10_000");

            // Argument guards
            ((Action)(() => _ = zeroCapCache.TryGet(" ", out _))).Should().Throw<ArgumentException>();
            ((Action)(() => zeroCapCache.Set(" ", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), clock.GetUtcNow(), default), TimeSpan.FromMinutes(1)))).Should().Throw<ArgumentException>();
            ((Action)(() => zeroCapCache.Set("k", null!, TimeSpan.FromMinutes(1)))).Should().Throw<ArgumentNullException>();
            ((Action)(() => _ = zeroCapCache.TryAcquire(" ", "fp", TimeSpan.FromSeconds(5), out _))).Should().Throw<ArgumentException>();

            // Exact expiration boundary: RetentionExpiresAtUtc >= now -> valid at == now, expired at +1 tick
            var eqCache = new MemoryFallbackCache(clock, maxCapacity: 10);
            var nowAt = clock.GetUtcNow();
            eqCache.Set("exact-ret", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), nowAt, nowAt.AddMinutes(5)), TimeSpan.FromMinutes(5));
            clock.Advance(TimeSpan.FromMinutes(5));
            eqCache.TryGet("exact-ret", out _).Should().BeTrue("RetentionExpiresAtUtc == now is still valid under >= now");
            clock.Advance(TimeSpan.FromTicks(1));
            eqCache.TryGet("exact-ret", out _).Should().BeFalse("RetentionExpiresAtUtc < now must be treated as expired");
            eqCache.TryAcquire("exact-ret", "fp", TimeSpan.FromSeconds(10), out _).Should().BeTrue();

            eqCache.TryAcquire("exact-lease", "fp", TimeSpan.FromSeconds(10), out _).Should().BeTrue();
            clock.Advance(TimeSpan.FromSeconds(10));
            eqCache.TryAcquire("exact-lease", "fp", TimeSpan.FromSeconds(10), out _).Should().BeFalse("LeaseExpiresAtUtc == now still blocks re-acquire");
            clock.Advance(TimeSpan.FromTicks(1));
            eqCache.TryAcquire("exact-lease", "fp", TimeSpan.FromSeconds(10), out _).Should().BeTrue("LeaseExpiresAtUtc < now allows re-acquire");

            // Negative retentionDuration falls back to 24h; entry.RetentionExpiresAtUtc == now falls back to retentionDuration
            var fallbackBase = clock.GetUtcNow();
            eqCache.Set("neg-ret", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), fallbackBase, fallbackBase), TimeSpan.FromMinutes(-5));
            eqCache.TryGet("neg-ret", out var negRetEntry).Should().BeTrue();
            negRetEntry!.RetentionExpiresAtUtc.Should().Be(fallbackBase.Add(TimeSpan.FromHours(24)));

            eqCache.Set("pos-ret-eq-now", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), fallbackBase, fallbackBase), TimeSpan.FromMinutes(7));
            eqCache.TryGet("pos-ret-eq-now", out var posRetEntry).Should().BeTrue();
            posRetEntry!.RetentionExpiresAtUtc.Should().Be(fallbackBase.Add(TimeSpan.FromMinutes(7)));

            var cache = new MemoryFallbackCache(clock, maxCapacity: 3);

            // Set 3 items with staggered CreatedAtUtc so PriorityQueue evicts oldest when full
            for (var i = 0; i < 3; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                var e = new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), new byte[] { (byte)i }, clock.GetUtcNow(), default);
                cache.Set($"k-{i}", e, TimeSpan.Zero); // zero retention falls back to 24h
            }

            // Trigger eviction on 4th entry (capacity=3 -> evicts oldest)
            clock.Advance(TimeSpan.FromSeconds(1));
            cache.Set("k-3", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), new byte[] { 3 }, clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(5)), TimeSpan.FromMinutes(5));
            cache.TryGet("k-3", out _).Should().BeTrue();
            cache.TryGet("k-0", out _).Should().BeFalse("Oldest entry must be pruned when capacity reached");

            // Lease acquire, release with wrong/empty/valid token, remove, clear
            cache.TryAcquire("lease-k", "fp", TimeSpan.Zero, out var tok1).Should().BeTrue();
            cache.TryAcquire("lease-k", "fp", TimeSpan.FromSeconds(10), out _).Should().BeFalse();
            cache.Release(" ", tok1);
            cache.Release("lease-k", Guid.Empty);
            cache.Release("lease-k", Guid.NewGuid());
            cache.TryAcquire("lease-k", "fp", TimeSpan.FromSeconds(10), out _).Should().BeFalse("Wrong token must not release lease");
            cache.Release("lease-k", tok1);
            cache.TryAcquire("lease-k", "fp", TimeSpan.FromSeconds(10), out var tok2).Should().BeTrue();
            tok2.Should().NotBe(Guid.Empty);

            // Expired entry auto-removed on TryGet
            clock.Advance(TimeSpan.FromMinutes(10));
            cache.TryGet("k-3", out _).Should().BeFalse();

            cache.Remove(" ");
            cache.Remove("k-1");
            cache.TryGet("k-1", out _).Should().BeFalse();
            cache.TryAcquire("active-lease-clear", "fp", TimeSpan.FromSeconds(10), out _).Should().BeTrue();
            cache.Clear();
            cache.TryGet("k-2", out _).Should().BeFalse();
            cache.TryAcquire("active-lease-clear", "fp", TimeSpan.FromSeconds(10), out _).Should().BeTrue("Clear must release active leases");

            // EnforceCapacity prunes expired items before live eviction
            var capClock = new TestTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
            var capCache = new MemoryFallbackCache(capClock, maxCapacity: 2);
            capCache.Set("exp-1", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), capClock.GetUtcNow(), capClock.GetUtcNow().AddSeconds(5)), TimeSpan.FromSeconds(5));
            capCache.Set("live-1", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), capClock.GetUtcNow(), capClock.GetUtcNow().AddMinutes(5)), TimeSpan.FromMinutes(5));
            capClock.Advance(TimeSpan.FromSeconds(6));
            capCache.Set("live-2", new FallbackCacheEntry("fp", 200, new Dictionary<string, string[]>(), Array.Empty<byte>(), capClock.GetUtcNow(), capClock.GetUtcNow().AddMinutes(5)), TimeSpan.FromMinutes(5));
            capCache.TryGet("live-1", out _).Should().BeTrue("Expired item exp-1 must be evicted instead of live-1");
            capCache.TryGet("live-2", out _).Should().BeTrue();
        }

        [Fact]
        public async Task CleanupOptionsAndBackgroundService_ValidationAndMaxBatches_EnforceInvariants()
        {
            var opts = new IdempotencyCleanupOptions();
            var actInt = () => opts.Interval = TimeSpan.Zero;
            actInt.Should().Throw<ArgumentOutOfRangeException>().Which.Message.Should().Contain("Interval");

            var actBatch = () => opts.BatchSize = 0;
            actBatch.Should().Throw<ArgumentOutOfRangeException>().Which.Message.Should().Contain("BatchSize");

            var actMax = () => opts.MaxBatchesPerCycle = 0;
            actMax.Should().Throw<ArgumentOutOfRangeException>().Which.Message.Should().Contain("MaxBatchesPerCycle");

            var services = new ServiceCollection();
            var batchCalls = 0;
            var failFirst = true;
            var mockStore = new DelegateCleanupStore((_, batch, _) =>
            {
                if (failFirst)
                {
                    failFirst = false;
                    throw new InvalidOperationException("transient cycle error");
                }
                batchCalls++;
                return Task.FromResult(batch); // always full batch -> must stop at MaxBatchesPerCycle=2 per cycle
            });
            services.AddSingleton<IIdempotencyStore>(mockStore);
            var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

            var worker = new IdempotencyCleanupBackgroundService(
                scopeFactory,
                new IdempotencyCleanupOptions { Interval = TimeSpan.FromMilliseconds(5), BatchSize = 10, MaxBatchesPerCycle = 2 },
                NullLogger<IdempotencyCleanupBackgroundService>.Instance);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await worker.StartAsync(cts.Token);
            while (batchCalls < 2 && !cts.IsCancellationRequested)
            {
                await Task.Delay(10);
            }
            cts.Cancel();
            await worker.StopAsync(CancellationToken.None);
            batchCalls.Should().BeGreaterThanOrEqualTo(2);

            // Exact single-cycle MaxBatchesPerCycle = 2 verification using Cycle timestamp gap (if Cycle 1 breaks at 1, Cycle 2 is >150ms later!)
            var singleCycleDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var singleCycleCalls = 0;
            var callTimes = new List<DateTimeOffset>();
            var cleanupFakeTime = new TestTimeProvider(new DateTimeOffset(2026, 5, 5, 12, 0, 0, TimeSpan.Zero));
            var cleanupLatencyOps = new List<string>();
            using (var clListener = new MeterListener())
            {
                clListener.InstrumentPublished = (inst, ml) => { if (inst.Name == "idempotency.storage_latency") ml.EnableMeasurementEvents(inst); };
                clListener.SetMeasurementEventCallback<double>((inst, _, tags, _) =>
                {
                    foreach (var t in tags) if (t.Key == "storage.operation") cleanupLatencyOps.Add(t.Value?.ToString() ?? string.Empty);
                });
                clListener.Start();

                var singleCycleServices = new ServiceCollection();
                singleCycleServices.AddSingleton<IIdempotencyStore>(new DelegateCleanupStore((utcNow, batch, _) =>
                {
                    lock (callTimes) { callTimes.Add(utcNow); }
                    var c = Interlocked.Increment(ref singleCycleCalls);
                    if (c >= 2)
                    {
                        singleCycleDone.TrySetResult();
                    }
                    return Task.FromResult(batch);
                }));
                var singleCycleWorker = new IdempotencyCleanupBackgroundService(
                    singleCycleServices.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                    new IdempotencyCleanupOptions { Interval = TimeSpan.FromMilliseconds(500), BatchSize = 10, MaxBatchesPerCycle = 2 },
                    NullLogger<IdempotencyCleanupBackgroundService>.Instance,
                    cleanupFakeTime);
                using var scCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await singleCycleWorker.StartAsync(scCts.Token);
                await singleCycleDone.Task.WaitAsync(TimeSpan.FromMilliseconds(850));
                await Task.Delay(50);
                scCts.Cancel();
                await singleCycleWorker.StopAsync(CancellationToken.None);
            }
            singleCycleCalls.Should().Be(2);
            callTimes.Should().AllBeEquivalentTo(new DateTimeOffset(2026, 5, 5, 12, 0, 0, TimeSpan.Zero), "explicit TimeProvider must be used instead of TimeProvider.System");
            cleanupLatencyOps.Should().Contain("purge_expired");

            // Cancellation thrown inside RunCleanupAsync hits inner OperationCanceledException break cleanly (kills L67)
            var innerCancelDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var icCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var innerCancelServices = new ServiceCollection();
            innerCancelServices.AddSingleton<IIdempotencyStore>(new DelegateCleanupStore((_, _, _) =>
            {
                icCts.Cancel();
                innerCancelDone.TrySetResult();
                throw new OperationCanceledException(icCts.Token);
            }));
            var innerCancelWorker = new IdempotencyCleanupBackgroundService(
                innerCancelServices.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                new IdempotencyCleanupOptions { Interval = TimeSpan.FromMilliseconds(50), BatchSize = 10, MaxBatchesPerCycle = 2 },
                NullLogger<IdempotencyCleanupBackgroundService>.Instance);
            await innerCancelWorker.StartAsync(icCts.Token);
            await innerCancelDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await innerCancelWorker.StopAsync(CancellationToken.None);

            // When purged == 0, cycle terminates after exactly 1 call (kills purged < 0 mutation)
            var zeroDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var zeroCalls = 0;
            var zeroServices = new ServiceCollection();
            zeroServices.AddSingleton<IIdempotencyStore>(new DelegateCleanupStore((_, _, _) =>
            {
                Interlocked.Increment(ref zeroCalls);
                zeroDone.TrySetResult();
                return Task.FromResult(0);
            }));
            var zeroWorker = new IdempotencyCleanupBackgroundService(
                zeroServices.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                new IdempotencyCleanupOptions { Interval = TimeSpan.FromMilliseconds(200), BatchSize = 10, MaxBatchesPerCycle = 5 },
                NullLogger<IdempotencyCleanupBackgroundService>.Instance);
            using var zCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await zeroWorker.StartAsync(zCts.Token);
            await zeroDone.Task.WaitAsync(zCts.Token);
            await Task.Delay(40);
            zCts.Cancel();
            await zeroWorker.StopAsync(CancellationToken.None);
            zeroCalls.Should().Be(1);

            // When purged < batchSize (e.g. batchSize - 1), cycle terminates after exactly 1 call (kills purged <= batchSize mutation)
            var partialDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var partialCalls = 0;
            var partialServices = new ServiceCollection();
            partialServices.AddSingleton<IIdempotencyStore>(new DelegateCleanupStore((_, batch, _) =>
            {
                Interlocked.Increment(ref partialCalls);
                partialDone.TrySetResult();
                return Task.FromResult(batch - 1);
            }));
            var partialWorker = new IdempotencyCleanupBackgroundService(
                partialServices.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                new IdempotencyCleanupOptions { Interval = TimeSpan.FromMilliseconds(200), BatchSize = 10, MaxBatchesPerCycle = 5 },
                NullLogger<IdempotencyCleanupBackgroundService>.Instance);
            using var pCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await partialWorker.StartAsync(pCts.Token);
            await partialDone.Task.WaitAsync(pCts.Token);
            await Task.Delay(50);
            pCts.Cancel();
            await partialWorker.StopAsync(CancellationToken.None);
            partialCalls.Should().Be(1);

            // Negative Interval / BatchSize / MaxBatchesPerCycle
            ((Action)(() => opts.Interval = TimeSpan.FromMilliseconds(-1))).Should().Throw<ArgumentOutOfRangeException>();
            ((Action)(() => opts.BatchSize = -1)).Should().Throw<ArgumentOutOfRangeException>();
            ((Action)(() => opts.MaxBatchesPerCycle = -1)).Should().Throw<ArgumentOutOfRangeException>();
        }

        [Fact]
        public async Task IdempotencyDiagnosticsAndHasher_EdgeCasesAndListeners_ProduceExactTelemetryAndDigests()
        {
            IdempotencyDiagnostics.ServiceVersion.Should().Be("3.0.0");

            // Scope sanitization edge cases
            IdempotencyDiagnostics.SanitizeScope(null).Should().Be("/");
            IdempotencyDiagnostics.SanitizeScope("?only=query").Should().Be("/");
            IdempotencyDiagnostics.SanitizeScope("/orders/123?q=1").Should().Be("/orders/{id}");
            IdempotencyDiagnostics.SanitizeScope(new string('a', 128)).Should().HaveLength(128);
            IdempotencyDiagnostics.SanitizeScope(new string('a', 150)).Should().HaveLength(128);

            // MaskKey surrogate <= 4 runes
            IdempotencyDiagnostics.MaskKey("🔑🔑🔑🔑").Should().Be("****");
            IdempotencyDiagnostics.MaskKey("ab").Should().Be("**");
            IdempotencyDiagnostics.FormatKeyForTelemetry("secret-key-99", false).Should().Be("se****99");
            IdempotencyDiagnostics.FormatKeyForTelemetry("secret-key-99", true).Should().Be("secret-key-99");
            IdempotencyDiagnostics.FormatKeyForTelemetry(null, true).Should().BeEmpty();

            // Storage latency normalized tags across all cases + outage/lease loss counters + instrument metadata
            var capturedOps = new List<string>();
            var capturedRawOps = new List<string>();
            var instrumentUnits = new Dictionary<string, string?>();
            var instrumentDescriptions = new Dictionary<string, string?>();
            long outageCount = 0;
            long leaseLossCount = 0;
            using (var listener = new MeterListener())
            {
                listener.InstrumentPublished = (inst, ml) =>
                {
                    if (inst.Meter.Name == IdempotencyDiagnostics.ServiceName)
                    {
                        instrumentUnits[inst.Name] = inst.Unit;
                        instrumentDescriptions[inst.Name] = inst.Description;
                        ml.EnableMeasurementEvents(inst);
                    }
                };
                listener.SetMeasurementEventCallback<double>((inst, val, tags, _) =>
                {
                    if (inst.Name == "idempotency.storage_latency")
                    {
                        foreach (var tag in tags)
                        {
                            if (tag.Key == "storage.operation")
                            {
                                capturedOps.Add(tag.Value?.ToString() ?? string.Empty);
                            }
                            else if (tag.Key == "operation")
                            {
                                capturedRawOps.Add(tag.Value?.ToString() ?? string.Empty);
                            }
                        }
                    }
                });
                listener.SetMeasurementEventCallback<long>((inst, val, _, _) =>
                {
                    if (inst.Name == "idempotency.store_outage")
                    {
                        outageCount += val;
                    }
                    else if (inst.Name == "idempotency.lease_loss")
                    {
                        leaseLossCount += val;
                    }
                });
                listener.Start();

                static string CaptureSingleStorageOp(MeterListener _, List<string> targetOps, string opInput)
                {
                    targetOps.Clear();
                    IdempotencyDiagnostics.RecordStorageLatency(1.0, opInput);
                    return targetOps[^1];
                }

                CaptureSingleStorageOp(listener, capturedOps, "tryacquire").Should().Be("try_acquire");
                CaptureSingleStorageOp(listener, capturedOps, "try_acquire").Should().Be("try_acquire");
                CaptureSingleStorageOp(listener, capturedOps, "markcompleted").Should().Be("mark_completed");
                CaptureSingleStorageOp(listener, capturedOps, "mark_completed").Should().Be("mark_completed");
                CaptureSingleStorageOp(listener, capturedOps, "markfailed").Should().Be("mark_failed");
                CaptureSingleStorageOp(listener, capturedOps, "mark_failed").Should().Be("mark_failed");
                CaptureSingleStorageOp(listener, capturedOps, "cleanupexpiredrecords").Should().Be("purge_expired");
                CaptureSingleStorageOp(listener, capturedOps, "purge_expired").Should().Be("purge_expired");
                CaptureSingleStorageOp(listener, capturedOps, "").Should().Be("");
                CaptureSingleStorageOp(listener, capturedOps, "custom_op").Should().Be("custom_op");
                IdempotencyDiagnostics.RecordStoreOutage("scope-a");
                IdempotencyDiagnostics.RecordLeaseLoss("scope-b");
            }

            // Calling without active listener hits disabled fast-path safely (null operation must NOT throw NullReferenceException -> kills L325)
            IdempotencyDiagnostics.RecordStorageLatency(1.0, null!);

            capturedRawOps.Should().Contain(["tryacquire", "markcompleted", "markfailed", "cleanupexpiredrecords", "try_acquire", "mark_completed", "mark_failed", "purge_expired", "", "custom_op"]);
            instrumentUnits["idempotency.store_outage"].Should().NotBeNullOrWhiteSpace();
            instrumentDescriptions["idempotency.store_outage"].Should().NotBeNullOrWhiteSpace();
            instrumentUnits["idempotency.lease_loss"].Should().NotBeNullOrWhiteSpace();
            instrumentDescriptions["idempotency.lease_loss"].Should().NotBeNullOrWhiteSpace();
            outageCount.Should().Be(1);
            leaseLossCount.Should().Be(1);

            // Hasher: stackalloc exact 1024 boundary vs ArrayPool 1025 + null metadata + null operation/scope/tenant
            var hasher = new IdempotencyFingerprintHasher();
            var payload1024 = new byte[1024 - 20 - 2 - 2 - 2]; // 5*4 + 2("Op") + 2("sc") + 2("t1") + 0(null subject -> -1, 0 bytes) = 26 -> 998
            var exact1024 = hasher.GenerateFingerprint("Op", "sc", "t1", null, payload1024);
            var over1024 = hasher.GenerateFingerprint("Op", "sc", "t1", null, new byte[payload1024.Length + 1]);
            exact1024.Should().HaveLength(64);
            over1024.Should().HaveLength(64);
            exact1024.Should().NotBe(over1024);
            hasher.GenerateFingerprint("Op", "sc", "t1", string.Empty, payload1024).Should().NotBe(exact1024);
            hasher.GenerateFingerprint("Op", "sc", "t1", "sub", Array.Empty<byte>()).Should().HaveLength(64);
            var allNullDigest = hasher.GenerateFingerprint(null!, null!, null!, null, Array.Empty<byte>());
            allNullDigest.Should().HaveLength(64);
            allNullDigest.Should().NotBe(hasher.GenerateFingerprint(string.Empty, string.Empty, string.Empty, string.Empty, Array.Empty<byte>()));

            // Independent exact SHA-256 vector check (4 null strings -> four -1 int32s + 0 int32 = 20 bytes of FF..FF00000000) kills -1/+1 and byteCount >= 0!
            byte[] expectedAllNullFrame = [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00];
            allNullDigest.Should().Be(Convert.ToHexString(SHA256.HashData(expectedAllNullFrame)));

            byte[] expectedEmptyFrame = new byte[20];
            hasher.GenerateFingerprint(string.Empty, string.Empty, string.Empty, string.Empty, Array.Empty<byte>())
                .Should().Be(Convert.ToHexString(SHA256.HashData(expectedEmptyFrame)));

            // ServiceCollectionExtensions: null guard, eager configure probe, resolution with & without ILogger registered
            ((Action)(() => ((IServiceCollection)null!).AddIdempotencyCore())).Should().Throw<ArgumentNullException>();
            ((Action)(() => ((IServiceCollection)null!).AddIdempotencyCleanupService())).Should().Throw<ArgumentNullException>();
            var diServices = new ServiceCollection();
            var configuredCalled = false;
            diServices.AddSingleton<IIdempotencyStore>(new InMemoryIdempotencyStore());
            diServices.AddIdempotencyCore(o =>
            {
                configuredCalled = true;
                o.HeaderName = "X-DI-Test";
            });
            configuredCalled.Should().BeTrue();
            using var sp = diServices.BuildServiceProvider();
            using var diScope = sp.CreateScope();
            diScope.ServiceProvider.GetRequiredService<IdempotencyEngine>().Should().NotBeNull();
            diScope.ServiceProvider.GetRequiredService<IdempotencyOptions>().HeaderName.Should().Be("X-DI-Test");

            // Registered ILogger<IdempotencyEngine> must be used instead of NullLogger (kills L50)
            var logServices = new ServiceCollection();
            var spyLogger = new SpyEngineLogger();
            logServices.AddSingleton<IIdempotencyStore>(new DelegateCleanupStore((_, _, _) => Task.FromResult(0))); // throws NotSupportedException on TryAcquire -> FailOpenWithAudit logs warning!
            logServices.AddSingleton<ILogger<IdempotencyEngine>>(spyLogger);
            logServices.AddIdempotencyCore(o => o.StoreResilience.Mode = StoreFailureMode.FailOpenWithAudit);
            using var logSp = logServices.BuildServiceProvider();
            using var logScope = logSp.CreateScope();
            var logEngine = logScope.ServiceProvider.GetRequiredService<IdempotencyEngine>();
            await logEngine.ExecuteAsync(Guid.NewGuid(), "log-s", new IdempotencyKey("lk"), "fp", _ => Task.FromResult(1));
            spyLogger.LogCount.Should().BeGreaterThan(0);
        }

        [Fact]
        public async Task TransactionScopeHelper_InsideAmbientTransaction_SuppressesEnrollmentAcrossAllOverloads()
        {
            using var scope = new TransactionScope(TransactionScopeOption.Required, TransactionScopeAsyncFlowOption.Enabled);
            Transaction.Current.Should().NotBeNull();

            await using var conn1 = new CapturingDbConnection();
            await TransactionScopeHelper.OpenAutonomousConnectionAsync(conn1);
            conn1.ObservedTransaction.Should().BeNull();

            await using var conn2 = await TransactionScopeHelper.OpenAutonomousConnectionAsync(
                new Func<CancellationToken, Task<CapturingDbConnection>>(_ =>
                {
                    Transaction.Current.Should().BeNull();
                    return Task.FromResult(new CapturingDbConnection());
                }));

            await using var conn3 = await TransactionScopeHelper.OpenAutonomousConnectionAsync(
                new Func<CancellationToken, ValueTask<CapturingDbConnection>>(_ =>
                {
                    Transaction.Current.Should().BeNull();
                    return ValueTask.FromResult(new CapturingDbConnection());
                }));

            scope.Complete();
        }

        private sealed class TestTimeProvider(DateTimeOffset start) : TimeProvider
        {
            private DateTimeOffset _now = start;
            public void Advance(TimeSpan delta) => _now = _now.Add(delta);
            public override DateTimeOffset GetUtcNow() => _now;
        }

        private sealed class DelegateCleanupStore(Func<DateTimeOffset, int, CancellationToken, Task<int>> onCleanup) : IIdempotencyStore
        {
            public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
            public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
            public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
            public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
                onCleanup(utcNow, batchSize, cancellationToken);
        }

        private sealed class CapturingDbConnection : DbConnection
        {
            public Transaction? ObservedTransaction { get; private set; } = new CommittableTransaction();
            [AllowNull]
            public override string ConnectionString { get; set; } = string.Empty;
            public override string Database => "mem";
            public override string DataSource => "mem";
            public override string ServerVersion => "1.0";
            public override ConnectionState State => ConnectionState.Open;
            public override void ChangeDatabase(string databaseName) { }
            public override void Close() { }
            public override void Open() => ObservedTransaction = Transaction.Current;
            public override Task OpenAsync(CancellationToken cancellationToken)
            {
                ObservedTransaction = Transaction.Current;
                return Task.CompletedTask;
            }
            protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();
            protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
        }

        private sealed class FixedBytesResultSerializer(byte[] bytes) : IIdempotencySerializer
        {
            public byte[] Serialize<T>(T value) => bytes;
            public T? Deserialize<T>(ReadOnlyMemory<byte> utf8Json) => default;
        }

        private sealed class SpyTypeInfoResolver : IJsonTypeInfoResolver
        {
            public int Calls { get; private set; }
            public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
            {
                Calls++;
                return ((IJsonTypeInfoResolver)KillCustomJsonContext.Default).GetTypeInfo(type, options);
            }
        }

        private sealed class UnresolvableProbeType;

        private sealed class SpyProbeResolver : IJsonTypeInfoResolver
        {
            public int ProbeCalls { get; private set; }
            public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
            {
                if (type == typeof(UnresolvableProbeType))
                {
                    ProbeCalls++;
                }
                return null;
            }
        }

        [Fact]
        public void SystemTextJsonIdempotencySerializer_ResultEdgeCases_EnforceFallbackAndDefaults()
        {
            var serializer = SystemTextJsonIdempotencySerializer.Create(null);

            // Unknown numeric type falls back to "Failure" (kills L333)
            var unknownType = serializer.Deserialize<EricksonLopez.Result.Result>(
                Encoding.UTF8.GetBytes("{\"isSuccess\":false,\"isFailure\":true,\"error\":{\"code\":\"C2\",\"description\":\"D2\",\"type\":99}}"));
            unknownType.IsFailure.Should().BeTrue();
            unknownType.Error.Code.Should().Be("C2");
            unknownType.Error.Description.Should().Be("D2");
            unknownType.Error.Type.Should().Be(ErrorType.Failure);

            // Nullable<int> Result payload missing "value" stays null (NOT Activator.CreateInstance -> 0; kills L260, L261)
            var missingNullable = serializer.Deserialize<Result<int?>>(
                Encoding.UTF8.GetBytes("{\"isSuccess\":true}"));
            missingNullable.IsSuccess.Should().BeTrue();
            missingNullable.Value.Should().BeNull();
        }

        private sealed class PlainContextAccessor : IIdempotencyContextAccessor
        {
            public IdempotencyContext? IdempotencyContext { get; set; }
        }

        private sealed class SpyEngineLogger : ILogger<IdempotencyEngine>
        {
            public int LogCount { get; set; }
            public List<string> Messages { get; } = [];
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                LogCount++;
                Messages.Add($"{formatter(state, exception)} | {exception?.Message}");
            }
        }

        private sealed class FixedDurationPolicy(TimeSpan lease, TimeSpan retention) : IIdempotencyPolicy
        {
            public TimeSpan LeaseDuration => lease;
            public TimeSpan RetentionDuration => retention;
            public bool AllowRetryOnFailure => true;
            public bool IsCacheableStatusCode(int statusCode) => statusCode is >= 200 and < 300;
        }

        private sealed class ThrowingPipelineStore(Exception ex) : IIdempotencyStore
        {
            public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
                Task.FromException<IdempotencyClaimResult>(ex);
            public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
                Task.FromException<bool>(ex);
            public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) =>
                Task.FromException<bool>(ex);
            public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
                Task.FromException<int>(ex);
        }

        private sealed class StaticClaimStore(IdempotencyClaimResult result) : IIdempotencyStore
        {
            public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
                Task.FromResult(result);
            public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
                Task.FromResult(true);
            public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) =>
                Task.FromResult(true);
            public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
                Task.FromResult(0);
        }

        private sealed class ThrowingSerializer(Exception ex) : IIdempotencySerializer
        {
            public byte[] Serialize<T>(T value) => throw ex;
            public T? Deserialize<T>(ReadOnlyMemory<byte> utf8Json) => throw ex;
        }

        private sealed class TrackingFailStore : IIdempotencyStore
        {
            public int MarkFailedCalls { get; private set; }
            public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
                Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null));
            public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
                Task.FromResult(true);
            public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default)
            {
                MarkFailedCalls++;
                return Task.FromResult(true);
            }
            public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
                Task.FromResult(0);
        }

        private sealed class ThrowingMarkFailStore : IIdempotencyStore
        {
            public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
                Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null));
            public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
                Task.FromResult(true);
            public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) =>
                Task.FromException<bool>(new InvalidOperationException("mark_failed boom"));
            public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
                Task.FromResult(0);
        }

        private sealed class SpyTransactionalStore : ITransactionalIdempotencyStore
        {
            public IDbConnection? LastConn { get; private set; }
            public IDbTransaction? LastTx { get; private set; }
            public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
                Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null));
            public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, IDbConnection connection, IDbTransaction? transaction, CancellationToken cancellationToken = default) =>
                Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null));
            public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
                Task.FromResult(true);
            public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, IDbConnection connection, IDbTransaction? transaction, CancellationToken cancellationToken = default)
            {
                LastConn = connection;
                LastTx = transaction;
                return Task.FromResult(true);
            }
            public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) =>
                Task.FromResult(true);
            public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, IDbConnection connection, IDbTransaction? transaction, CancellationToken cancellationToken = default)
            {
                LastConn = connection;
                LastTx = transaction;
                return Task.FromResult(true);
            }
            public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
                Task.FromResult(0);
        }

        private sealed class SpyTransactionContext(IDbConnection conn, IDbTransaction tx) : ITransactionContext
        {
            public int CommitCount { get; private set; }
            public int RollbackCount { get; private set; }
            public IDbConnection Connection => conn;
            public IDbTransaction? Transaction => tx;
            public Task CommitAsync(CancellationToken cancellationToken = default) { CommitCount++; return Task.CompletedTask; }
            public Task RollbackAsync(CancellationToken cancellationToken = default) { RollbackCount++; return Task.CompletedTask; }
        }

        private sealed class ClosedDbConnection : DbConnection
        {
            [AllowNull]
            public override string ConnectionString { get; set; } = string.Empty;
            public override string Database => "closed";
            public override string DataSource => "closed";
            public override string ServerVersion => "1.0";
            public override ConnectionState State => ConnectionState.Closed;
            public override void ChangeDatabase(string databaseName) { }
            public override void Close() { }
            public override void Open() { }
            protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();
            protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
        }

        private sealed class FakeTx : IDbTransaction
        {
            public IDbConnection? Connection => null;
            public System.Data.IsolationLevel IsolationLevel => System.Data.IsolationLevel.ReadCommitted;
            public void Commit() { }
            public void Dispose() { }
            public void Rollback() { }
        }
    }
}
