// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Exceptions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using StackExchange.Redis;
using Xunit;

namespace EricksonLopez.Idempotency.Redis.Tests;

/// <summary>
/// Regression tests verifying remediation of forensic audit findings in <see cref="RedisIdempotencyStore"/>
/// (FND-ABS-001, FND-REDIS-001, FND-REDIS-002).
/// </summary>
public sealed class ForensicAuditRedisRegressionTests
{
    private readonly IConnectionMultiplexer _multiplexer = Substitute.For<IConnectionMultiplexer>();
    private readonly IDatabase _database = Substitute.For<IDatabase>();
    private readonly RedisIdempotencyOptions _options = new() { KeyPrefix = "test-prefix:" };

    public ForensicAuditRedisRegressionTests()
    {
        _multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(_database);
    }

    [Fact]
    public async Task TryAcquireAsync_WithColonDelimiterInScopeAndKey_ProducesDistinctCollisionFreeRedisKeys()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        var tenantId = Guid.NewGuid();
        var observedKeys = new List<string>();

        _database.ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Do<RedisKey[]>(k => observedKeys.Add(k[0].ToString())),
            Arg.Any<RedisValue[]>())
            .Returns(RedisResult.Create(new RedisValue[] { 1, RedisValue.Null, RedisValue.Null, "fp-1" }));

        await store.TryAcquireAsync(tenantId, "a:b", new IdempotencyKey("c"), "fp-1", TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10));
        await store.TryAcquireAsync(tenantId, "a", new IdempotencyKey("b:c"), "fp-2", TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10));

        observedKeys.Should().HaveCount(2);
        observedKeys[0].Should().NotBe(observedKeys[1], "Bijective scope escaping must prevent Redis key collision across ('a:b','c') vs ('a','b:c')");
    }

    [Fact]
    public async Task TryAcquireAsync_And_MarkCompletedAsync_ClampSubMillisecondPositiveDurationsToAtLeast1Ms()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        var tenantId = Guid.NewGuid();
        RedisValue[]? capturedAcquireValues = null;
        RedisValue[]? capturedCompleteValues = null;

        _database.ScriptEvaluateAsync(
            Arg.Is<string>(s => s.Contains("HGETALL")),
            Arg.Any<RedisKey[]>(),
            Arg.Do<RedisValue[]>(v => capturedAcquireValues = v))
            .Returns(RedisResult.Create(new RedisValue[] { 1, RedisValue.Null, RedisValue.Null, "fp-subms" }));

        _database.ScriptEvaluateAsync(
            Arg.Is<string>(s => s.Contains("'Completed'")),
            Arg.Any<RedisKey[]>(),
            Arg.Do<RedisValue[]>(v => capturedCompleteValues = v))
            .Returns(RedisResult.Create(1));

        await store.TryAcquireAsync(
            tenantId, "orders", new IdempotencyKey("k-subms"), "fp-subms",
            leaseDuration: TimeSpan.FromTicks(500),
            retentionDuration: TimeSpan.FromTicks(500));

        await store.MarkCompletedAsync(
            tenantId, "orders", new IdempotencyKey("k-subms"), Guid.NewGuid(), 1, 200,
            new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty,
            retentionDuration: TimeSpan.FromTicks(500));

        ((long)capturedAcquireValues![2]).Should().BeGreaterThanOrEqualTo(1L, "PEXPIRE <= 0 immediately deletes the key in Redis");
        ((long)capturedCompleteValues![3]).Should().BeGreaterThanOrEqualTo(1L);
    }

    [Fact]
    public async Task TryAcquireAsync_WhenRedisThrowsRedisConnectionException_WrapsInIdempotencyTransientException()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        _database.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>())
            .ThrowsAsync(new RedisException("Simulated Redis network outage"));

        var act = () => store.TryAcquireAsync(
            Guid.NewGuid(), "orders", new IdempotencyKey("k-outage"), "fp-1", TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));

        await act.Should().ThrowAsync<IdempotencyTransientException>();
    }

    [Fact]
    public async Task TryAcquireAsync_WithCancelledToken_ThrowsOperationCanceledExceptionWithoutCallingRedis()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => store.TryAcquireAsync(
            Guid.NewGuid(), "orders", new IdempotencyKey("k-cancel"), "fp-1", TimeSpan.FromSeconds(30), TimeSpan.FromHours(1), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await _database.DidNotReceive().ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>());
    }

    [Fact]
    public async Task TryAcquireAsync_WhenCompletedRecordPayloadIsCorrupted_ThrowsIdempotencyTransientExceptionInsteadOfForgingEmptyReplay()
    {
        var store = new RedisIdempotencyStore(_multiplexer, _options);
        _database.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>())
            .Returns(RedisResult.Create(new RedisValue[] { 2, 201, "{corrupted-json", "fp-1" }));

        var act = () => store.TryAcquireAsync(
            Guid.NewGuid(), "orders", new IdempotencyKey("k-corrupt-fnd-redis-001"), "fp-1", TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));

        await act.Should().ThrowAsync<IdempotencyTransientException>(
            "FND-REDIS-001 (INV-09, FW-12): Corrupted Completed payload in Redis must fail closed via IdempotencyTransientException rather than forging an empty 200 OK replay");
    }
}
