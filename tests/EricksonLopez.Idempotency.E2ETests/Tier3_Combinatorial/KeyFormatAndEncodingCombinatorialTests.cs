// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier3_Combinatorial;

public sealed class KeyFormatAndEncodingCombinatorialTests
{
    public static IEnumerable<object[]> GetDiverseKeyFormats()
    {
        yield return new object[] { "uuid-lower", "550e8400-e29b-41d4-a716-446655440000" };
        yield return new object[] { "uuid-upper", "550E8400-E29B-41D4-A716-446655440000" };
        yield return new object[] { "uuid-nohyphen", "550e8400e29b41d4a716446655440000" };
        yield return new object[] { "base64url", "cGF5bG9hZF9rZXlfMTIzNDU2Nzg5" };
        yield return new object[] { "base64-pad", "cGF5bG9hZF9rZXk=" };
        yield return new object[] { "hex-string", "48656c6c6f576f726c64" };
        yield return new object[] { "prefixed-uri", "acme.payments.checkout.v1:order-98234-771" };
        yield return new object[] { "mixed-punctuation", "key-with-dashes_underscores.dots:colons+plus" };
        yield return new object[] { "exact-128-chars", new string('K', 128) };
        yield return new object[] { "exact-1-char", "X" };
        yield return new object[] { "numeric-only", "98765432101234567890" };
        yield return new object[] { "alphanumeric-mixed", "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789" };
        yield return new object[] { "hyphenated-tokens", "tok-abc-def-123-456-789" };
        yield return new object[] { "url-encoded-seq", "order%2Fcheckout%3Fitem%3D123" };
        yield return new object[] { "dot-separated-fqdn", "com.enterprise.service.order.create.v2" };
        yield return new object[] { "slash-delimited-path", "orders/2026/11/07/batch-42" };
        yield return new object[] { "accented-latin", "key-café-naïve-résumé-99" };
        yield return new object[] { "japanese-kanji", "注文識別子-2026-11-07" };
        yield return new object[] { "hash-prefixed", "#ord_99812_secure" };
        yield return new object[] { "tilde-underscore", "user~profile_update_442" };
        yield return new object[] { "guid-braces", "{550e8400-e29b-41d4-a716-446655440000}" };
        yield return new object[] { "guid-parentheses", "(550e8400-e29b-41d4-a716-446655440000)" };
        yield return new object[] { "prefixed-colon-double", "acme::payments::v1::100234" };
        yield return new object[] { "dollar-prefixed", "$order_99812_charge" };
        yield return new object[] { "semicolon-delimited", "tenant;scope;order;12345" };
        yield return new object[] { "at-sign-user", "admin@tenant-domain:op-991" };
        yield return new object[] { "percent-encoded", "order%20name%20test" };
        yield return new object[] { "base64-url-safe", "_A1-B2~C3" };
        yield return new object[] { "chinese-hanzi", "幂等键-2026-11-07" };
        yield return new object[] { "arabic-text", "مفتاح-الطلب-123" };
    }

    [Theory]
    [MemberData(nameof(GetDiverseKeyFormats))]
    public async Task KeyFormat_ExecutesThroughPipeline_AndReplaysCleanly(string formatName, string rawKey)
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions();
        var downstreamRan = 0;

        RequestDelegate downstream = async ctx =>
        {
            downstreamRan++;
            ctx.Response.StatusCode = 200;
            ctx.Response.Headers.Append("X-Key-Format", formatName);
            await ctx.Response.WriteAsync($"{{\"format\":\"{formatName}\",\"processed\":true}}");
        };

        // Act 1: Initial Execution
        var initial = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            store,
            options,
            rawKey,
            downstream: downstream);

        initial.StatusCode.Should().Be(200);
        initial.BodyString.Should().Contain(formatName);
        initial.Headers.Should().NotContainKey("X-Idempotency-Replayed");
        downstreamRan.Should().Be(1);

        // Act 2: Replay Execution
        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            store,
            options,
            rawKey,
            downstream: downstream);

        replay.StatusCode.Should().Be(200);
        replay.BodyString.Should().Contain(formatName);
        replay.Headers.Should().ContainKey("X-Idempotency-Replayed");
        replay.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");
        replay.Headers["X-Key-Format"].ToString().Should().Be(formatName);
        downstreamRan.Should().Be(1, $"Downstream must not re-execute for key format: {formatName}");
    }

    [Theory]
    [MemberData(nameof(GetDiverseKeyFormats))]
    public async Task KeyFormat_DistinctKeysWithSameFormat_DoNotCollide(string formatName, string rawKey)
    {
        formatName.Should().NotBeNullOrEmpty();
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions();

        var keyA = rawKey.Length < 128 ? rawKey + "-A" : rawKey[..126] + "-A";
        var keyB = rawKey.Length < 128 ? rawKey + "-B" : rawKey[..126] + "-B";

        var responseA = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            store,
            options,
            keyA,
            body: "{\"key\":\"A\"}");

        var responseB = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            store,
            options,
            keyB,
            body: "{\"key\":\"B\"}");

        responseA.StatusCode.Should().Be(201);
        responseB.StatusCode.Should().Be(201);
    }
}
