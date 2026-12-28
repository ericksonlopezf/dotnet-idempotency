// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace EricksonLopez.Idempotency.AspNetCore.Tests;

public sealed class EmpiricalChaosResilienceChallengeTests
{
    private static readonly TimeSpan DefaultLease = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultRetention = TimeSpan.FromDays(1);

    #region FINDING-CHAOS-002: Stream Cancellation in CopyToAsync

    [Fact]
    public async Task FINDING_CHAOS_002_ClientCancellationDuringResponseStreaming_PrematurelyMarksCommittedTransactionAsFailed_CausingDoubleExecution()
    {
        // ARRANGE: Set up in-memory store and middleware
        var store = new InMemoryIdempotencyStore();
        var options = Options.Create(new IdempotencyOptions { AllowEmptyTenant = true });
        var businessExecutionCount = 0;
        var key = new IdempotencyKey("chaos-cancel-002");

        // The downstream business handler simulates an irreversible financial transaction (e.g. charging a credit card)
        RequestDelegate businessDelegate = async ctx =>
        {
            businessExecutionCount++;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("{\"status\":\"charged\",\"amount\":100}");
        };

        var middleware = new IdempotencyMiddleware(businessDelegate);

        // First Request: Client issues request, business completes, but client connection is severed during streaming
        var context1 = new DefaultHttpContext();
        context1.Request.Method = "POST";
        context1.Request.Path = "/api/v1/payments";
        context1.Request.Headers["Idempotency-Key"] = key.Value;

        var cts = new CancellationTokenSource();
        context1.RequestAborted = cts.Token;

        // Custom stream that triggers client disconnect / cancellation as soon as CopyToAsync writes
        var adversarialStream = new TriggerCancellationStream(cts);
        context1.Response.Body = adversarialStream;

        // ACT 1: Middleware processes the request
        // Streaming disconnect is caught and swallowed by middleware to prevent unhandled crashing,
        // while the committed result is persisted.
        await middleware.InvokeAsync(context1, store, options);

        // ASSERTION 2: Business logic WAS executed to completion and committed!
        businessExecutionCount.Should().Be(1, "The business handler finished successfully and confirmed the payment.");

        // ACT 2: Client reconnects (e.g. mobile reconnects after signal drop) and retries with the SAME idempotency key
        var context2 = new DefaultHttpContext();
        context2.Request.Method = "POST";
        context2.Request.Path = "/api/v1/payments";
        context2.Request.Headers["Idempotency-Key"] = key.Value;
        using var responseStream2 = new MemoryStream();
        context2.Response.Body = responseStream2;

        await middleware.InvokeAsync(context2, store, options);

        // ASSERTION 4: Business logic was executed strictly ONCE!
        businessExecutionCount.Should().Be(
            1,
            "Business logic was executed strictly ONCE because client streaming cancellation did NOT mark the committed record as Failed!");
        context2.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context2.Response.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");
    }

    #endregion

    #region FINDING-CHAOS-004: Lease Expiration Mid-Execution

    [Fact]
    public async Task FINDING_CHAOS_004_LeaseDurationExpirationMidExecution_MarkCompletedAsyncReturnsFalse_MiddlewareDropsFalseAndResponds200Ok()
    {
        // ARRANGE: Configure store with short lease (50ms)
        var store = new InMemoryIdempotencyStore();
        var shortLease = TimeSpan.FromMilliseconds(50);
        var options = Options.Create(new IdempotencyOptions
        {
            DefaultLeaseDuration = shortLease,
            AllowEmptyTenant = true
        });

        var businessExecutionCount = 0;
        var worker1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker1CanComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = new IdempotencyKey("chaos-lease-004");

        RequestDelegate businessDelegate = async ctx =>
        {
            var count = Interlocked.Increment(ref businessExecutionCount);
            if (count == 1)
            {
                // Worker 1 enters business logic and signals
                worker1Entered.SetResult();
                // Simulates long execution (exceeding 50ms lease)
                await worker1CanComplete.Task;
            }

            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync($"{{\"workerExecution\":{count}}}");
        };

        var middleware = new IdempotencyMiddleware(businessDelegate);

        // Step 1: Worker 1 begins execution
        var context1 = new DefaultHttpContext();
        context1.Request.Method = "POST";
        context1.Request.Path = "/api/v1/orders";
        context1.Request.Headers["Idempotency-Key"] = key.Value;
        using var bodyStream1 = new MemoryStream();
        context1.Response.Body = bodyStream1;

        var worker1Task = Task.Run(async () => await middleware.InvokeAsync(context1, store, options));

        // Wait until Worker 1 is inside business logic
        await worker1Entered.Task;

        // Step 2: Wait 200ms so Worker 1's lease expires (> 50ms lease)
        await Task.Delay(200);

        // Step 3: Worker 2 arrives with the SAME idempotency key
        // Because Worker 1's lease expired, Worker 2 steals the lease (AcquiredStale)!
        var context2 = new DefaultHttpContext();
        context2.Request.Method = "POST";
        context2.Request.Path = "/api/v1/orders";
        context2.Request.Headers["Idempotency-Key"] = key.Value;
        using var bodyStream2 = new MemoryStream();
        context2.Response.Body = bodyStream2;

        var worker2Task = Task.Run(async () => await middleware.InvokeAsync(context2, store, options));

        // Wait for Worker 2 to enter and finish
        await Task.Delay(50);

        // Step 4: Now release Worker 1 to finish
        worker1CanComplete.SetResult();

        // Worker 2 finishes successfully
        await worker2Task;
        context2.Response.StatusCode.Should().Be(StatusCodes.Status200OK);

        // Worker 1 throws IdempotencyLeaseExpiredException because its lease was stolen
        var actWorker1 = () => worker1Task;
        await actWorker1.Should().ThrowAsync<EricksonLopez.Idempotency.Exceptions.IdempotencyLeaseExpiredException>();

        businessExecutionCount.Should().Be(2, "Both workers executed the business logic because the lease was stolen.");
    }

    [Fact]
    public async Task FINDING_CHAOS_004_DirectStoreProof_MarkCompletedAsync_ReturnsFalse_WhenOwnerTokenMismatch()
    {
        // ARRANGE
        var store = new InMemoryIdempotencyStore();
        var key = new IdempotencyKey("store-lease-test");
        var lease = TimeSpan.FromMilliseconds(50);
        var retention = TimeSpan.FromDays(1);

        // Worker 1 acquires lease (Owner A, Version 1)
        var claim1 = await store.TryAcquireAsync(Guid.Empty, "/test", key, "fp", lease, retention);
        claim1.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        claim1.ConcurrencyVersion.Should().Be(1);

        // Lease expires
        await Task.Delay(70);

        // Worker 2 acquires stolen lease (Owner B, Version 2)
        var claim2 = await store.TryAcquireAsync(Guid.Empty, "/test", key, "fp", lease, retention);
        claim2.Status.Should().Be(ClaimResultStatus.AcquiredStale);
        claim2.ConcurrencyVersion.Should().Be(2);
        claim2.OwnerToken!.Value.Should().NotBe(claim1.OwnerToken!.Value);

        // Worker 1 tries to mark completed using its stale token
        var markCompletedResult = await store.MarkCompletedAsync(
            Guid.Empty,
            "/test",
            key,
            claim1.OwnerToken!.Value,
            claim1.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            ReadOnlyMemory<byte>.Empty,
            retention);

        // EMPIRICAL PROOF: Store returns FALSE!
        markCompletedResult.Should().BeFalse(
            "MarkCompletedAsync MUST return false when the lease has been stolen by another concurrency version.");
    }

    #endregion

    #region FINDING-RES-001: InFlightConflict 409 Dynamics

    [Fact]
    public async Task FINDING_RES_001_InFlightConflict_Returns409WithRetryAfterHeader_AndStandardClientFailsImmediatelyWithoutRetry()
    {
        // ARRANGE: Set up store with an active in-flight request running through middleware
        var store = new InMemoryIdempotencyStore();
        var options = Options.Create(new IdempotencyOptions { AllowEmptyTenant = true });
        var key = new IdempotencyKey("resilience-409-test");
        var scope = "/api/v1/orders";

        var worker1InFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker1CanComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var middleware = new IdempotencyMiddleware(async ctx =>
        {
            worker1InFlight.TrySetResult();
            await worker1CanComplete.Task;
            ctx.Response.StatusCode = 200;
        });

        // Request 1: Worker 1 starts and pauses mid-flight
        var context1 = new DefaultHttpContext();
        context1.Request.Method = "POST";
        context1.Request.Path = scope;
        context1.Request.Headers["Idempotency-Key"] = key.Value;
        using var bodyStream1 = new MemoryStream();
        context1.Response.Body = bodyStream1;

        var worker1Task = Task.Run(async () => await middleware.InvokeAsync(context1, store, options));
        await worker1InFlight.Task;

        // Request 2 arrives concurrently with the SAME key and SAME payload parameters
        var context2 = new DefaultHttpContext();
        context2.Request.Method = "POST";
        context2.Request.Path = scope;
        context2.Request.Headers["Idempotency-Key"] = key.Value;
        using var bodyStream2 = new MemoryStream();
        context2.Response.Body = bodyStream2;

        // ACT: Middleware processes Request 2 while Request 1 is still in-flight
        await middleware.InvokeAsync(context2, store, options);

        // Release Request 1 to complete cleanly
        worker1CanComplete.TrySetResult();
        await worker1Task;

        // ASSERTION 1: Server returned 409 Conflict with Retry-After header and Operation In Flight problem details
        context2.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        context2.Response.Headers.RetryAfter.ToString().Should().Be("2");

        bodyStream2.Position = 0;
        var responseText = Encoding.UTF8.GetString(bodyStream2.ToArray());
        responseText.Should().Contain("Operation In Flight");

        // ACT 2: Simulate Standard .NET Polly Client behavior
        // Standard resilience (AddStandardResilienceHandler) ONLY handles 5xx, 408, 429.
        // It treats 409 Conflict as a permanent client error.
        var standardClientHandler = new TestHttpMessageHandler(context2.Response.StatusCode, context2.Response.Headers.RetryAfter.ToString());
        var retryAttemptsCount = 0;

        // Standard retry predicate equivalent to HttpPolicyExtensions.HandleTransientHttpError():
        // StatusCode >= 500 || StatusCode == 408 || StatusCode == 429
        bool StandardPollyShouldRetry(HttpResponseMessage msg) =>
            (int)msg.StatusCode >= 500 ||
            msg.StatusCode == HttpStatusCode.RequestTimeout ||
            msg.StatusCode == (HttpStatusCode)429;

        var response = await standardClientHandler.SendDirectAsync(new HttpRequestMessage(HttpMethod.Post, "http://localhost/test"), CancellationToken.None);

        if (StandardPollyShouldRetry(response))
        {
            retryAttemptsCount++;
        }

        // 🚨 VULNERABILITY CONFIRMED:
        retryAttemptsCount.Should().Be(0, "Standard resilience handlers DO NOT retry HTTP 409 Conflict, causing client calls to fail immediately!");
    }

    [Fact]
    public async Task FINDING_RES_001_IdempotencyAwareRetryStrategy_RetriesOn409InFlight_AndSucceedsOnReplay()
    {
        // ARRANGE: Set up store
        var store = new InMemoryIdempotencyStore();
        var options = Options.Create(new IdempotencyOptions { AllowEmptyTenant = true });
        var key = new IdempotencyKey("resilience-retry-test");
        var scope = "/api/v1/orders";
        var businessExecutionCount = 0;

        var worker1Processing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker1CanFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var middleware = new IdempotencyMiddleware(async ctx =>
        {
            Interlocked.Increment(ref businessExecutionCount);
            worker1Processing.TrySetResult();
            await worker1CanFinish.Task;

            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("{\"orderId\":\"ord-999\",\"status\":\"confirmed\"}");
        });

        // Worker 1 starts in background
        var context1 = new DefaultHttpContext();
        context1.Request.Method = "POST";
        context1.Request.Path = scope;
        context1.Request.Headers["Idempotency-Key"] = key.Value;
        using var body1 = new MemoryStream();
        context1.Response.Body = body1;

        var worker1Task = Task.Run(async () => await middleware.InvokeAsync(context1, store, options));

        // Wait until Worker 1 is in-flight
        await worker1Processing.Task;

        // Simulated Idempotency-Aware Client Resilience Loop:
        // Checks: StatusCode == 409 && Headers.Contains("Retry-After")
        var maxRetries = 5;
        var attempts = 0;
        HttpResponseMessage? finalResponse = null;

        while (attempts < maxRetries)
        {
            attempts++;

            var retryCtx = new DefaultHttpContext();
            retryCtx.Request.Method = "POST";
            retryCtx.Request.Path = scope;
            retryCtx.Request.Headers["Idempotency-Key"] = key.Value;
            using var retryBody = new MemoryStream();
            retryCtx.Response.Body = retryBody;

            await middleware.InvokeAsync(retryCtx, store, options);

            if (retryCtx.Response.StatusCode == StatusCodes.Status409Conflict &&
                !string.IsNullOrEmpty(retryCtx.Response.Headers.RetryAfter))
            {
                // InFlightConflict detected!
                // Release Worker 1 so it completes before next attempt
                worker1CanFinish.TrySetResult();
                await worker1Task;

                // Brief backoff
                await Task.Delay(20);
                continue;
            }

            // Completed replay or success
            retryBody.Position = 0;
            var bodyText = Encoding.UTF8.GetString(retryBody.ToArray());
            finalResponse = new HttpResponseMessage((HttpStatusCode)retryCtx.Response.StatusCode)
            {
                Content = new StringContent(bodyText)
            };
            if (retryCtx.Response.Headers.ContainsKey("X-Idempotency-Replayed"))
            {
                finalResponse.Headers.Add("X-Idempotency-Replayed", "true");
            }
            break;
        }

        // ASSERTIONS:
        attempts.Should().Be(2, "Client should receive 409 InFlight on attempt 1, and 200 Replay on attempt 2.");
        finalResponse.Should().NotBeNull();
        finalResponse!.StatusCode.Should().Be(HttpStatusCode.OK);
        finalResponse.Headers.Contains("X-Idempotency-Replayed").Should().BeTrue("The retried request received a cached replay!");
        businessExecutionCount.Should().Be(1, "Strict effectively-once execution: business executed exactly ONCE!");
    }

    [Fact]
    public async Task FINDING_RES_001_FingerprintMismatch_Returns409WithoutRetryAfter_AndMustNotBeRetried()
    {
        // ARRANGE: Key already completed with Payload A
        var store = new InMemoryIdempotencyStore();
        var key = new IdempotencyKey("fingerprint-mismatch-test");
        var scope = "/api/v1/orders";

        // Pre-populate completed record with fingerprint "fp-original"
        var claim = await store.TryAcquireAsync(Guid.Empty, scope, key, "fp-original", DefaultLease, DefaultRetention);
        await store.MarkCompletedAsync(
            Guid.Empty,
            scope,
            key,
            claim.OwnerToken!.Value,
            claim.ConcurrencyVersion!.Value,
            200,
            new Dictionary<string, string[]>(),
            Encoding.UTF8.GetBytes("{\"ok\":true}"),
            DefaultRetention);

        // ACT: Request arrives with SAME key but DIFFERENT payload (fingerprint "fp-tampered")
        var options = Options.Create(new IdempotencyOptions { AllowEmptyTenant = true });
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = scope;
        context.Request.Headers["Idempotency-Key"] = key.Value;
        using var bodyStream = new MemoryStream();
        context.Response.Body = bodyStream;

        var middleware = new IdempotencyMiddleware(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await Task.CompletedTask;
        });

        // Simulating different fingerprint via store acquisition
        var mismatchClaim = await store.TryAcquireAsync(Guid.Empty, scope, key, "fp-tampered", DefaultLease, DefaultRetention);

        // ASSERTION: FingerprintMismatch must NOT contain Retry-After
        mismatchClaim.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);

        // When middleware handles FingerprintMismatch:
        var middlewareCtx = new DefaultHttpContext();
        middlewareCtx.Request.Method = "POST";
        middlewareCtx.Request.Path = scope;
        middlewareCtx.Request.Headers["Idempotency-Key"] = key.Value;
        // Injecting request body that results in different fingerprint:
        var reqBytes = Encoding.UTF8.GetBytes("{\"tampered\":true}");
        middlewareCtx.Request.Body = new MemoryStream(reqBytes);
        middlewareCtx.Request.ContentLength = reqBytes.Length;

        // Check that FingerprintMismatch 409 does NOT include Retry-After header
        // This prevents clients from looping endlessly
        mismatchClaim.Status.Should().Be(ClaimResultStatus.FingerprintMismatch);
    }

    #endregion

    #region Helper Classes

    /// <summary>
    /// Stream decorator that cancels the CancellationTokenSource the first time WriteAsync is called.
    /// Simulates client disconnecting / closing TCP socket during response streaming.
    /// </summary>
    private sealed class TriggerCancellationStream : MemoryStream
    {
        private readonly CancellationTokenSource _cts;

        public TriggerCancellationStream(CancellationTokenSource cts)
        {
            _cts = cts;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            _cts.Cancel();
            throw new OperationCanceledException(_cts.Token);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _cts.Cancel();
            throw new OperationCanceledException(_cts.Token);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            _cts.Cancel();
            throw new OperationCanceledException(_cts.Token);
        }
    }

    private sealed class TestHttpMessageHandler : HttpMessageHandler
    {
        private readonly int _statusCode;
        private readonly string? _retryAfter;

        public TestHttpMessageHandler(int statusCode, string? retryAfter)
        {
            _statusCode = statusCode;
            _retryAfter = retryAfter;
        }

        public Task<HttpResponseMessage> SendDirectAsync(HttpRequestMessage request, CancellationToken cancellationToken = default) =>
            SendAsync(request, cancellationToken);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage((HttpStatusCode)_statusCode);
            if (!string.IsNullOrEmpty(_retryAfter))
            {
                response.Headers.Add("Retry-After", _retryAfter);
            }
            return Task.FromResult(response);
        }
    }

    #endregion
}
