// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Result;
using EricksonLopez.Result;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EricksonLopez.Idempotency.Result.Tests;

/// <summary>
/// Regression tests verifying remediation of forensic audit findings in <see cref="EricksonLopez.Idempotency.Result"/>
/// (StoreUnavailable, InvalidKey, IdempotencyPipelineResult.AsErrorResult, and reflection-free AOT ResultJsonTypeInfoResolver).
/// </summary>
public sealed class ForensicAuditResultRegressionTests
{
    [Fact]
    public void IdempotencyErrors_StoreUnavailable_And_InvalidKey_ReturnExpectedMetadata()
    {
        var unavailable = IdempotencyErrors.StoreUnavailable("k-outage-1");
        unavailable.Code.Should().Be("Idempotency.StoreUnavailable");
        unavailable.Type.Should().Be(ErrorType.Infrastructure);
        unavailable.Description.Should().Be("The idempotency store is temporarily unavailable while processing key 'k-outage-1'.");

        var invalidWithReason = IdempotencyErrors.InvalidKey("bad key", "exceeds 128 chars");
        invalidWithReason.Code.Should().Be("Idempotency.InvalidKey");
        invalidWithReason.Type.Should().Be(ErrorType.Validation);
        invalidWithReason.Description.Should().Be("The idempotency key 'bad key' is invalid: exceeds 128 chars");

        var invalidNoReason = IdempotencyErrors.InvalidKey("bad-default");
        invalidNoReason.Code.Should().Be("Idempotency.InvalidKey");
        invalidNoReason.Type.Should().Be(ErrorType.Validation);
        invalidNoReason.Description.Should().Be("The idempotency key 'bad-default' is invalid.");

        var invalidWhitespaceReason = IdempotencyErrors.InvalidKey("bad-ws", "   ");
        invalidWhitespaceReason.Description.Should().Be("The idempotency key 'bad-ws' is invalid.");
    }

    [Fact]
    public void ClaimResult_NonGeneric_AsErrorResult_MapsAllStatusesAccurately()
    {
        var mismatch = new IdempotencyClaimResult(ClaimResultStatus.FingerprintMismatch, null, null, null, "fp-old");
        var mismatchRes = mismatch.AsErrorResult("k-claim-mm");
        mismatchRes.Should().NotBeNull();
        mismatchRes!.Value.IsFailure.Should().BeTrue();
        mismatchRes.Value.Error.Code.Should().Be("Idempotency.FingerprintMismatch");
        mismatchRes.Value.Error.Description.Should().Contain("k-claim-mm");

        var conflict = new IdempotencyClaimResult(ClaimResultStatus.InFlightConflict, null, null, null, "fp-old");
        var conflictRes = conflict.AsErrorResult("k-claim-cf");
        conflictRes.Should().NotBeNull();
        conflictRes!.Value.IsFailure.Should().BeTrue();
        conflictRes.Value.Error.Code.Should().Be("Idempotency.InFlightConflict");
        conflictRes.Value.Error.Description.Should().Contain("k-claim-cf");

        new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null).AsErrorResult("k").Should().BeNull();
        new IdempotencyClaimResult(ClaimResultStatus.AcquiredStale, Guid.NewGuid(), 2, null, null).AsErrorResult("k").Should().BeNull();
        new IdempotencyClaimResult(ClaimResultStatus.CompletedReplay, null, null, null, "fp").AsErrorResult("k").Should().BeNull();
    }

    [Fact]
    public void PipelineResult_AsErrorResult_MapsConflictMismatchKeyPrecedenceAndNullGuards()
    {
        IdempotencyPipelineResult? nullPipeline = null;
        Action actGenericNull = () => nullPipeline!.AsErrorResult<int>();
        actGenericNull.Should().Throw<ArgumentNullException>();

        Action actUnitNull = () => nullPipeline!.AsErrorResult();
        actUnitNull.Should().Throw<ArgumentNullException>();

        var key = new IdempotencyKey("k-pipe-orig");

        // 1. Uses pipelineResult.Key when keyOverride is null
        var conflict = IdempotencyPipelineResult.FromConflict(key);
        var conflictGeneric = conflict.AsErrorResult<int>();
        conflictGeneric.Should().NotBeNull();
        conflictGeneric!.Value.IsFailure.Should().BeTrue();
        conflictGeneric.Value.Error.Code.Should().Be("Idempotency.InFlightConflict");
        conflictGeneric.Value.Error.Description.Should().Contain("k-pipe-orig");

        var conflictUnit = conflict.AsErrorResult();
        conflictUnit.Should().NotBeNull();
        conflictUnit!.Value.IsFailure.Should().BeTrue();
        conflictUnit.Value.Error.Code.Should().Be("Idempotency.InFlightConflict");
        conflictUnit.Value.Error.Description.Should().Contain("k-pipe-orig");

        // 2. keyOverride takes precedence over pipelineResult.Key
        var overriddenGeneric = conflict.AsErrorResult<int>("k-override-gen");
        overriddenGeneric!.Value.Error.Description.Should().Contain("k-override-gen");

        var overriddenUnit = conflict.AsErrorResult("k-override-unit");
        overriddenUnit!.Value.Error.Description.Should().Contain("k-override-unit");

        // 3. FingerprintMismatch for both generic and non-generic + null Key fallback to string.Empty
        var mismatchNullKey = new IdempotencyPipelineResult
        {
            Outcome = IdempotencyPipelineOutcome.FingerprintMismatch,
            Key = null
        };
        var mismatchGeneric = mismatchNullKey.AsErrorResult<string>();
        mismatchGeneric.Should().NotBeNull();
        mismatchGeneric!.Value.Error.Code.Should().Be("Idempotency.FingerprintMismatch");
        mismatchGeneric.Value.Error.Description.Should().Be("The idempotency key '' was previously used with a different request payload.");

        var mismatchUnit = mismatchNullKey.AsErrorResult();
        mismatchUnit.Should().NotBeNull();
        mismatchUnit!.Value.Error.Code.Should().Be("Idempotency.FingerprintMismatch");
        mismatchUnit.Value.Error.Description.Should().Be("The idempotency key '' was previously used with a different request payload.");

        // 4. Non-error outcomes return null
        var executed = IdempotencyPipelineResult.FromExecuted(new ExecutionResponse { StatusCode = 200 }, key);
        executed.AsErrorResult<string>().Should().BeNull();
        executed.AsErrorResult().Should().BeNull();
    }

    [Fact]
    public void ResultJsonTypeInfoResolver_ExplicitAndChainedResolvers_EnforcesContracts()
    {
        var resolver = new ResultJsonTypeInfoResolver();
        var emptyOpts = new JsonSerializerOptions();

        Action nullTypeAct = () => resolver.GetTypeInfo(null!, emptyOpts);
        nullTypeAct.Should().Throw<ArgumentNullException>();

        Action nullOptsAct = () => resolver.GetTypeInfo(typeof(Guid), null!);
        nullOptsAct.Should().Throw<ArgumentNullException>();

        Action nullValueTypeInfoAct = () => resolver.AddResult<string>(null!);
        nullValueTypeInfoAct.Should().Throw<ArgumentNullException>();

        // Unregistered type returns null
        resolver.GetTypeInfo(typeof(Guid), emptyOpts).Should().BeNull();

        // Pre-registered non-generic Result works directly without SystemTextJsonIdempotencySerializer
        var directUnitOpts = new JsonSerializerOptions { TypeInfoResolver = resolver };
        var unitJson = JsonSerializer.Serialize(EricksonLopez.Result.Result.Success(), directUnitOpts);
        unitJson.Should().Be("""{"isSuccess":true,"isFailure":false}""");
        JsonSerializer.Deserialize<EricksonLopez.Result.Result>(unitJson, directUnitOpts).IsSuccess.Should().BeTrue();

        // Explicit JsonTypeInfo<TValue> registration works without any fallback resolver in JsonSerializerOptions
        var chained = resolver.AddResult<string>(IdempotencyJsonContext.Default.String);
        chained.Should().BeSameAs(resolver);

        var explicitOpts = new JsonSerializerOptions { TypeInfoResolver = resolver };
        var strOkJson = JsonSerializer.Serialize(Result<string>.Success("aot-ok"), explicitOpts);
        strOkJson.Should().Be("""{"isSuccess":true,"isFailure":false,"value":"aot-ok"}""");
        var strOk = JsonSerializer.Deserialize<Result<string>>(strOkJson, explicitOpts);
        strOk.IsSuccess.Should().BeTrue();
        strOk.Value.Should().Be("aot-ok");

        // Parameterless AddResult<int>() resolves int from combined IdempotencyJsonContext
        var chainedInt = resolver.AddResult<int>();
        chainedInt.Should().BeSameAs(resolver);
        var combinedOpts = new JsonSerializerOptions
        {
            TypeInfoResolver = JsonTypeInfoResolver.Combine(resolver, IdempotencyJsonContext.Default)
        };
        var intJson = JsonSerializer.Serialize(Result<int>.Success(123), combinedOpts);
        intJson.Should().Be("""{"isSuccess":true,"isFailure":false,"value":123}""");
        JsonSerializer.Deserialize<Result<int>>(intJson, combinedOpts).Value.Should().Be(123);
    }

    [Fact]
    public void ResultJsonConverter_WireFormatsAndEdgeTokens_HandlesSerializationAndGuards()
    {
        var converter = ResultJsonConverter.Instance;
        var opts = new JsonSerializerOptions
        {
            TypeInfoResolver = new ResultJsonTypeInfoResolver(),
            ReadCommentHandling = JsonCommentHandling.Skip
        };

        // Write null guard
        Action writeNullAct = () => converter.Write(null!, EricksonLopez.Result.Result.Success(), opts);
        writeNullAct.Should().Throw<ArgumentNullException>();

        // Write exact wire formats
        JsonSerializer.Serialize<EricksonLopez.Result.Result>(default, opts)
            .Should().Be("""{"isUninitialized":true}""");
        JsonSerializer.Serialize(EricksonLopez.Result.Result.Success(), opts)
            .Should().Be("""{"isSuccess":true,"isFailure":false}""");

        var validationErr = Error.Validation("Ord.Invalid", "Amount negative");
        var expectedTypeInt = (int)ErrorType.Validation;
        JsonSerializer.Serialize(EricksonLopez.Result.Result.Failure(validationErr), opts)
            .Should().Be($$$"""{"isSuccess":false,"isFailure":true,"error":{"code":"Ord.Invalid","description":"Amount negative","type":{{{expectedTypeInt}}}}}""");

        // Read non-object throws JsonException with expected message
        Action readScalarAct = () => JsonSerializer.Deserialize<EricksonLopez.Result.Result>("123", opts);
        readScalarAct.Should().Throw<JsonException>().WithMessage("*Expected StartObject token when deserializing Result.*");

        // Empty object or non-boolean isSuccess or isUninitialized=true -> default uninitialized Result
        var fromEmpty = JsonSerializer.Deserialize<EricksonLopez.Result.Result>("{}", opts);
        fromEmpty.IsSuccess.Should().BeFalse();
        fromEmpty.IsFailure.Should().BeFalse();

        var fromUninitFalseOnly = JsonSerializer.Deserialize<EricksonLopez.Result.Result>("""{"isUninitialized":false}""", opts);
        fromUninitFalseOnly.IsSuccess.Should().BeFalse();
        fromUninitFalseOnly.IsFailure.Should().BeFalse();

        var fromUninitTrueOverridesSuccess = JsonSerializer.Deserialize<EricksonLopez.Result.Result>("""{"isUninitialized":true,"isSuccess":true}""", opts);
        fromUninitTrueOverridesSuccess.IsSuccess.Should().BeFalse();
        fromUninitTrueOverridesSuccess.IsFailure.Should().BeFalse();

        var fromUninitFalseWithSuccess = JsonSerializer.Deserialize<EricksonLopez.Result.Result>(
            """{"extra":{"isSuccess":false},"isUninitialized":false,"IsSuccess":true}""",
            opts);
        fromUninitFalseWithSuccess.IsSuccess.Should().BeTrue();

        var fromBadIsSuccess = JsonSerializer.Deserialize<EricksonLopez.Result.Result>("""{"isSuccess":"not-bool"}""", opts);
        fromBadIsSuccess.IsSuccess.Should().BeFalse();
        fromBadIsSuccess.IsFailure.Should().BeFalse();

        // Missing or non-object (array/object-like array) error falls back to Idempotency.DeserializedFailure via reader.Skip()
        var fromMissingError = JsonSerializer.Deserialize<EricksonLopez.Result.Result>("""{"isSuccess":false}""", opts);
        fromMissingError.IsFailure.Should().BeTrue();
        fromMissingError.Error.Code.Should().Be("Idempotency.DeserializedFailure");
        fromMissingError.Error.Description.Should().Be("Replayed failed Result.");

        var fromNonObjectArrayError = JsonSerializer.Deserialize<EricksonLopez.Result.Result>(
            """{"Error":[{"isSuccess":true}],"IsSuccess":false}""",
            opts);
        fromNonObjectArrayError.IsFailure.Should().BeTrue();
        fromNonObjectArrayError.Error.Code.Should().Be("Idempotency.DeserializedFailure");

        // PascalCase Error fields, nested unknown fields (containing inner "code" key to prove reader.Skip()), and valid non-default ErrorType
        var conflictInt = (int)ErrorType.Conflict;
        var fromPascal = JsonSerializer.Deserialize<EricksonLopez.Result.Result>(
            $$"""{ "IsSuccess": false, "Error": { "ignored": {"code":"WRONG"}, "Code": "C.Conf", "Description": "D.Conf", "Type": {{conflictInt}} } }""",
            opts);
        fromPascal.IsFailure.Should().BeTrue();
        fromPascal.Error.Code.Should().Be("C.Conf");
        fromPascal.Error.Description.Should().Be("D.Conf");
        fromPascal.Error.Type.Should().Be(ErrorType.Conflict);

        // Lowercase error fields
        var fromLowerError = JsonSerializer.Deserialize<EricksonLopez.Result.Result>(
            $$$"""{"isSuccess":false,"error":{"code":"c.low","description":"d.low","type":{{{expectedTypeInt}}}}}""",
            opts);
        fromLowerError.Error.Code.Should().Be("c.low");
        fromLowerError.Error.Description.Should().Be("d.low");
        fromLowerError.Error.Type.Should().Be(ErrorType.Validation);

        // Null/whitespace/non-string code & description + non-number or out-of-range ErrorType fall back safely without ArgumentException
        var fromNullErrorProps = JsonSerializer.Deserialize<EricksonLopez.Result.Result>(
            """{"isSuccess":false,"error":{"code":null,"description":null,"type":"bad"}}""",
            opts);
        fromNullErrorProps.Error.Code.Should().Be("Error.Unknown");
        fromNullErrorProps.Error.Description.Should().Be("Replayed failed Result.");
        fromNullErrorProps.Error.Type.Should().Be(ErrorType.Failure);

        var fromWhitespaceErrorProps = JsonSerializer.Deserialize<EricksonLopez.Result.Result>(
            """{"isSuccess":false,"error":{"code":"   ","description":"   "}}""",
            opts);
        fromWhitespaceErrorProps.Error.Code.Should().Be("Error.Unknown");
        fromWhitespaceErrorProps.Error.Description.Should().Be("Replayed failed Result.");

        var fromWrongTypesAndUndefinedEnum = JsonSerializer.Deserialize<EricksonLopez.Result.Result>(
            """{"isSuccess":false,"error":{"code":99,"description":true,"type":99999}}""",
            opts);
        fromWrongTypesAndUndefinedEnum.Error.Code.Should().Be("Error.Unknown");
        fromWrongTypesAndUndefinedEnum.Error.Description.Should().Be("Replayed failed Result.");
        fromWrongTypesAndUndefinedEnum.Error.Type.Should().Be(ErrorType.Failure);
    }

    [Fact]
    public void ResultValueJsonConverter_WireFormatsAndEdgeTokens_HandlesSerializationAndGuards()
    {
        var converter = new ResultValueJsonConverter<int>();
        using var ms = new MemoryStream();
        using var writer = new Utf8JsonWriter(ms);
        var opts = new JsonSerializerOptions
        {
            TypeInfoResolver = JsonTypeInfoResolver.Combine(
                new ResultJsonTypeInfoResolver().AddResult<int>(),
                IdempotencyJsonContext.Default),
            ReadCommentHandling = JsonCommentHandling.Skip
        };

        // Guard checks
        Action writeNullWriter = () => converter.Write(null!, Result<int>.Success(1), opts);
        writeNullWriter.Should().Throw<ArgumentNullException>();

        Action writeNullOpts = () => converter.Write(writer, Result<int>.Success(1), null!);
        writeNullOpts.Should().Throw<ArgumentNullException>();

        Action readNullOpts = () =>
        {
            var r = new Utf8JsonReader("{}"u8);
            r.Read();
            converter.Read(ref r, typeof(Result<int>), null!);
        };
        readNullOpts.Should().Throw<ArgumentNullException>();

        Action ctorNullTypeInfo = () => _ = new ResultValueJsonConverter<string>(null!);
        ctorNullTypeInfo.Should().Throw<ArgumentNullException>();

        // Missing inner JsonTypeInfo<Guid> throws NotSupportedException directly from ResultValueJsonConverter
        var guidConverter = new ResultValueJsonConverter<Guid>();
        Action missingInnerWrite = () => guidConverter.Write(writer, Result<Guid>.Success(Guid.NewGuid()), new JsonSerializerOptions());
        missingInnerWrite.Should().Throw<NotSupportedException>()
            .WithMessage("*No JsonTypeInfo<Guid> metadata was registered in JsonSerializerOptions*");

        // Exact Write outputs
        JsonSerializer.Serialize<Result<int>>(default, opts)
            .Should().Be("""{"isUninitialized":true}""");
        JsonSerializer.Serialize(Result<int>.Success(42), opts)
            .Should().Be("""{"isSuccess":true,"isFailure":false,"value":42}""");

        var err = Error.Conflict("Item.Locked", "Locked item");
        var conflictInt = (int)ErrorType.Conflict;
        JsonSerializer.Serialize(Result<int>.Failure(err), opts)
            .Should().Be($$$"""{"isSuccess":false,"isFailure":true,"error":{"code":"Item.Locked","description":"Locked item","type":{{{conflictInt}}}}}""");

        // Read non-object throws JsonException
        Action readScalar = () => JsonSerializer.Deserialize<Result<int>>("42", opts);
        readScalar.Should().Throw<JsonException>().WithMessage("*Expected StartObject token when deserializing Result<T>.*");

        // Empty object / isUninitialized combinations
        var emptyRes = JsonSerializer.Deserialize<Result<int>>("{}", opts);
        emptyRes.IsSuccess.Should().BeFalse();
        emptyRes.IsFailure.Should().BeFalse();

        var uninitFalseOnly = JsonSerializer.Deserialize<Result<int>>("""{"isUninitialized":false}""", opts);
        uninitFalseOnly.IsSuccess.Should().BeFalse();
        uninitFalseOnly.IsFailure.Should().BeFalse();

        var uninitOverridesSuccess = JsonSerializer.Deserialize<Result<int>>("""{"isUninitialized":true,"isSuccess":true,"value":99}""", opts);
        uninitOverridesSuccess.IsSuccess.Should().BeFalse();
        uninitOverridesSuccess.IsFailure.Should().BeFalse();

        // PascalCase + nested unknown property (containing inner isSuccess=false to verify reader.Skip())
        var pascalSuccess = JsonSerializer.Deserialize<Result<int>>(
            """{ "extra": {"isSuccess":false}, "isUninitialized": false, "IsSuccess": true, "Value": 88 }""",
            opts);
        pascalSuccess.IsSuccess.Should().BeTrue();
        pascalSuccess.Value.Should().Be(88);

        // Lowercase value
        var lowerSuccess = JsonSerializer.Deserialize<Result<int>>("""{"isSuccess":true,"value":55}""", opts);
        lowerSuccess.IsSuccess.Should().BeTrue();
        lowerSuccess.Value.Should().Be(55);

        // Non-boolean isSuccess
        var badBool = JsonSerializer.Deserialize<Result<int>>("""{"isSuccess":123}""", opts);
        badBool.IsSuccess.Should().BeFalse();
        badBool.IsFailure.Should().BeFalse();

        // Failure with missing error, non-object array Error (verifying reader.Skip()), PascalCase Error, and lowercase error
        var failMissingErr = JsonSerializer.Deserialize<Result<int>>("""{"isSuccess":false}""", opts);
        failMissingErr.IsFailure.Should().BeTrue();
        failMissingErr.Error.Code.Should().Be("Idempotency.DeserializedFailure");
        failMissingErr.Error.Description.Should().Be("Replayed failed Result<T>.");

        var failArrayErr = JsonSerializer.Deserialize<Result<int>>("""{"Error":[{"isSuccess":true}],"IsSuccess":false}""", opts);
        failArrayErr.IsFailure.Should().BeTrue();
        failArrayErr.Error.Code.Should().Be("Idempotency.DeserializedFailure");

        var failPascalErr = JsonSerializer.Deserialize<Result<int>>(
            $$$"""{"IsSuccess":false,"Error":{"Code":"P.Code","Description":"P.Desc","Type":{{{conflictInt}}}}}""",
            opts);
        failPascalErr.IsFailure.Should().BeTrue();
        failPascalErr.Error.Code.Should().Be("P.Code");
        failPascalErr.Error.Description.Should().Be("P.Desc");
        failPascalErr.Error.Type.Should().Be(ErrorType.Conflict);

        var failLowerErr = JsonSerializer.Deserialize<Result<int>>(
            $$$"""{"isSuccess":false,"error":{"code":"l.code","description":"l.desc","type":{{{conflictInt}}}}}""",
            opts);
        failLowerErr.IsFailure.Should().BeTrue();
        failLowerErr.Error.Code.Should().Be("l.code");
    }

    [Fact]
    public async Task ResultJsonTypeInfoResolver_IdempotencyEngine_RoundTripsAllResultStates()
    {
        var options = new IdempotencyOptions { AllowEmptyTenant = true };
        options.JsonTypeInfoResolvers.Add(new ResultJsonTypeInfoResolver().AddResult<int>());

        var store = new MiniResultTestStore();
        var serializer = SystemTextJsonIdempotencySerializer.Create(options);
        var engine = new IdempotencyEngine(
            store,
            new DefaultIdempotencyPolicy(options),
            serializer,
            new AsyncLocalIdempotencyContextAccessor(),
            NullLogger<IdempotencyEngine>.Instance,
            fallbackCache: null,
            options: options);

        // 1. Successful Result<int> is cached and replayed (1 execution)
        var successRuns = 0;
        var keyOk = new IdempotencyKey("k-res-ok");
        var r1 = await engine.ExecuteAsync(Guid.Empty, "res.test", keyOk, "fp-ok", _ =>
        {
            Interlocked.Increment(ref successRuns);
            return Task.FromResult(Result<int>.Success(777));
        });
        var r2 = await engine.ExecuteAsync(Guid.Empty, "res.test", keyOk, "fp-ok", _ =>
        {
            Interlocked.Increment(ref successRuns);
            return Task.FromResult(Result<int>.Success(999));
        });

        successRuns.Should().Be(1);
        r1.IsSuccess.Should().BeTrue();
        r1.Value.Should().Be(777);
        r2.IsSuccess.Should().BeTrue();
        r2.Value.Should().Be(777);

        // 2. Failed Result<int> is NOT cached as 200 Completed when CacheOnlySuccessResponses = true (re-executes on retry!)
        var failThenSucceedRuns = 0;
        var keyFail = new IdempotencyKey("k-res-fail");
        var f1 = await engine.ExecuteAsync(Guid.Empty, "res.test", keyFail, "fp-fail", _ =>
        {
            var run = Interlocked.Increment(ref failThenSucceedRuns);
            return Task.FromResult(run == 1
                ? Result<int>.Failure(Error.Validation("Order.Invalid", "Transient validation"))
                : Result<int>.Success(42));
        });
        var f2 = await engine.ExecuteAsync(Guid.Empty, "res.test", keyFail, "fp-fail", _ =>
        {
            var run = Interlocked.Increment(ref failThenSucceedRuns);
            return Task.FromResult(Result<int>.Success(run * 100));
        });

        f1.IsFailure.Should().BeTrue();
        f2.IsSuccess.Should().BeTrue();
        f2.Value.Should().Be(200);
        failThenSucceedRuns.Should().Be(2);

        // 3. Direct serializer round-trip of non-generic Result and uninitialized default(Result)
        var okUnit = serializer.Deserialize<EricksonLopez.Result.Result>(serializer.Serialize(EricksonLopez.Result.Result.Success()));
        okUnit.IsSuccess.Should().BeTrue();

        var failUnit = serializer.Deserialize<EricksonLopez.Result.Result>(serializer.Serialize(EricksonLopez.Result.Result.Failure(IdempotencyErrors.LeaseLost("k1"))));
        failUnit.IsFailure.Should().BeTrue();
        failUnit.Error.Code.Should().Be("Idempotency.LeaseLost");

        var uninitUnit = serializer.Deserialize<EricksonLopez.Result.Result>(serializer.Serialize<EricksonLopez.Result.Result>(default));
        uninitUnit.IsSuccess.Should().BeFalse();
        uninitUnit.IsFailure.Should().BeFalse();
    }

    private sealed class MiniResultTestStore : IIdempotencyStore
    {
        private readonly ConcurrentDictionary<string, (IdempotencyStatus Status, stringFpWrapper Fp, Guid Owner, int Ver, CachedIdempotencyResponse? Resp)> _map = new();
        private readonly record struct stringFpWrapper(string Value);

        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            var composite = $"{tenantId:D}:{scope}:{key.Value}";
            if (!_map.TryGetValue(composite, out var existing))
            {
                var owner = Guid.NewGuid();
                _map[composite] = (IdempotencyStatus.Processing, new stringFpWrapper(fingerprint), owner, 1, null);
                return Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, owner, 1, null, null));
            }
            if (existing.Fp.Value != fingerprint)
            {
                return Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.FingerprintMismatch, null, null, null, existing.Fp.Value));
            }
            if (existing.Status == IdempotencyStatus.Completed)
            {
                return Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.CompletedReplay, null, null, existing.Resp, existing.Fp.Value));
            }
            if (existing.Status == IdempotencyStatus.Failed)
            {
                var nextOwner = Guid.NewGuid();
                var nextVer = existing.Ver + 1;
                _map[composite] = (IdempotencyStatus.Processing, existing.Fp, nextOwner, nextVer, null);
                return Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredStale, nextOwner, nextVer, null, null));
            }
            return Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.InFlightConflict, null, null, null, existing.Fp.Value));
        }

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            var composite = $"{tenantId:D}:{scope}:{key.Value}";
            if (_map.TryGetValue(composite, out var existing) && existing.Status == IdempotencyStatus.Processing && existing.Owner == ownerToken && existing.Ver == concurrencyVersion)
            {
                _map[composite] = (IdempotencyStatus.Completed, existing.Fp, ownerToken, concurrencyVersion, new CachedIdempotencyResponse(statusCode, headers, responseBody.ToArray()));
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default)
        {
            var composite = $"{tenantId:D}:{scope}:{key.Value}";
            if (_map.TryGetValue(composite, out var existing) && existing.Status == IdempotencyStatus.Processing && existing.Owner == ownerToken && existing.Ver == concurrencyVersion)
            {
                _map[composite] = (IdempotencyStatus.Failed, existing.Fp, ownerToken, concurrencyVersion, null);
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }
}
