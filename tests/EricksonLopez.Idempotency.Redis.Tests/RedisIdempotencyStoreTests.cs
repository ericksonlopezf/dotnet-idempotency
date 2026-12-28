// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Redis;
using NSubstitute;
using StackExchange.Redis;
using Xunit;

namespace EricksonLopez.Idempotency.Redis.Tests;

public sealed class RedisIdempotencyStoreTests
{
    private readonly IConnectionMultiplexer _multiplexer = Substitute.For<IConnectionMultiplexer>();
    private readonly IDatabase _database = Substitute.For<IDatabase>();
    private readonly RedisIdempotencyOptions _options = new() { KeyPrefix = "test-prefix:" };

    public RedisIdempotencyStoreTests()
    {
        _multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(_database);
    }

    [Fact]
    public void Constructor_NullArguments_ThrowsArgumentNullException()
    {
        var act1 = () => new RedisIdempotencyStore(null!, _options);
        act1.Should().Throw<ArgumentNullException>().WithParameterName("redis");

        var act2 = () => new RedisIdempotencyStore(_multiplexer, null!);
        act2.Should().Throw<ArgumentNullException>().WithParameterName("options");
    }

    [Fact]
    public async Task TryAcquireAsync_WhenScriptReturns1_ReturnsAcquiredNew()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-acquire-1");

        _database.ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Is<RedisKey[]>(k => k[0].ToString() == $"test-prefix:{tenantId}:test-scope:k-acquire-1"),
            Arg.Is<RedisValue[]>(v => v[0].ToString() == "fp-123" && v[2].ToString() == "60000"))
            .Returns(RedisResult.Create(new RedisValue[] { 1, RedisValue.Null, RedisValue.Null, "fp-123" }));

        var result = await store.TryAcquireAsync(
            tenantId,
            "test-scope",
            key,
            "fp-123",
            TimeSpan.FromMinutes(1),
            TimeSpan.FromHours(1));

        result.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        result.IsAcquired.Should().BeTrue();
        result.OwnerToken.Should().NotBeNull();
        result.OwnerToken.Should().NotBe(Guid.Empty);
        result.ConcurrencyVersion.Should().Be(1);
    }

    [Fact]
    public async Task TryAcquireAsync_WhenScriptReturns2_ReturnsCompletedReplayWithDeserializedPayload()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-replay-2");

        var headers = new Dictionary<string, string[]> { ["X-Header"] = new[] { "V1", "V2" } };
        var body = new byte[] { 1, 2, 3, 4 };
        var payloadJson = JsonSerializer.Serialize(
            new RedisResponsePayload(200, headers, body),
            RedisIdempotencyJsonContext.Default.RedisResponsePayload);

        _database.ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Any<RedisKey[]>(),
            Arg.Any<RedisValue[]>())
            .Returns(RedisResult.Create(new RedisValue[] { 2, 200, payloadJson, "fp-replay" }));

        var result = await store.TryAcquireAsync(
            tenantId,
            "test-scope",
            key,
            "fp-replay",
            TimeSpan.FromMinutes(1),
            TimeSpan.FromHours(1));

        result.Status.Should().Be(ClaimResultStatus.CompletedReplay);
        result.IsReplay.Should().BeTrue();
        result.CachedResponse.Should().NotBeNull();
        result.CachedResponse!.StatusCode.Should().Be(200);
        result.CachedResponse.Headers.Should().ContainKey("X-Header");
        result.CachedResponse.Body.ToArray().Should().BeEquivalentTo(body);
    }

    [Fact]
    public async Task TryAcquireAsync_WhenScriptReturns2WithCorruptJsonOrNulls_ThrowsIdempotencyTransientException()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-corrupt-json");

        // 1. Invalid JSON
        _database.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>())
            .Returns(RedisResult.Create(new RedisValue[] { 2, 200, "invalid-json-string", "fp-corrupt" }));

        var act1 = () => store.TryAcquireAsync(tenantId, "test-scope", key, "fp-corrupt", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        await act1.Should().ThrowAsync<EricksonLopez.Idempotency.Exceptions.IdempotencyTransientException>();

        // 2. Null JSON
        _database.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>())
            .Returns(RedisResult.Create(new RedisValue[] { 2, 200, RedisValue.Null, "fp-null" }));

        var act2 = () => store.TryAcquireAsync(tenantId, "test-scope", key, "fp-null", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        await act2.Should().ThrowAsync<EricksonLopez.Idempotency.Exceptions.IdempotencyTransientException>();

        // 3. Null Status Code
        _database.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>())
            .Returns(RedisResult.Create(new RedisValue[] { 2, RedisValue.Null, "{}", "fp-null-status" }));

        var act3 = () => store.TryAcquireAsync(tenantId, "test-scope", key, "fp-null-status", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        await act3.Should().ThrowAsync<EricksonLopez.Idempotency.Exceptions.IdempotencyTransientException>();

        // 4. JSON evaluates to null payload
        _database.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>())
            .Returns(RedisResult.Create(new RedisValue[] { 2, 200, "null", "fp-null-payload" }));

        var act4 = () => store.TryAcquireAsync(tenantId, "test-scope", key, "fp-null-payload", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        await act4.Should().ThrowAsync<EricksonLopez.Idempotency.Exceptions.IdempotencyTransientException>();
    }

    [Fact]
    public async Task TryAcquireAsync_WhenScriptReturns3_ReturnsInFlightConflict()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-inflight-3");

        _database.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>())
            .Returns(RedisResult.Create(new RedisValue[] { 3, RedisValue.Null, RedisValue.Null, "fp-inflight" }));

        var result = await store.TryAcquireAsync(tenantId, "test-scope", key, "fp-inflight", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));

        result.Status.Should().Be(ClaimResultStatus.InFlightConflict);
        result.IsAcquired.Should().BeFalse();
        result.IsReplay.Should().BeFalse();
    }

    [Fact]
    public async Task TryAcquireAsync_WhenScriptReturns4_ReturnsFingerprintMismatch()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-mismatch-4");

        _database.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>())
            .Returns(RedisResult.Create(new RedisValue[] { 4, RedisValue.Null, RedisValue.Null, "existing-fp" }));

        var result = await store.TryAcquireAsync(tenantId, "test-scope", key, "new-fp", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));

        result.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);
        result.ExistingFingerprint.Should().Be("existing-fp");
    }

    [Fact]
    public async Task TryAcquireAsync_WhenScriptReturnsUnexpectedCode_FallsBackToInFlightConflict()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-unexpected");

        _database.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>())
            .Returns(RedisResult.Create(new RedisValue[] { 999, RedisValue.Null, RedisValue.Null, RedisValue.Null }));

        var result = await store.TryAcquireAsync(tenantId, "test-scope", key, "fp", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));

        result.Status.Should().Be(ClaimResultStatus.InFlightConflict);
    }

    [Fact]
    public async Task MarkCompletedAsync_ValidFencing_ExecutesCompleteScriptAndReturnsSuccessBoolean()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-complete");
        var ownerToken = Guid.NewGuid();

        _database.ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Is<RedisKey[]>(k => k[0].ToString() == $"test-prefix:{tenantId}:test-scope:k-complete"),
            Arg.Is<RedisValue[]>(v => v[0].ToString() == ownerToken.ToString() && v[1].ToString() == "200" && v[3].ToString() == "86400000"))
            .Returns(RedisResult.Create(1));

        var success = await store.MarkCompletedAsync(
            tenantId,
            "test-scope",
            key,
            ownerToken,
            concurrencyVersion: 1,
            statusCode: 200,
            headers: new Dictionary<string, string[]>(),
            responseBody: new byte[] { 10, 20 },
            retentionDuration: TimeSpan.FromDays(1));

        success.Should().BeTrue();

        _database.ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Any<RedisKey[]>(),
            Arg.Any<RedisValue[]>())
            .Returns(RedisResult.Create(0));

        var fail = await store.MarkCompletedAsync(
            tenantId,
            "test-scope",
            key,
            ownerToken,
            1,
            200,
            new Dictionary<string, string[]>(),
            ReadOnlyMemory<byte>.Empty,
            TimeSpan.FromDays(1));

        fail.Should().BeFalse();
    }

    [Fact]
    public async Task MarkFailedAsync_ValidFencing_ExecutesFailScriptAndReturnsSuccessBoolean()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-fail");
        var ownerToken = Guid.NewGuid();

        _database.ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Is<RedisKey[]>(k => k[0].ToString() == $"test-prefix:{tenantId}:test-scope:k-fail"),
            Arg.Is<RedisValue[]>(v => v[0].ToString() == ownerToken.ToString()))
            .Returns(RedisResult.Create(1));

        var success = await store.MarkFailedAsync(
            tenantId,
            "test-scope",
            key,
            ownerToken,
            concurrencyVersion: 1);

        success.Should().BeTrue();

        _database.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>())
            .Returns(RedisResult.Create(0));

        var fail = await store.MarkFailedAsync(tenantId, "test-scope", key, ownerToken, 1);
        fail.Should().BeFalse();
    }

    [Fact]
    public async Task CleanupExpiredRecordsAsync_RedisTtlManaged_ReturnsZeroWithoutThrowing()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        var count = await store.CleanupExpiredRecordsAsync(DateTimeOffset.UtcNow, 100);
        count.Should().Be(0);
    }

    [Fact]
    public void RedisResponsePayload_GettersAndSetters_Roundtrip()
    {
        var defaultPayload = new RedisResponsePayload();
        defaultPayload.StatusCode.Should().Be(0);
        defaultPayload.Headers.Should().BeEmpty();
        defaultPayload.Body.Should().BeEmpty();

        var payload1 = new RedisResponsePayload();
        payload1.StatusCode = 201;
        payload1.Headers = new Dictionary<string, string[]> { ["X-Test"] = new[] { "Val" } };
        payload1.Body = new byte[] { 99, 100 };

        payload1.StatusCode.Should().Be(201);
        payload1.Headers.Should().ContainKey("X-Test");
        payload1.Body.Should().BeEquivalentTo(new byte[] { 99, 100 });

        var payload2 = new RedisResponsePayload(404, new Dictionary<string, string[]>(), new byte[] { 1 });
        payload2.StatusCode.Should().Be(404);
        payload2.Body.Should().BeEquivalentTo(new byte[] { 1 });
    }

    [Fact]
    public void CompleteScript_LuaAtomics_ValidatesConcurrencyVersion()
    {
        var script = RedisIdempotencyStore.CompleteScriptText;
        script.Should().Contain("tonumber(redis.call('HGET', key, 'ver') or 0) ~= tonumber(ARGV[5])",
            "FINDING-DB-005: CompleteScript must validate concurrencyVersion to prevent unversioned race conditions");
    }

    [Fact]
    public void FailScript_LuaAtomics_ValidatesVersionAndInFlightStatus()
    {
        var script = RedisIdempotencyStore.FailScriptText;
        script.Should().Contain("tonumber(redis.call('HGET', key, 'ver') or 0) ~= tonumber(ARGV[2])",
            "FINDING-DB-005: FailScript must validate concurrencyVersion");
        script.Should().Contain("redis.call('HGET', key, 'status') ~= 'InFlight'",
            "FINDING-TX-001: FailScript must never overwrite completed records");
    }

    [Fact]
    public void AcquireScript_LuaAtomics_IncrementsVersionOnRetry()
    {
        var script = RedisIdempotencyStore.AcquireScriptText;
        script.Should().Contain("tonumber(map['ver'] or 0)+1",
            "FINDING-MUT-001 & TEST-002: AcquireScript must atomically increment concurrency version on steal");
    }

    [Fact]
    public async Task MarkCompletedAsync_LuaParameters_PassesConcurrencyVersionToScript()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-complete-version");
        var ownerToken = Guid.NewGuid();

        _database.ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Any<RedisKey[]>(),
            Arg.Is<RedisValue[]>(v => v.Length == 5 && v[4].ToString() == "42"))
            .Returns(RedisResult.Create(1));

        var success = await store.MarkCompletedAsync(
            tenantId,
            "test-scope",
            key,
            ownerToken,
            concurrencyVersion: 42,
            statusCode: 200,
            headers: new Dictionary<string, string[]>(),
            responseBody: ReadOnlyMemory<byte>.Empty,
            retentionDuration: TimeSpan.FromDays(1));

        success.Should().BeTrue("MarkCompletedAsync passes concurrency version 42 to script");
    }

    [Fact]
    public async Task MarkFailedAsync_LuaParameters_PassesConcurrencyVersionToScript()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-fail-version");
        var ownerToken = Guid.NewGuid();

        _database.ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Any<RedisKey[]>(),
            Arg.Is<RedisValue[]>(v => v.Length == 2 && v[1].ToString() == "17"))
            .Returns(RedisResult.Create(1));

        var success = await store.MarkFailedAsync(
            tenantId,
            "test-scope",
            key,
            ownerToken,
            concurrencyVersion: 17);

        success.Should().BeTrue("MarkFailedAsync passes concurrency version 17 to script");
    }

    [Fact]
    public void AcquireScript_LuaAtomics_ContainsKeySquattingProtection()
    {
        var script = RedisIdempotencyStore.AcquireScriptText;
        script.Should().Contain("if st == 'Completed' then",
            "FINDING-SEC-007: AcquireScript must evaluate fingerprint mismatch only on completed or in-flight");
        script.Should().Contain("redis.call('HSET', key, 'status', 'InFlight', 'fp', ARGV[1]",
            "FINDING-SEC-007: AcquireScript must update fingerprint on reacquisition/steal");
    }

    [Fact]
    public async Task TryAcquireAsync_WhenStealingFailedLease_ReturnsAcquiredStaleWithIncrementedVersion()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-steal-version");

        _database.ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Any<RedisKey[]>(),
            Arg.Any<RedisValue[]>())
            .Returns(RedisResult.Create(new RedisValue[] { 1, RedisValue.Null, RedisValue.Null, "new-fp", 2 }));

        var result = await store.TryAcquireAsync(
            tenantId,
            "test-scope",
            key,
            "new-fp",
            TimeSpan.FromMinutes(1),
            TimeSpan.FromHours(1));

        result.Status.Should().Be(ClaimResultStatus.AcquiredStale);
        result.IsAcquired.Should().BeTrue();
        result.ConcurrencyVersion.Should().Be(2);
    }

    [Fact]
    public void AcquireScript_LuaAtomics_EnforcesLeasePexpireTtl()
    {
        var script = RedisIdempotencyStore.AcquireScriptText;
        script.Should().Contain("redis.call('PEXPIRE', key, ARGV[3])",
            "FINDING-TEST-004: AcquireScript must set PEXPIRE with the lease TTL in milliseconds (ARGV[3])");
    }

    [Fact]
    public void CompleteScript_LuaAtomics_EnforcesRetentionPexpireTtl()
    {
        var script = RedisIdempotencyStore.CompleteScriptText;
        script.Should().Contain("redis.call('PEXPIRE', key, ARGV[4])",
            "FINDING-TEST-004: CompleteScript must set PEXPIRE with the retention TTL in milliseconds (ARGV[4])");
    }

    [Fact]
    public void FailScript_LuaAtomics_EnforcesFailedPexpireTtl()
    {
        var script = RedisIdempotencyStore.FailScriptText;
        script.Should().Contain("redis.call('PEXPIRE', key, 300000)",
            "FINDING-TEST-004: FailScript must set PEXPIRE with 300000 ms (5 minutes) failed retention");
    }

    [Fact]
    public async Task TryAcquireAsync_LuaParameters_PassesLeaseDurationMillisecondsToScript()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-ttl-acquire");
        var lease = TimeSpan.FromSeconds(45);

        _database.ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Any<RedisKey[]>(),
            Arg.Is<RedisValue[]>(v => v.Length >= 3 && v[2].ToString() == "45000"))
            .Returns(RedisResult.Create(new RedisValue[] { 1, RedisValue.Null, RedisValue.Null, "fp-ttl" }));

        var result = await store.TryAcquireAsync(
            tenantId,
            "ttl-scope",
            key,
            "fp-ttl",
            lease,
            TimeSpan.FromHours(1));

        result.IsAcquired.Should().BeTrue();
    }

    [Fact]
    public async Task MarkCompletedAsync_LuaParameters_PassesRetentionDurationMillisecondsToScript()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-ttl-complete");
        var retention = TimeSpan.FromHours(2);

        _database.ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Any<RedisKey[]>(),
            Arg.Is<RedisValue[]>(v => v.Length == 5 && v[3].ToString() == "7200000"))
            .Returns(RedisResult.Create(1));

        var success = await store.MarkCompletedAsync(
            tenantId,
            "ttl-scope",
            key,
            Guid.NewGuid(),
            concurrencyVersion: 1,
            statusCode: 200,
            headers: new Dictionary<string, string[]>(),
            responseBody: ReadOnlyMemory<byte>.Empty,
            retentionDuration: retention);

        success.Should().BeTrue();
    }
}
