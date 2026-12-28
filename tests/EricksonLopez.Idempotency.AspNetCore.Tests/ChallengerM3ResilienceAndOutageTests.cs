// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using Xunit;

namespace EricksonLopez.Idempotency.AspNetCore.Tests;

public sealed class ChallengerM3ResilienceAndOutageTests
{
    private static readonly JsonSerializerOptions s_jsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    #region Challenge Group 1: IdempotencyMiddleware Fail-Closed Outage Handling

    [Theory]
    [InlineData(FailureType.Transient)]
    [InlineData(FailureType.Database)]
    [InlineData(FailureType.Timeout)]
    public async Task Challenge1_Middleware_FailsClosedOnStoreOutage_Returns503WithRetryAfterAndProblemDetails(FailureType failureType)
    {
        var store = new FaultInjectingStore(failureType);
        var options = Options.Create(new IdempotencyOptions
        {
            AllowEmptyTenant = true,
            StoreResilience =
            {
                Mode = StoreFailureMode.FailClosedGraceful,
                StoreUnavailableRetryAfterSeconds = 10
            }
        });

        var downstreamExecuted = false;
        var middleware = new IdempotencyMiddleware(ctx =>
        {
            downstreamExecuted = true;
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/payments";
        context.Request.Headers["Idempotency-Key"] = "k-outage-test";
        var bodyBytes = Encoding.UTF8.GetBytes("{\"amount\": 500}");
        context.Request.Body = new MemoryStream(bodyBytes);
        context.Request.ContentLength = bodyBytes.Length;

        using var responseStream = new MemoryStream();
        context.Response.Body = responseStream;

        await middleware.InvokeAsync(context, store, options);

        // 1. Strict Fail-Closed Invariant: downstream business handler must NEVER execute
        downstreamExecuted.Should().BeFalse("Downstream handler must NEVER be executed when the idempotency store suffers an outage");

        // 2. HTTP 503 Service Unavailable
        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);

        // 3. Retry-After header present with base (10) + jitter [0..2]
        context.Response.Headers.RetryAfter.ToString().Should().NotBeNullOrWhiteSpace();
        var retryAfterVal = int.Parse(context.Response.Headers.RetryAfter.ToString()!);
        retryAfterVal.Should().BeInRange(10, 13, "Retry-After header must be within base (10) + jitter [0..2]");

        // 4. RFC 7807 Problem Details
        context.Response.ContentType.Should().Contain("problem+json");
        responseStream.Seek(0, SeekOrigin.Begin);
        var problem = await JsonSerializer.DeserializeAsync<IdempotencyProblemDetails>(
            responseStream,
            s_jsonOptions);

        problem.Should().NotBeNull();
        problem!.Status.Should().Be(StatusCodes.Status503ServiceUnavailable);
        problem.Title.Should().Be("Idempotency Store Unavailable");
    }

    #endregion

    #region Challenge Group 2: IdempotentEndpointFilter Fail-Closed Outage Handling

    [Theory]
    [InlineData(FailureType.Transient)]
    [InlineData(FailureType.Database)]
    [InlineData(FailureType.Timeout)]
    public async Task Challenge2_EndpointFilter_FailsClosedOnStoreOutage_Returns503WithRetryAfter(FailureType failureType)
    {
        var store = new FaultInjectingStore(failureType);
        var options = new IdempotencyOptions
        {
            AllowEmptyTenant = true,
            StoreResilience =
            {
                Mode = StoreFailureMode.FailClosedGraceful,
                StoreUnavailableRetryAfterSeconds = 12
            }
        };

        var filter = new IdempotentEndpointFilter(store, options);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/orders";
        httpContext.Request.Headers["Idempotency-Key"] = "k-filter-outage";
        var bodyBytes = Encoding.UTF8.GetBytes("{\"order_id\": 123}");
        httpContext.Request.Body = new MemoryStream(bodyBytes);
        httpContext.Request.ContentLength = bodyBytes.Length;

        var endpointContext = new DefaultEndpointFilterInvocationContext(httpContext);
        var downstreamInvoked = false;

        var result = await filter.InvokeAsync(endpointContext, ctx =>
        {
            downstreamInvoked = true;
            return ValueTask.FromResult<object?>("ShouldNotExecute");
        });

        // 1. Strict Fail-Closed Invariant
        downstreamInvoked.Should().BeFalse("Endpoint handler must NEVER execute when the store fails");

        // 2. HTTP 503 ProblemDetails result
        result.Should().BeAssignableTo<IResult>();
        result.Should().BeOfType<ProblemHttpResult>();
        var problemResult = (ProblemHttpResult)result!;
        problemResult.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        problemResult.ProblemDetails.Title.Should().Be("Idempotency Store Unavailable");
        problemResult.ProblemDetails.Detail.Should().Contain("temporarily unable to guarantee single execution");

        httpContext.Response.Headers.RetryAfter.ToString().Should().NotBeNullOrWhiteSpace();
        var retryAfterVal = int.Parse(httpContext.Response.Headers.RetryAfter.ToString()!);
        retryAfterVal.Should().BeInRange(12, 15);
    }

    #endregion

    #region Challenge Group 3: InFlightConflict Deterministic Retry-After

    [Fact]
    public async Task Challenge3_Middleware_InFlightConflict_StrictlyReturnsDeterministicRetryAfterWithoutJitter()
    {
        var store = new InFlightConflictStore();
        var options = Options.Create(new IdempotencyOptions
        {
            AllowEmptyTenant = true,
            StoreResilience =
            {
                DefaultInFlightRetryAfterSeconds = 4
            }
        });

        var middleware = new IdempotencyMiddleware(ctx => Task.CompletedTask);

        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/payments";
        context.Request.Headers["Idempotency-Key"] = "k-inflight";
        var body = "test"u8.ToArray();
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentLength = body.Length;

        using var responseStream = new MemoryStream();
        context.Response.Body = responseStream;

        await middleware.InvokeAsync(context, store, options);

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        // Standardized in M3: InFlightConflict Retry-After must be deterministic (exactly 4, no jitter)
        context.Response.Headers.RetryAfter.ToString().Should().Be("4");
    }

    #endregion

    #region Helpers & Test Doubles

    public enum FailureType
    {
        Transient,
        Database,
        Timeout
    }

    private sealed class FaultInjectingStore : IIdempotencyStore
    {
        private readonly FailureType _failureType;

        public FaultInjectingStore(FailureType failureType)
        {
            _failureType = failureType;
        }

        public Task<IdempotencyClaimResult> TryAcquireAsync(
            Guid tenantId,
            string scope,
            IdempotencyKey key,
            string fingerprint,
            TimeSpan leaseDuration,
            TimeSpan retentionDuration,
            CancellationToken cancellationToken = default)
        {
            throw _failureType switch
            {
                FailureType.Transient => new IdempotencyTransientException("Simulated transient connection loss to database pool."),
                FailureType.Database => new SimulatedDbException("Simulated fatal database connection failure (0x80004005).", 10054),
                FailureType.Timeout => new TimeoutException("Database command execution timed out after CommandTimeout exceeded."),
                _ => new InvalidOperationException("Unknown failure type")
            };
        }

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class InFlightConflictStore : IIdempotencyStore
    {
        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.InFlightConflict, null, null, null, fingerprint));

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class SimulatedDbException : DbException
    {
        public SimulatedDbException(string message, int errorCode) : base(message, errorCode) { }
    }

    private sealed class DefaultEndpointFilterInvocationContext : EndpointFilterInvocationContext
    {
        public DefaultEndpointFilterInvocationContext(HttpContext httpContext)
        {
            HttpContext = httpContext;
        }

        public override HttpContext HttpContext { get; }
        public override IList<object?> Arguments { get; } = new List<object?>();
        public override T GetArgument<T>(int index) => (T)Arguments[index]!;
    }

    #endregion
}
