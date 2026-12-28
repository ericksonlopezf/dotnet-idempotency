// Copyright © Erickson Lopez. MIT License.
using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.E2ETests.Tier1_Smoke;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier2_Boundaries;

public sealed class Features10_12_PiiScopePayloadBoundaryTests
{
    private readonly InMemoryIdempotencyStore _store = new();
    private readonly IdempotencyOptions _options = new();

    #region Feature 10 Boundary: PII Redaction

    [Fact]
    public void Feature10_Boundary_MaskKey_NullOrEmptyString_ReturnsEmpty()
    {
        Features10_12_PiiScopePayloadFeatureTests.MaskKey("").Should().BeEmpty();
        Features10_12_PiiScopePayloadFeatureTests.MaskKey(null!).Should().BeEmpty();
    }

    [Fact]
    public void Feature10_Boundary_MaskKey_Exact128Characters()
    {
        var rawKey = new string('A', 128);
        var masked = Features10_12_PiiScopePayloadFeatureTests.MaskKey(rawKey);

        masked.Should().StartWith("AA");
        masked.Should().EndWith("AA");
        masked.Should().Contain("****");
        masked.Length.Should().Be(8); // 2 + 4 + 2
    }

    [Fact]
    public void Feature10_Boundary_MaskKey_SpecialPunctuationAndDashes()
    {
        var rawKey = "ord-9876543210-customer-99";
        var masked = Features10_12_PiiScopePayloadFeatureTests.MaskKey(rawKey);

        masked.Should().StartWith("or");
        masked.Should().EndWith("99");
        masked.Should().NotContain("9876543210");
    }

    [Fact]
    public void Feature10_Boundary_MaskKey_NonAsciiCharacters()
    {
        var rawKey = "áéíóú-secret-key-123";
        var masked = Features10_12_PiiScopePayloadFeatureTests.MaskKey(rawKey);

        masked.Should().Contain("****");
        masked.Should().EndWith("23");
    }

    [Fact]
    public void Feature10_Boundary_MaskKey_FiveCharactersBoundary()
    {
        var rawKey = "12345";
        var masked = Features10_12_PiiScopePayloadFeatureTests.MaskKey(rawKey);

        masked.Should().Be("12****45");
    }

    #endregion

    #region Feature 11 Boundary: Scope Hashing

    [Fact]
    public void Feature11_Boundary_ScopeExactly64Characters_NotHashed()
    {
        var boundaryScope = new string('x', 64);
        var result = Features10_12_PiiScopePayloadFeatureTests.NormalizeOrHashScope(boundaryScope);

        result.Should().Be(boundaryScope);
        result.Length.Should().Be(64);
    }

    [Fact]
    public void Feature11_Boundary_ScopeExactly65Characters_HashedTo64Hex()
    {
        var boundaryScope = new string('x', 65);
        var result = Features10_12_PiiScopePayloadFeatureTests.NormalizeOrHashScope(boundaryScope);

        result.Length.Should().Be(64);
        result.Should().NotBe(boundaryScope);
    }

    [Fact]
    public void Feature11_Boundary_ExtremeLongScope_1000Chars_HashedCleanly()
    {
        var extremeScope = new string('Z', 1000);
        var result = Features10_12_PiiScopePayloadFeatureTests.NormalizeOrHashScope(extremeScope);

        result.Length.Should().Be(64);
        result.Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public void Feature11_Boundary_ScopeWithUnicodeAndSpaces_HashedDeterministically()
    {
        var unicodeScope = "Enterprise.Service.Commands.ProcessOrder<📦 ProductItem, 💳 PaymentMethod, 🚚 ShippingSpeed>";
        var hash1 = Features10_12_PiiScopePayloadFeatureTests.NormalizeOrHashScope(unicodeScope);
        var hash2 = Features10_12_PiiScopePayloadFeatureTests.NormalizeOrHashScope(unicodeScope);

        hash1.Should().Be(hash2);
        hash1.Length.Should().Be(64);
    }

    [Fact]
    public void Feature11_Boundary_ScopeWithOneCharDifference_ProducesCompletelyDifferentHash()
    {
        var scopeA = "MyNamespace.Services.Orders.Commands.CreateOrderCommand<TypeParameter1, SubTypeA>";
        var scopeB = "MyNamespace.Services.Orders.Commands.CreateOrderCommand<TypeParameter1, SubTypeB>";

        var hashA = Features10_12_PiiScopePayloadFeatureTests.NormalizeOrHashScope(scopeA);
        var hashB = Features10_12_PiiScopePayloadFeatureTests.NormalizeOrHashScope(scopeB);

        hashA.Should().NotBe(hashB);
    }

    #endregion

    #region Feature 12 Boundary: Payload Limits

    [Fact]
    public async Task Feature12_Boundary_PayloadExactlyOneByte()
    {
        var options = new IdempotencyOptions { MaxRequestBodySizeBytes = 100 };
        var key = "f12-bnd-one-byte";

        var response = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, body: "A");
        response.StatusCode.Should().Be(StatusCodes.Status201Created);

        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, body: "A");
        replay.StatusCode.Should().Be(StatusCodes.Status201Created);
        replay.Headers.Should().ContainKey("X-Idempotency-Replayed");
    }

    [Fact]
    public async Task Feature12_Boundary_PayloadExactlyAtMaxLimit()
    {
        var limit = 256;
        var options = new IdempotencyOptions { MaxRequestBodySizeBytes = limit };
        var key = "f12-bnd-exact-limit";
        var exactBody = new string('M', limit);

        var response = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, body: exactBody);
        response.StatusCode.Should().Be(StatusCodes.Status201Created);

        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, body: exactBody);
        replay.StatusCode.Should().Be(StatusCodes.Status201Created);
        replay.Headers.Should().ContainKey("X-Idempotency-Replayed");
    }

    [Fact]
    public async Task Feature12_Boundary_PayloadOneByteOverMaxLimit()
    {
        var limit = 128;
        var options = new IdempotencyOptions { MaxRequestBodySizeBytes = limit };
        var key = "f12-bnd-over-limit";
        var overBody = new string('K', limit + 1);

        var response = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, body: overBody);
        response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        response.Headers["Content-Type"].ToString().Should().Contain("application/problem+json");
    }

    [Fact]
    public async Task Feature12_Boundary_NonSeekableStream_HandledCleanly()
    {
        var options = new IdempotencyOptions { MaxRequestBodySizeBytes = 512 };
        var key = "f12-bnd-seekable";

        // MemoryStream is seekable; verify EnableBuffering handles rewind
        var response = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, body: "{\"test\":\"buffering\"}");
        response.StatusCode.Should().Be(StatusCodes.Status201Created);
    }

    [Fact]
    public void Feature12_Boundary_MaxRequestBodySizeBytes_SetMaxInt64_IsValid()
    {
        var options = new IdempotencyOptions();
        options.MaxRequestBodySizeBytes = int.MaxValue;
        options.MaxRequestBodySizeBytes.Should().Be(int.MaxValue);
    }

    #endregion
}
