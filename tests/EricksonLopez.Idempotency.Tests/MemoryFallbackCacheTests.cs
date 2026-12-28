// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Text;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Idempotency.Tests;

public sealed class MemoryFallbackCacheTests
{
    [Fact]
    public void Set_And_TryGet_Should_Retrieve_Cached_Response()
    {
        var timeProvider = new ManualTimeProvider();
        var cache = new MemoryFallbackCache(timeProvider, maxCapacity: 100);

        var headers = new Dictionary<string, string[]>
        {
            ["Content-Type"] = ["application/json"]
        };
        var body = Encoding.UTF8.GetBytes("{\"success\":true}");
        var entry = new FallbackCacheEntry(
            "fingerprint-123",
            200,
            headers,
            body,
            timeProvider.GetUtcNow(),
            timeProvider.GetUtcNow().AddHours(1));

        cache.Set("test-key", entry, TimeSpan.FromHours(1));

        var found = cache.TryGet("test-key", out var retrieved);

        found.Should().BeTrue();
        retrieved.Should().NotBeNull();
        retrieved!.StatusCode.Should().Be(200);
        retrieved.Fingerprint.Should().Be("fingerprint-123");
        Encoding.UTF8.GetString(retrieved.Body.Span).Should().Be("{\"success\":true}");
    }

    [Fact]
    public void TryGet_Expired_Entry_Should_Return_False()
    {
        var timeProvider = new ManualTimeProvider();
        var cache = new MemoryFallbackCache(timeProvider, maxCapacity: 100);

        var entry = new FallbackCacheEntry(
            "fp",
            201,
            new Dictionary<string, string[]>(),
            Encoding.UTF8.GetBytes("payload"),
            timeProvider.GetUtcNow(),
            timeProvider.GetUtcNow().AddMinutes(5));

        cache.Set("expiring-key", entry, TimeSpan.FromMinutes(5));

        timeProvider.Advance(TimeSpan.FromMinutes(6));

        var found = cache.TryGet("expiring-key", out var retrieved);

        found.Should().BeFalse();
        retrieved.Should().BeNull();
    }

    [Fact]
    public void Capacity_Limit_Should_Evict_Oldest_Entries()
    {
        var timeProvider = new ManualTimeProvider();
        var cache = new MemoryFallbackCache(timeProvider, maxCapacity: 10);

        for (var i = 0; i < 10; i++)
        {
            var entry = new FallbackCacheEntry(
                $"fp-{i}",
                200,
                new Dictionary<string, string[]>(),
                ReadOnlyMemory<byte>.Empty,
                timeProvider.GetUtcNow(),
                timeProvider.GetUtcNow().AddHours(1));

            cache.Set($"key-{i}", entry, TimeSpan.FromHours(1));
            timeProvider.Advance(TimeSpan.FromSeconds(1));
        }

        var overflowEntry = new FallbackCacheEntry(
            "fp-10",
            200,
            new Dictionary<string, string[]>(),
            ReadOnlyMemory<byte>.Empty,
            timeProvider.GetUtcNow(),
            timeProvider.GetUtcNow().AddHours(1));

        cache.Set("key-10", overflowEntry, TimeSpan.FromHours(1));

        cache.TryGet("key-0", out _).Should().BeFalse();
        cache.TryGet("key-10", out var overflowRetrieved).Should().BeTrue();
        overflowRetrieved.Should().NotBeNull();
    }

    [Fact]
    public void TryAcquire_And_Release_Should_Manage_Lease_Correctly()
    {
        var timeProvider = new ManualTimeProvider();
        var cache = new MemoryFallbackCache(timeProvider);

        var acquired = cache.TryAcquire("lease-key", "fp-1", TimeSpan.FromSeconds(30), out var token);
        acquired.Should().BeTrue();
        token.Should().NotBe(Guid.Empty);

        var secondAcquire = cache.TryAcquire("lease-key", "fp-1", TimeSpan.FromSeconds(30), out var secondToken);
        secondAcquire.Should().BeFalse();
        secondToken.Should().Be(Guid.Empty);

        cache.Release("lease-key", token);

        var reacquired = cache.TryAcquire("lease-key", "fp-1", TimeSpan.FromSeconds(30), out var thirdToken);
        reacquired.Should().BeTrue();
        thirdToken.Should().NotBe(Guid.Empty);
    }

    [Fact]
    public void TryAcquire_When_Completed_Should_Fail()
    {
        var timeProvider = new ManualTimeProvider();
        var cache = new MemoryFallbackCache(timeProvider);

        var entry = new FallbackCacheEntry(
            "fp-completed",
            200,
            new Dictionary<string, string[]>(),
            ReadOnlyMemory<byte>.Empty,
            timeProvider.GetUtcNow(),
            timeProvider.GetUtcNow().AddHours(1));

        cache.Set("completed-key", entry, TimeSpan.FromHours(1));

        var acquired = cache.TryAcquire("completed-key", "fp-completed", TimeSpan.FromSeconds(30), out var token);
        acquired.Should().BeFalse();
        token.Should().Be(Guid.Empty);
    }

    [Fact]
    public void Remove_And_Clear_Should_Evict_Entries()
    {
        var cache = new MemoryFallbackCache();
        var entry = new FallbackCacheEntry(
            "fp",
            200,
            new Dictionary<string, string[]>(),
            ReadOnlyMemory<byte>.Empty,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddHours(1));

        cache.Set("k1", entry, TimeSpan.FromHours(1));
        cache.Set("k2", entry, TimeSpan.FromHours(1));

        cache.Remove("k1");
        cache.TryGet("k1", out _).Should().BeFalse();
        cache.TryGet("k2", out _).Should().BeTrue();

        cache.Clear();
        cache.TryGet("k2", out _).Should().BeFalse();
    }
}
