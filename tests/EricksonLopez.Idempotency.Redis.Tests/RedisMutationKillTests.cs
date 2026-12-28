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

public sealed class RedisMutationKillTests
{
    private readonly IConnectionMultiplexer _multiplexer = Substitute.For<IConnectionMultiplexer>();
    private readonly IDatabase _database = Substitute.For<IDatabase>();

    public RedisMutationKillTests()
    {
        _multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(_database);
    }

    [Fact]
    public async Task MarkCompletedAsync_WhenRedisThrowsTransientException_WrapsAsIdempotencyTransientException()
    {
        var store = new RedisIdempotencyStore(_multiplexer, new RedisIdempotencyOptions());
        _database.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>())
            .ThrowsAsync(new RedisTimeoutException(CommandFlags.None, "timeout", CommandStatus.WaitingToBeSent));

        var act = () => store.MarkCompletedAsync(
            Guid.NewGuid(), "orders", new IdempotencyKey("k1"), Guid.NewGuid(), 1,
            200, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty, TimeSpan.FromMinutes(1));
        (await act.Should().ThrowAsync<IdempotencyTransientException>())
            .Which.Message.Should().Contain("Redis");
    }

    [Fact]
    public async Task MarkFailedAsync_WhenRedisThrowsTransientException_WrapsAsIdempotencyTransientException()
    {
        var store = new RedisIdempotencyStore(_multiplexer, new RedisIdempotencyOptions());
        _database.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>())
            .ThrowsAsync(new RedisException("down"));

        var act = () => store.MarkFailedAsync(
            Guid.NewGuid(), "orders", new IdempotencyKey("k2"), Guid.NewGuid(), 1);
        (await act.Should().ThrowAsync<IdempotencyTransientException>())
            .Which.Message.Should().Contain("Redis");
    }

    [Fact]
    public async Task MarkFailedAsync_CustomAndDefaultFailedRecordTtl_PassesExpectedArgumentArray()
    {
        var muxDefault = Substitute.For<IConnectionMultiplexer>();
        var dbDefault = Substitute.For<IDatabase>();
        muxDefault.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(dbDefault);

        var defaultStore = new RedisIdempotencyStore(muxDefault, new RedisIdempotencyOptions());
        dbDefault.ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Any<RedisKey[]>(),
            Arg.Is<RedisValue[]>(v => v.Length == 2),
            Arg.Any<CommandFlags>())
            .Returns(RedisResult.Create(1));

        var okDefault = await defaultStore.MarkFailedAsync(Guid.NewGuid(), "orders", new IdempotencyKey("k-def"), Guid.NewGuid(), 1);
        okDefault.Should().BeTrue();
        await dbDefault.Received(1).ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Any<RedisKey[]>(),
            Arg.Is<RedisValue[]>(v => v.Length == 2),
            Arg.Any<CommandFlags>());

        var muxCustom = Substitute.For<IConnectionMultiplexer>();
        var dbCustom = Substitute.For<IDatabase>();
        muxCustom.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(dbCustom);

        var customStore = new RedisIdempotencyStore(muxCustom, new RedisIdempotencyOptions { FailedRecordTtl = TimeSpan.FromMilliseconds(250) });
        dbCustom.ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Any<RedisKey[]>(),
            Arg.Is<RedisValue[]>(v => v.Length == 3 && v[2].ToString() == "250"),
            Arg.Any<CommandFlags>())
            .Returns(RedisResult.Create(1));

        var okCustom = await customStore.MarkFailedAsync(Guid.NewGuid(), "orders", new IdempotencyKey("k-cust"), Guid.NewGuid(), 1);
        okCustom.Should().BeTrue();
        await dbCustom.Received(1).ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Any<RedisKey[]>(),
            Arg.Is<RedisValue[]>(v => v.Length == 3 && v[2].ToString() == "250"),
            Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task BuildKey_CleanAndDelimitedScopes_FormatsExactColonSeparatedRedisKey()
    {
        var store = new RedisIdempotencyStore(_multiplexer, new RedisIdempotencyOptions { KeyPrefix = "p:" });
        var tenantId = Guid.NewGuid();

        _database.ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Is<RedisKey[]>(k => k[0].ToString() == $"p:{tenantId:D}:%3Aorders%25v1:k-esc"),
            Arg.Any<RedisValue[]>(),
            Arg.Any<CommandFlags>())
            .Returns(RedisResult.Create(1));

        var okDelim = await store.MarkFailedAsync(tenantId, ":orders%v1", new IdempotencyKey("k-esc"), Guid.NewGuid(), 1);
        okDelim.Should().BeTrue();

        _database.ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Is<RedisKey[]>(k => k[0].ToString() == $"p:{tenantId:D}:clean:k-clean"),
            Arg.Any<RedisValue[]>(),
            Arg.Any<CommandFlags>())
            .Returns(RedisResult.Create(1));

        var okClean = await store.MarkFailedAsync(tenantId, "clean", new IdempotencyKey("k-clean"), Guid.NewGuid(), 1);
        okClean.Should().BeTrue();
    }

    [Fact]
    public async Task TryAcquireAsync_CorruptedOrMissingCachedPayload_ThrowsWithDescriptiveMessage()
    {
        var store = new RedisIdempotencyStore(_multiplexer, new RedisIdempotencyOptions());
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-bad-payload");

        _database.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>())
            .Returns(RedisResult.Create(new RedisValue[] { 2, 200, "{not-valid-json", "fp" }));
        var actBadJson = () => store.TryAcquireAsync(tenantId, "orders", key, "fp", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        (await actBadJson.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("corrupted JSON");

        _database.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>())
            .Returns(RedisResult.Create(new RedisValue[] { 2, 200, RedisValue.Null, "fp" }));
        var actNullJson = () => store.TryAcquireAsync(tenantId, "orders", key, "fp", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        (await actNullJson.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("missing");

        _database.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>())
            .Returns(RedisResult.Create(new RedisValue[] { 2, 200, "null", "fp" }));
        var actNullPayload = () => store.TryAcquireAsync(tenantId, "orders", key, "fp", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        (await actNullPayload.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().Contain("null response payload");
    }

    [Fact]
    public async Task CancellationToken_WhenCancelledBeforeInvocation_ThrowsOperationCanceledException()
    {
        var store = new RedisIdempotencyStore(_multiplexer, new RedisIdempotencyOptions());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var actComp = () => store.MarkCompletedAsync(
            Guid.NewGuid(), "orders", new IdempotencyKey("k"), Guid.NewGuid(), 1,
            200, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty, TimeSpan.FromSeconds(10), cts.Token);
        await actComp.Should().ThrowAsync<OperationCanceledException>();

        var actFail = () => store.MarkFailedAsync(
            Guid.NewGuid(), "orders", new IdempotencyKey("k"), Guid.NewGuid(), 1, cts.Token);
        await actFail.Should().ThrowAsync<OperationCanceledException>();

        var actClean = () => store.CleanupExpiredRecordsAsync(DateTimeOffset.UtcNow, 10, cts.Token);
        await actClean.Should().ThrowAsync<OperationCanceledException>();
    }
}
