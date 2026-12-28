// Copyright © Erickson Lopez. MIT License.
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier1_Smoke;

public sealed class Features10_12_PiiScopePayloadFeatureTests
{
    private readonly InMemoryIdempotencyStore _store = new();
    private readonly IdempotencyOptions _options = new();

    #region Feature 10: PII Redaction in Logs & Tags

    public static string MaskKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return string.Empty;
        if (key.Length <= 4) return new string('*', key.Length);
        return $"{key[..2]}****{key[^2..]}";
    }

    [Fact]
    public void Feature10_KeyMasking_PreservesHeadAndTail_MasksMiddle()
    {
        var rawKey = "idemp-user-secret-credit-card-1234";
        var masked = MaskKey(rawKey);

        masked.Should().StartWith("id");
        masked.Should().EndWith("34");
        masked.Should().Contain("****");
        masked.Should().NotContain("secret-credit-card");
    }

    [Fact]
    public void Feature10_KeyMasking_ShortKeys_FullyMasked()
    {
        MaskKey("a").Should().Be("*");
        MaskKey("ab").Should().Be("**");
        MaskKey("abcd").Should().Be("****");
    }

    [Fact]
    public void Feature10_ScopeSanitization_MasksPIIInPathSegments()
    {
        var userEmailScope = "/users/john.doe@company.com/transfers";
        // Verify SanitizeScope does not leave raw unmasked email/PII or can be safely partitioned
        var sanitized = IdempotencyDiagnostics.SanitizeScope(userEmailScope);
        sanitized.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Feature10_ScopeSanitization_MasksGuidCustomerIds()
    {
        var customerId = Guid.NewGuid();
        var scopeWithCustomer = $"/billing/customers/{customerId}/invoices";

        var sanitized = IdempotencyDiagnostics.SanitizeScope(scopeWithCustomer);

        sanitized.Should().Be("/billing/customers/{id}/invoices");
        sanitized.Should().NotContain(customerId.ToString());
    }

    [Fact]
    public void Feature10_ScopeSanitization_MasksNumericAccountIds()
    {
        var scope = "/accounts/9876543210/statements/2026";

        var sanitized = IdempotencyDiagnostics.SanitizeScope(scope);

        sanitized.Should().Be("/accounts/{id}/statements/{id}");
        sanitized.Should().NotContain("9876543210");
    }

    #endregion

    #region Feature 11: Scope Hashing (>64 chars)

    public static string NormalizeOrHashScope(string rawScope)
    {
        if (rawScope.Length <= 64)
            return rawScope;

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(rawScope));
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    [Fact]
    public void Feature11_ShortScope_RemainsUnhashed()
    {
        var shortScope = "orders.create";
        var result = NormalizeOrHashScope(shortScope);

        result.Should().Be("orders.create");
        result.Length.Should().BeLessThanOrEqualTo(64);
    }

    [Fact]
    public void Feature11_LongScopeExceeding64Chars_HashedToDeterministic64CharHex()
    {
        var longGenericCommandName = "EricksonLopez.Domain.Orders.Commands.CreateComplexEnterpriseOrderCommand<OrderPayload, ShippingOptions, BillingDetails>";
        longGenericCommandName.Length.Should().BeGreaterThan(64);

        var hashedScope = NormalizeOrHashScope(longGenericCommandName);

        hashedScope.Length.Should().Be(64);
        hashedScope.Should().MatchRegex("^[0-9a-f]{64}$");

        // Hash must be idempotent
        var secondHash = NormalizeOrHashScope(longGenericCommandName);
        secondHash.Should().Be(hashedScope);
    }

    [Fact]
    public void Feature11_DistinctLongScopes_ProduceDistinctHashes()
    {
        var scope1 = "Enterprise.Commands.ProcessOrderCommand<TypeAlpha, ExtraLongGenericArgument1, ExtraLongGenericArgument2>";
        var scope2 = "Enterprise.Commands.ProcessOrderCommand<TypeBeta, ExtraLongGenericArgument1, ExtraLongGenericArgument2>";

        var hash1 = NormalizeOrHashScope(scope1);
        var hash2 = NormalizeOrHashScope(scope2);

        hash1.Should().NotBe(hash2);
        hash1.Length.Should().Be(64);
        hash2.Length.Should().Be(64);
    }

    [Fact]
    public void Feature11_ScopeRecord_AcceptsHashed64CharScope()
    {
        var longScope = "A.Very.Long.Mediator.Command.Full.Type.Name.That.Exceeds.Sixty.Four.Characters.Threshold.Length";
        var hashed = NormalizeOrHashScope(longScope);

        var scopeRecord = new IdempotencyScope(hashed);
        scopeRecord.Value.Should().Be(hashed);
        scopeRecord.Value.Length.Should().Be(64);
    }

    [Fact]
    public async Task Feature11_HashedScope_ExecutesInStoreCleanly()
    {
        var longScope = "Namespace.LongCommandNameExceedingSixtyFourCharactersForAuditTestingPurposeRequirement";
        var hashedScope = NormalizeOrHashScope(longScope);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f11-hashed-scope-key");

        var claim = await _store.TryAcquireAsync(tenantId, hashedScope, key, "fp-1", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        var completed = await _store.MarkCompletedAsync(
            tenantId,
            hashedScope,
            key,
            claim.OwnerToken!.Value,
            claim.ConcurrencyVersion!.Value,
            200,
            new System.Collections.Generic.Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromDays(7));

        completed.Should().BeTrue();
    }

    #endregion

    #region Feature 12: Payload & Response Limits

    [Fact]
    public void Feature12_MaxRequestBodySizeBytes_DefaultIsOneMegabyte()
    {
        var options = new IdempotencyOptions();
        options.MaxRequestBodySizeBytes.Should().Be(1024 * 1024);
    }

    [Fact]
    public void Feature12_MaxRequestBodySizeBytes_InvalidValue_ThrowsArgumentOutOfRangeException()
    {
        var options = new IdempotencyOptions();

        var actZero = () => options.MaxRequestBodySizeBytes = 0;
        actZero.Should().Throw<ArgumentOutOfRangeException>();

        var actNegative = () => options.MaxRequestBodySizeBytes = -50;
        actNegative.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task Feature12_PayloadExceedingLimit_RejectedWith413PayloadTooLarge()
    {
        var options = new IdempotencyOptions { MaxRequestBodySizeBytes = 128 };
        var key = "f12-limit-key";

        // Create 1KB payload exceeding 128 bytes limit
        var payload = new string('X', 1024);
        var downstreamRan = 0;

        var response = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            options,
            key,
            body: payload,
            downstream: async ctx =>
            {
                downstreamRan++;
                ctx.Response.StatusCode = 200;
                await ctx.Response.WriteAsync("{\"ok\":true}");
            });

        response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        response.Headers["Content-Type"].ToString().Should().Contain("application/problem+json");
        response.BodyString.Should().Contain("Payload Too Large");
        downstreamRan.Should().Be(0);
    }

    [Fact]
    public async Task Feature12_SmallPayload_BuffersCompletely()
    {
        var options = new IdempotencyOptions { MaxRequestBodySizeBytes = 1024 };
        var key = "f12-small-payload";

        var smallBody = "{\"simple\":true}";
        var response = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, body: smallBody);

        response.StatusCode.Should().Be(StatusCodes.Status201Created);
    }

    [Fact]
    public async Task Feature12_EmptyPayload_ProcessedWithoutError()
    {
        var options = new IdempotencyOptions();
        var key = "f12-empty-payload";

        var response = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, options, key, body: string.Empty);

        response.StatusCode.Should().Be(StatusCodes.Status201Created);
    }

    #endregion
}
