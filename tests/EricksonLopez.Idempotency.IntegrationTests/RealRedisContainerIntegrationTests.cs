// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading.Tasks;
using EricksonLopez.Idempotency.Redis;
using StackExchange.Redis;
using Testcontainers.Redis;
using Xunit;

namespace EricksonLopez.Idempotency.IntegrationTests;

[Trait("Category", "DockerIntegration")]
public sealed class RealRedisContainerIntegrationTests : IAsyncLifetime
{
    private RedisContainer? _container;
    private IConnectionMultiplexer? _multiplexer;

    public async Task InitializeAsync()
    {
        _container = new RedisBuilder("redis:7-alpine").Build();
        await _container.StartAsync();
        _multiplexer = await ConnectionMultiplexer.ConnectAsync(_container.GetConnectionString());
    }

    public async Task DisposeAsync()
    {
        if (_multiplexer is not null)
        {
            await _multiplexer.DisposeAsync();
        }

        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    [Fact]
    public async Task RedisStore_CoreAndConcurrencyContract_SatisfiesRealEngineInvariants()
    {
        var options = new RedisIdempotencyOptions
        {
            KeyPrefix = $"idem-test-{Guid.NewGuid():N}:",
            FailedRecordTtl = TimeSpan.FromMinutes(2)
        };
        var store = new RedisIdempotencyStore(_multiplexer!, options);

        // Redis deletes expired records natively via PEXPIRE TTL rather than CleanupExpiredRecordsAsync
        // and recreates expired lease keys at concurrencyVersion = 1 (ownerToken still rejects zombie writes).
        await ContainerStoreContractVerifier.VerifyCoreAndConcurrencyContractAsync(
            store,
            supportsServerSideExpiredCleanup: false,
            expectsStaleReacquireIncrementedVersion: false);
    }
}
