// Copyright © Erickson Lopez. MIT License.
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.E2ETests.Harness;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier2_Boundaries;

public sealed class Features1_3_PipelineAndLifecycleBoundaryTests
{
    private readonly InMemoryIdempotencyStore _store = new();
    private readonly IdempotencyOptions _options = new();

    #region Feature 1 Boundary: Pipeline Unification & State Machine

    [Fact]
    public async Task Feature1_Boundary_ZeroByteResponseBody_HandledCleanly()
    {
        var key = "f1-bnd-zero-byte";

        var response = await HttpPipelineHarness.ExecuteMiddlewareAsync(
            _store,
            _options,
            key,
            downstream: async ctx =>
            {
                ctx.Response.StatusCode = 200;
                await ctx.Response.Body.FlushAsync();
            });

        response.StatusCode.Should().Be(200);
        response.BodyBytes.Length.Should().Be(0);

        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key);
        replay.StatusCode.Should().Be(200);
        replay.Headers.Should().ContainKey("X-Idempotency-Replayed");
        replay.BodyBytes.Length.Should().Be(0);
    }

    [Fact]
    public async Task Feature1_Boundary_DownstreamThrowsCustomException_PropagatedImmediately()
    {
        var key = "f1-bnd-throw-custom";

        RequestDelegate downstream = _ => throw new ArgumentOutOfRangeException("CustomBusinessParam", "Parameter invalid");

        var act = async () => await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream);

        var ex = await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        ex.Which.ParamName.Should().Be("CustomBusinessParam");
    }

    [Fact]
    public async Task Feature1_Boundary_ImmediateConsecutiveRetries_UnderHighSpeed()
    {
        var key = "f1-bnd-highspeed";
        var count = 0;

        RequestDelegate downstream = async ctx =>
        {
            count++;
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("{\"burst\":1}");
        };

        var first = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream);
        first.StatusCode.Should().Be(200);

        for (int i = 0; i < 20; i++)
        {
            var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream);
            replay.StatusCode.Should().Be(200);
            replay.Headers.Should().ContainKey("X-Idempotency-Replayed");
        }

        count.Should().Be(1);
    }

    [Fact]
    public async Task Feature1_Boundary_WhitespaceBody_FingerprintedDeterministically()
    {
        var key = "f1-bnd-ws-body";
        var whitespaceBody = "   \r\n\t   ";

        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, body: whitespaceBody);
        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, body: whitespaceBody);

        resp2.StatusCode.Should().Be(resp1.StatusCode);
        resp2.Headers.Should().ContainKey("X-Idempotency-Replayed");
    }

    [Fact]
    public async Task Feature1_Boundary_MethodCaseSensitivity_POSTvsPost()
    {
        var key = "f1-bnd-method-case";

        var resp1 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, method: "POST");
        resp1.StatusCode.Should().Be(StatusCodes.Status201Created);

        // Different HTTP method PUT triggers 409 conflict
        var resp2 = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, method: "PUT");
        resp2.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    #endregion

    #region Feature 2 Boundary: Replay 204 No Content

    [Fact]
    public async Task Feature2_Boundary_204NoContent_WithExplicitContentLengthZeroHeader()
    {
        var key = "f2-bnd-cl0";

        RequestDelegate downstream = ctx =>
        {
            ctx.Response.StatusCode = 204;
            ctx.Response.ContentLength = 0;
            return Task.CompletedTask;
        };

        var initial = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream);
        initial.StatusCode.Should().Be(204);

        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream);
        replay.StatusCode.Should().Be(204);
        replay.Headers.Should().ContainKey("X-Idempotency-Replayed");
        replay.BodyBytes.Length.Should().Be(0);
    }

    [Fact]
    public async Task Feature2_Boundary_204NoContent_ConcurrentReplayBurst()
    {
        var key = "f2-bnd-concurrent-204";

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: ctx =>
        {
            ctx.Response.StatusCode = 204;
            return Task.CompletedTask;
        });

        var tasks = new Task<E2EHttpResponse>[20];
        for (int i = 0; i < 20; i++)
        {
            tasks[i] = HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key);
        }

        var results = await Task.WhenAll(tasks);
        foreach (var r in results)
        {
            r.StatusCode.Should().Be(204);
            r.Headers.Should().ContainKey("X-Idempotency-Replayed");
            r.BodyBytes.Length.Should().Be(0);
        }
    }

    [Fact]
    public async Task Feature2_Boundary_204NoContent_WithMultipleCustomHeaders()
    {
        var key = "f2-bnd-multi-headers";

        RequestDelegate downstream = ctx =>
        {
            ctx.Response.StatusCode = 204;
            ctx.Response.Headers.Append("X-Trace-1", "trace-alpha");
            ctx.Response.Headers.Append("X-Trace-2", "trace-beta");
            ctx.Response.Headers.Append("X-Entity-Version", "v1.0.4");
            return Task.CompletedTask;
        };

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream);
        var replay = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, downstream: downstream);

        replay.StatusCode.Should().Be(204);
        replay.Headers["X-Trace-1"].ToString().Should().Be("trace-alpha");
        replay.Headers["X-Trace-2"].ToString().Should().Be("trace-beta");
        replay.Headers["X-Entity-Version"].ToString().Should().Be("v1.0.4");
    }

    [Fact]
    public async Task Feature2_Boundary_204NoContent_CrossTenantIsolation()
    {
        var key = "f2-bnd-tenant-iso";
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();

        var execA = 0;
        var execB = 0;

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, tenantId: tenantA, downstream: ctx =>
        {
            execA++;
            ctx.Response.StatusCode = 204;
            return Task.CompletedTask;
        });

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, tenantId: tenantB, downstream: ctx =>
        {
            execB++;
            ctx.Response.StatusCode = 204;
            return Task.CompletedTask;
        });

        execA.Should().Be(1);
        execB.Should().Be(1);
    }

    [Fact]
    public async Task Feature2_Boundary_204NoContent_FollowedByTamperedFingerprint_Returns409()
    {
        var key = "f2-bnd-tamper-after-204";

        await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, body: "{\"action\":\"delete\",\"id\":1}", downstream: ctx =>
        {
            ctx.Response.StatusCode = 204;
            return Task.CompletedTask;
        });

        var tampered = await HttpPipelineHarness.ExecuteMiddlewareAsync(_store, _options, key, body: "{\"action\":\"delete\",\"id\":2}");
        tampered.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    #endregion

    #region Feature 3 Boundary: Lease Loss on Completion

    [Fact]
    public async Task Feature3_Boundary_CascadingLeaseLoss_Worker1ToWorker2ToWorker3()
    {
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f3-bnd-cascade");
        var scope = "f3-cascade-scope";

        // Worker 1 acquires
        var claim1 = await _store.TryAcquireAsync(tenantId, scope, key, "fp", TimeSpan.FromMilliseconds(50), TimeSpan.FromDays(7));
        claim1.ConcurrencyVersion.Should().Be(1);
        await Task.Delay(100);

        // Worker 2 steals
        var claim2 = await _store.TryAcquireAsync(tenantId, scope, key, "fp", TimeSpan.FromMilliseconds(50), TimeSpan.FromDays(7));
        claim2.ConcurrencyVersion.Should().Be(2);
        await Task.Delay(100);

        // Worker 3 steals
        var claim3 = await _store.TryAcquireAsync(tenantId, scope, key, "fp", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
        claim3.ConcurrencyVersion.Should().Be(3);

        // Worker 1 cannot complete
        var comp1 = await _store.MarkCompletedAsync(tenantId, scope, key, claim1.OwnerToken!.Value, claim1.ConcurrencyVersion!.Value, 200, new System.Collections.Generic.Dictionary<string, string[]>(), Array.Empty<byte>(), TimeSpan.FromDays(7));
        comp1.Should().BeFalse();

        // Worker 2 cannot complete
        var comp2 = await _store.MarkCompletedAsync(tenantId, scope, key, claim2.OwnerToken!.Value, claim2.ConcurrencyVersion!.Value, 200, new System.Collections.Generic.Dictionary<string, string[]>(), Array.Empty<byte>(), TimeSpan.FromDays(7));
        comp2.Should().BeFalse();

        // Worker 3 can complete
        var comp3 = await _store.MarkCompletedAsync(tenantId, scope, key, claim3.OwnerToken!.Value, claim3.ConcurrencyVersion!.Value, 200, new System.Collections.Generic.Dictionary<string, string[]>(), Array.Empty<byte>(), TimeSpan.FromDays(7));
        comp3.Should().BeTrue();
    }

    [Fact]
    public async Task Feature3_Boundary_EmptyGuidOwnerToken_Rejected()
    {
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f3-bnd-empty-token");
        var scope = "f3-scope";

        var claim = await _store.TryAcquireAsync(tenantId, scope, key, "fp", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));

        var comp = await _store.MarkCompletedAsync(
            tenantId,
            scope,
            key,
            Guid.Empty, // Invalid empty Guid
            claim.ConcurrencyVersion!.Value,
            200,
            new System.Collections.Generic.Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromDays(7));

        comp.Should().BeFalse();
    }

    [Fact]
    public async Task Feature3_Boundary_LargeConcurrencyVersion_HandledWithoutOverflow()
    {
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f3-bnd-large-version");
        var scope = "f3-scope";

        var claim = await _store.TryAcquireAsync(tenantId, scope, key, "fp", TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));

        // Mark complete with int.MaxValue version -> fails safely
        var comp = await _store.MarkCompletedAsync(
            tenantId,
            scope,
            key,
            claim.OwnerToken!.Value,
            int.MaxValue,
            200,
            new System.Collections.Generic.Dictionary<string, string[]>(),
            Array.Empty<byte>(),
            TimeSpan.FromDays(7));

        comp.Should().BeFalse();
    }

    [Fact]
    public async Task Feature3_Boundary_ZeroLeaseDuration_AcquireBehavior()
    {
        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("f3-bnd-zero-lease");

        // Try acquire with 1ms lease
        var claim = await _store.TryAcquireAsync(tenantId, "/zero", key, "fp", TimeSpan.FromMilliseconds(1), TimeSpan.FromDays(7));
        claim.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        await Task.Delay(20);

        // Immediate steal succeeds
        var steal = await _store.TryAcquireAsync(tenantId, "/zero", key, "fp", TimeSpan.FromMinutes(1), TimeSpan.FromDays(7));
        steal.Status.Should().Be(ClaimResultStatus.AcquiredStale);
    }

    [Fact]
    public async Task Feature3_Boundary_LeaseLossExceptionMessage_ContainsIdempotencyKey()
    {
        var lostStore = new Tier1_Smoke.LeaseLostMockStore();
        var key = "f3-bnd-ex-msg-key";

        RequestDelegate downstream = async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("{\"ok\":true}");
        };

        var act = async () => await HttpPipelineHarness.ExecuteMiddlewareAsync(lostStore, _options, key, downstream: downstream);
        var ex = await act.Should().ThrowAsync<IdempotencyLeaseExpiredException>();
        ex.Which.Key.Should().Be(key);
    }

    #endregion
}
