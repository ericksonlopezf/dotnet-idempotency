// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Text;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier1_Smoke;

public sealed record SampleOrderDto(string OrderId, decimal Amount, List<string> Items);

public sealed class FingerprintAndSerializerSmokeTests
{
    private readonly IdempotencyFingerprintHasher _hasher = new();
    private readonly SystemTextJsonIdempotencySerializer _serializer = new();

    [Fact]
    public void Hasher_IdenticalPayloads_ProduceIdenticalFingerprints()
    {
        var body1 = Encoding.UTF8.GetBytes("{\"orderId\":\"101\",\"amount\":49.99}");
        var body2 = Encoding.UTF8.GetBytes("{\"orderId\":\"101\",\"amount\":49.99}");

        var hash1 = _hasher.GenerateFingerprint("POST", "/orders", "tenant-alpha", "user-1", body1);
        var hash2 = _hasher.GenerateFingerprint("POST", "/orders", "tenant-alpha", "user-1", body2);

        hash1.Should().Be(hash2);
        hash1.Length.Should().Be(64);
    }

    [Fact]
    public void Hasher_DifferentPayloads_ProduceDifferentFingerprints()
    {
        var body1 = Encoding.UTF8.GetBytes("{\"orderId\":\"101\",\"amount\":49.99}");
        var body2 = Encoding.UTF8.GetBytes("{\"orderId\":\"101\",\"amount\":50.00}");

        var hash1 = _hasher.GenerateFingerprint("POST", "/orders", "tenant-alpha", "user-1", body1);
        var hash2 = _hasher.GenerateFingerprint("POST", "/orders", "tenant-alpha", "user-1", body2);

        hash1.Should().NotBe(hash2);
    }

    [Fact]
    public void Hasher_EmptyOrNullPayload_ProducesDeterministicHash()
    {
        var hash1 = _hasher.GenerateFingerprint("DELETE", "/orders/101", "tenant-alpha", null, ReadOnlySpan<byte>.Empty);
        var hash2 = _hasher.GenerateFingerprint("DELETE", "/orders/101", "tenant-alpha", null, ReadOnlySpan<byte>.Empty);

        hash1.Should().Be(hash2);
        hash1.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Serializer_RoundTripObject_PreservesData()
    {
        var original = new SampleOrderDto("ord-442", 129.50m, new List<string> { "item-1", "item-2" });

        var bytes = _serializer.Serialize(original);
        var restored = _serializer.Deserialize<SampleOrderDto>(bytes);

        restored.Should().NotBeNull();
        restored!.OrderId.Should().Be("ord-442");
        restored.Amount.Should().Be(129.50m);
        restored.Items.Should().Equal("item-1", "item-2");
    }

    [Fact]
    public void Serializer_CachedResponse_PreservesHeadersAndBody()
    {
        var headers = new Dictionary<string, string[]>
        {
            ["Content-Type"] = new[] { "application/json" },
            ["X-Trace-Id"] = new[] { "trace-xyz-999" }
        };
        var body = Encoding.UTF8.GetBytes("{\"status\":\"shipped\"}");
        var original = new CachedIdempotencyResponse(200, headers, body);

        var bytes = _serializer.Serialize(original);
        var restored = _serializer.Deserialize<CachedIdempotencyResponse>(bytes);

        restored.Should().NotBeNull();
        restored!.StatusCode.Should().Be(200);
        restored.Headers["X-Trace-Id"].Should().Contain("trace-xyz-999");
        Encoding.UTF8.GetString(restored.Body.Span).Should().Be("{\"status\":\"shipped\"}");
    }
}
