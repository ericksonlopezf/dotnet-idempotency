// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Idempotency.Abstractions.Tests;

public sealed class AbstractionsMutationKillTests
{
    [Fact]
    public void ExecutionResponse_ConstructorAndIsSuccess_EnforcesBoundaryStatusCodes()
    {
        var defaultCtor = new ExecutionResponse { StatusCode = 200 };
        defaultCtor.Headers.Should().BeSameAs(ExecutionResponse.EmptyHeaders);
        defaultCtor.Body.IsEmpty.Should().BeTrue();
        defaultCtor.IsSuccess.Should().BeTrue();

        var nullHeaders = new ExecutionResponse(201, headers: null, body: new byte[] { 1, 2 });
        nullHeaders.Headers.Should().BeSameAs(ExecutionResponse.EmptyHeaders);
        nullHeaders.Body.ToArray().Should().Equal(1, 2);

        new ExecutionResponse(199).IsSuccess.Should().BeFalse();
        new ExecutionResponse(200).IsSuccess.Should().BeTrue();
        new ExecutionResponse(299).IsSuccess.Should().BeTrue();
        new ExecutionResponse(300).IsSuccess.Should().BeFalse();
    }

    [Fact]
    public void IdempotencyOptions_DefaultsAndValidation_EnforcesAllInvariantsAndForbiddenHeaders()
    {
        var options = new IdempotencyOptions();
        options.Enabled.Should().BeTrue();
        options.RequireIdempotencyKey.Should().BeFalse();
        options.AllowEmptyTenant.Should().BeFalse();
        options.EnableSensitiveDataLogging.Should().BeFalse();
        options.DefaultLeaseDuration.Should().Be(TimeSpan.FromSeconds(30));
        options.DefaultRetentionDuration.Should().Be(TimeSpan.FromDays(7));
        options.MaxRequestBodySizeBytes.Should().Be(1024 * 1024);
        options.MaxResponseBodySizeBytes.Should().Be(1024 * 1024);
        options.CommandTimeout.Should().Be(TimeSpan.FromSeconds(10));
        options.HeaderName.Should().Be("Idempotency-Key");
        options.StoreResponseBody.Should().BeTrue();
        options.CacheOnlySuccessResponses.Should().BeTrue();
        options.UseVersionInvariantGenericRequestScopes.Should().BeFalse();

        string[] expectedForbidden =
        [
            "Set-Cookie", "Set-Cookie2", "Authorization", "WWW-Authenticate",
            "Proxy-Authenticate", "Proxy-Authorization", "baggage", "traceparent",
            "tracestate", "Server-Timing", "X-Api-Key", "Date", "Transfer-Encoding",
            "Connection", "Keep-Alive", "Content-Length", "Content-Encoding"
        ];
        IdempotencyOptions.ForbiddenResponseHeaders.Should().Contain(expectedForbidden);
        foreach (var h in expectedForbidden)
        {
            IdempotencyOptions.IsForbiddenHeader(h).Should().BeTrue();
            options.IsHeaderCacheable(h).Should().BeFalse();
        }

        IdempotencyOptions.IsForbiddenHeader(null).Should().BeTrue();
        IdempotencyOptions.IsForbiddenHeader(" ").Should().BeTrue();
        IdempotencyOptions.IsForbiddenHeader(":status").Should().BeTrue();
        IdempotencyOptions.IsForbiddenHeader("X-Safe-Header").Should().BeFalse();

        options.IsHeaderCacheable("X-Safe-Header").Should().BeTrue();
        options.ResponseHeadersBlocklist.Add("X-Custom-Blocked");
        options.IsHeaderCacheable("X-Custom-Blocked").Should().BeFalse();

        options.ResponseHeadersAllowlist.Add("X-Allowed");
        options.IsHeaderCacheable("X-Allowed").Should().BeTrue();
        options.IsHeaderCacheable("X-Other").Should().BeFalse();

        // Mutating boundary checks + message assertions
        var actBadLease = () => options.DefaultLeaseDuration = TimeSpan.Zero;
        actBadLease.Should().Throw<ArgumentOutOfRangeException>().Which.Message.Should().Contain("DefaultLeaseDuration must be greater than");

        var actBadRetention = () => options.DefaultRetentionDuration = TimeSpan.Zero;
        actBadRetention.Should().Throw<ArgumentOutOfRangeException>().Which.Message.Should().Contain("DefaultRetentionDuration must be greater than");

        options.DefaultRetentionDuration = TimeSpan.FromMinutes(1);
        options.DefaultLeaseDuration = TimeSpan.FromMinutes(1); // equality allowed
        options.DefaultLeaseDuration.Should().Be(TimeSpan.FromMinutes(1));
        var actLeaseExceedsRetention = () => options.DefaultLeaseDuration = TimeSpan.FromMinutes(2);
        actLeaseExceedsRetention.Should().Throw<ArgumentException>().Which.Message.Should().Contain("DefaultRetentionDuration must be greater than or equal to");

        var opt2 = new IdempotencyOptions { DefaultLeaseDuration = TimeSpan.FromMinutes(5) };
        opt2.DefaultRetentionDuration = TimeSpan.FromMinutes(5); // equality allowed
        opt2.DefaultRetentionDuration.Should().Be(TimeSpan.FromMinutes(5));
        var actRetentionBelowLease = () => opt2.DefaultRetentionDuration = TimeSpan.FromMinutes(4);
        actRetentionBelowLease.Should().Throw<ArgumentException>().Which.Message.Should().Contain("DefaultRetentionDuration must be greater than or equal to");

        var actReqSize = () => options.MaxRequestBodySizeBytes = 0;
        actReqSize.Should().Throw<ArgumentOutOfRangeException>().Which.Message.Should().Contain("MaxRequestBodySizeBytes must be greater than zero");
        options.MaxRequestBodySizeBytes = 1024;
        options.MaxRequestBodySizeBytes.Should().Be(1024);

        var actResSize = () => options.MaxResponseBodySizeBytes = 0;
        actResSize.Should().Throw<ArgumentOutOfRangeException>().Which.Message.Should().Contain("MaxResponseBodySizeBytes must be greater than zero");
        options.MaxResponseBodySizeBytes = 2048;
        options.MaxResponseBodySizeBytes.Should().Be(2048);

        var actTimeout = () => options.CommandTimeout = TimeSpan.Zero;
        actTimeout.Should().Throw<ArgumentOutOfRangeException>().Which.Message.Should().Contain("CommandTimeout must be greater than");
        options.CommandTimeout = TimeSpan.FromSeconds(5);
        options.CommandTimeout.Should().Be(TimeSpan.FromSeconds(5));

        var actHeader = () => options.HeaderName = " ";
        actHeader.Should().Throw<ArgumentException>().Which.Message.Should().Contain("HeaderName cannot be null");
        options.HeaderName = "X-Idem";
        options.HeaderName.Should().Be("X-Idem");
    }

    [Fact]
    public void StoreResilienceOptions_DefaultProperties_MatchExpectedContract()
    {
        var opts = new StoreResilienceOptions();
        opts.Mode.Should().Be(StoreFailureMode.FailClosedGraceful);
        opts.StoreUnavailableRetryAfterSeconds.Should().Be(5);
        opts.DefaultInFlightRetryAfterSeconds.Should().Be(2);
        opts.EnableFallbackCache.Should().BeTrue();
        opts.FallbackCacheRetention.Should().Be(TimeSpan.FromHours(24));
        opts.MaxFallbackCacheEntries.Should().Be(10_000);
    }

    [Fact]
    public void IdempotencyPipelineResult_FactoriesAndStateProperties_PreserveAllFields()
    {
        var key = new IdempotencyKey("res-key-1");
        var directNullHeaders = new IdempotencyPipelineResult(IdempotencyPipelineOutcome.Executed, 202, null, new byte[] { 9 }, key, "old", "new");
        directNullHeaders.Headers.Should().BeEmpty();
        directNullHeaders.StatusCode.Should().Be(202);
        directNullHeaders.IsReplay.Should().BeFalse();
        directNullHeaders.IsSuccess.Should().BeTrue();
        directNullHeaders.ExistingFingerprint.Should().Be("old");
        directNullHeaders.IncomingFingerprint.Should().Be("new");

        var directWithHeaders = new IdempotencyPipelineResult(
            IdempotencyPipelineOutcome.Executed,
            200,
            new Dictionary<string, string[]> { ["X-Direct"] = ["ok"] });
        directWithHeaders.Headers.Should().ContainKey("X-Direct");

        var actExecNull = () => IdempotencyPipelineResult.FromExecuted(null!);
        actExecNull.Should().Throw<ArgumentNullException>();

        var actUncachedNull = () => IdempotencyPipelineResult.FromUncached(null!);
        actUncachedNull.Should().Throw<ArgumentNullException>();

        var execResp = new ExecutionResponse(201, new Dictionary<string, string[]> { ["X-A"] = ["1"] }, new byte[] { 4, 5 });
        var executed = IdempotencyPipelineResult.FromExecuted(execResp, key);
        executed.Outcome.Should().Be(IdempotencyPipelineOutcome.Executed);
        executed.IsSuccess.Should().BeTrue();
        executed.IsReplay.Should().BeFalse();
        executed.StatusCode.Should().Be(201);
        executed.Headers.Should().ContainKey("X-A");
        executed.Body.ToArray().Should().Equal(4, 5);
        executed.Key.Should().Be(key);

        var uncached = IdempotencyPipelineResult.FromUncached(execResp, key);
        uncached.Outcome.Should().Be(IdempotencyPipelineOutcome.UncachedFailure);
        uncached.IsSuccess.Should().BeFalse();
        uncached.IsReplay.Should().BeFalse();

        var nullReplay = IdempotencyPipelineResult.FromReplay(null, key);
        nullReplay.IsReplay.Should().BeTrue();
        nullReplay.IsSuccess.Should().BeTrue();
        nullReplay.StatusCode.Should().Be(200);
        nullReplay.Headers.Should().BeEmpty();
        nullReplay.Body.IsEmpty.Should().BeTrue();

        var cached = new CachedIdempotencyResponse(204, new Dictionary<string, string[]> { ["X-R"] = ["2"] }, new byte[] { 7 });
        var fullReplay = IdempotencyPipelineResult.FromReplay(cached, key);
        fullReplay.StatusCode.Should().Be(204);
        fullReplay.Headers.Should().ContainKey("X-R");
        fullReplay.Body.ToArray().Should().Equal(7);

        var conflict = IdempotencyPipelineResult.FromConflict(key);
        conflict.Outcome.Should().Be(IdempotencyPipelineOutcome.InFlightConflict);
        conflict.IsSuccess.Should().BeFalse();
        conflict.Key.Should().Be(key);

        var mismatch = IdempotencyPipelineResult.FromFingerprintMismatch(key, "fp1", "fp2");
        mismatch.Outcome.Should().Be(IdempotencyPipelineOutcome.FingerprintMismatch);
        mismatch.IsSuccess.Should().BeFalse();
        mismatch.ExistingFingerprint.Should().Be("fp1");
        mismatch.IncomingFingerprint.Should().Be("fp2");
    }

    [Fact]
    public void IdempotencyScopeAndScopeHasher_ValidationAndNormalization_EnforceLengthAndControlCharInvariants()
    {
        IdempotencyScope.Empty.IsEmpty.Should().BeTrue();
        IdempotencyScope.Empty.Value.Should().BeEmpty();
        IdempotencyScope.Default.IsEmpty.Should().BeFalse();

        var actControlCtor = () => new IdempotencyScope("orders\nscope");
        actControlCtor.Should().Throw<ArgumentException>().Which.Message.Should().Contain("control characters");

        var actControlKey = () => new IdempotencyKey("key\nctrl");
        actControlKey.Should().Throw<ArgumentException>().Which.Message.Should().Contain("control characters");

        IdempotencyScope.TryParse(null, out var p1).Should().BeFalse();
        p1.IsEmpty.Should().BeTrue();
        IdempotencyScope.TryParse("", out _).Should().BeFalse();
        IdempotencyScope.TryParse("   ", out _).Should().BeFalse();
        IdempotencyScope.TryParse(new string('a', 65), out _).Should().BeFalse();
        IdempotencyScope.TryParse("bad\tscope", out _).Should().BeFalse();
        IdempotencyScope.TryParse(new string('a', 64), out var p64).Should().BeTrue();
        p64.Value.Should().HaveLength(64);

        var actNullHasher = () => ScopeHasher.Normalize(" ");
        actNullHasher.Should().Throw<ArgumentException>();

        var exact64 = new string('x', 64);
        ScopeHasher.Normalize(exact64).Should().Be(exact64);

        var mediumRaw = new string('m', 120);
        var expectedMedium = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(mediumRaw)));
        var mediumHash = ScopeHasher.Normalize(mediumRaw);
        mediumHash.Should().Be(expectedMedium);

        var boundary512 = new string('b', 512);
        var expected512 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(boundary512)));
        ScopeHasher.Normalize(boundary512).Should().Be(expected512);

        var large600 = new string('l', 600);
        var expected600 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(large600)));
        ScopeHasher.Normalize(large600).Should().Be(expected600);

        var normalizedScope = IdempotencyScope.CreateNormalized(mediumRaw);
        normalizedScope.Value.Should().Be(expectedMedium);
    }
}
