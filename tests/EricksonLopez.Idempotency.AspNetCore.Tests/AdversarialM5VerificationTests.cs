// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace EricksonLopez.Idempotency.AspNetCore.Tests;

public sealed class AdversarialM5VerificationTests
{
    // CHALLENGE 1: Hasher Delimiter Collision Challenge

    [Fact]
    public void Challenge1_Hasher_BoundaryShiftingAcrossAllFields_EliminatesCollisions()
    {
        // Boundary shift between operationName and scope
        var hash1 = IdempotencyFingerprintHasher.Compute("Op:1", "Scope", "tenant-1", "user-1", []);
        var hash2 = IdempotencyFingerprintHasher.Compute("Op", "1:Scope", "tenant-1", "user-1", []);
        hash1.Should().NotBe(hash2, "Boundary shifting between operation and scope must not collide");

        // Boundary shift between scope and tenantId
        var hash3 = IdempotencyFingerprintHasher.Compute("Op", "orders:tenant", "1", "user-1", []);
        var hash4 = IdempotencyFingerprintHasher.Compute("Op", "orders", "tenant:1", "user-1", []);
        hash3.Should().NotBe(hash4, "Boundary shifting between scope and tenantId must not collide");

        // Boundary shift between tenantId and authenticatedSubject
        var hash5 = IdempotencyFingerprintHasher.Compute("Op", "orders", "tenant-1:user", "1", []);
        var hash6 = IdempotencyFingerprintHasher.Compute("Op", "orders", "tenant-1", "user:1", []);
        hash5.Should().NotBe(hash6, "Boundary shifting between tenantId and subject must not collide");

        // Boundary shift between subject and payload
        var hash7 = IdempotencyFingerprintHasher.Compute("Op", "orders", "tenant-1", "user1", Encoding.UTF8.GetBytes("23"));
        var hash8 = IdempotencyFingerprintHasher.Compute("Op", "orders", "tenant-1", "user", Encoding.UTF8.GetBytes("123"));
        hash7.Should().NotBe(hash8, "Boundary shifting between subject and payload must not collide");
    }

    [Fact]
    public void Challenge1_Hasher_NullVsEmptyVsLiteralNullSubject_ProducesDistinctHashes()
    {
        var hashNull = IdempotencyFingerprintHasher.Compute("POST", "/checkout", "tenant-1", null, []);
        var hashEmpty = IdempotencyFingerprintHasher.Compute("POST", "/checkout", "tenant-1", "", []);
        var hashLiteralNull = IdempotencyFingerprintHasher.Compute("POST", "/checkout", "tenant-1", "null", []);
        var hashZeroChar = IdempotencyFingerprintHasher.Compute("POST", "/checkout", "tenant-1", "\0", []);

        var set = new HashSet<string> { hashNull, hashEmpty, hashLiteralNull, hashZeroChar };
        set.Count.Should().Be(4, "null, empty, 'null' string, and '\\0' string must all produce distinct hashes");
    }

    [Fact]
    public void Challenge1_Hasher_MultiByteUtf8AndColonStressPermutations_ProduceZeroCollisions()
    {
        var hashes = new HashSet<string>();
        var segments = new[] { "api", "v1", "pay:ments", "checkout", "tenant:alpha", "user@domain.com", "🚀emoji", "ñandú" };

        for (int i = 0; i < segments.Length; i++)
        {
            for (int j = 0; j < segments.Length; j++)
            {
                var op = segments[i];
                var scope = segments[j];
                var hash = IdempotencyFingerprintHasher.Compute(op, scope, "tenant", "subject", [1, 2, 3]);
                hashes.Add(hash).Should().BeTrue($"Hash for ({op}, {scope}) must be unique");
            }
        }

        hashes.Count.Should().Be(segments.Length * segments.Length);
    }

    // CHALLENGE 2: IdempotencyScope Contract Challenge

    [Fact]
    public void Challenge2_IdempotencyScope_SatisfiesCompareToAndEqualsEquivalence()
    {
        var scopes = new[]
        {
            new IdempotencyScope("orders.create"),
            new IdempotencyScope("ORDERS.CREATE"),
            new IdempotencyScope("orders.cancel"),
            new IdempotencyScope("orders.create.v2"),
            new IdempotencyScope("a"),
            new IdempotencyScope("z")
        };

        for (int i = 0; i < scopes.Length; i++)
        {
            for (int j = 0; j < scopes.Length; j++)
            {
                var a = scopes[i];
                var b = scopes[j];

                int cmp = a.CompareTo(b);
                bool eq = a.Equals(b);
                bool opEq = a == b;

                // Invariant: a.CompareTo(b) == 0 <=> a.Equals(b)
                if (cmp == 0)
                {
                    eq.Should().BeTrue($"When a.CompareTo(b) == 0, a.Equals(b) must be true for '{a}' and '{b}'");
                    opEq.Should().BeTrue($"When a.CompareTo(b) == 0, (a == b) must be true for '{a}' and '{b}'");
                }
                else
                {
                    eq.Should().BeFalse($"When a.CompareTo(b) != 0, a.Equals(b) must be false for '{a}' and '{b}'");
                    opEq.Should().BeFalse($"When a.CompareTo(b) != 0, (a == b) must be false for '{a}' and '{b}'");
                }

                // Invariant: Antisymmetry
                int cmpReverse = b.CompareTo(a);
                Math.Sign(cmp).Should().Be(-Math.Sign(cmpReverse), "CompareTo must be antisymmetric");
            }
        }
    }

    [Fact]
    public void Challenge2_IdempotencyScope_NonGenericIComparable_HandlesNullAndTypeSafety()
    {
        IComparable scope = new IdempotencyScope("orders.checkout");

        // Null comparison returns positive
        scope.CompareTo(null).Should().BeGreaterThan(0, "IComparable.CompareTo(null) must return > 0 per .NET guidelines");

        // Same type boxed
        scope.CompareTo((object)new IdempotencyScope("orders.checkout")).Should().Be(0);

        // Invalid types throw ArgumentException
        var actString = () => scope.CompareTo("invalid-string");
        actString.Should().Throw<ArgumentException>();

        var actInt = () => scope.CompareTo(42);
        actInt.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Challenge2_IdempotencyScope_BoundaryAndCollectionInvariants()
    {
        // 64-char boundary
        var maxScope = new IdempotencyScope(new string('a', 64));
        maxScope.Value.Length.Should().Be(64);

        var actOverflow = () => new IdempotencyScope(new string('a', 65));
        actOverflow.Should().Throw<ArgumentOutOfRangeException>();

        // HashSet and SortedSet agreement
        var list = new[]
        {
            new IdempotencyScope("checkout"),
            new IdempotencyScope("CHECKOUT"),
            new IdempotencyScope("billing"),
            new IdempotencyScope("orders")
        };

        var hashSet = new HashSet<IdempotencyScope>(list);
        var sortedSet = new SortedSet<IdempotencyScope>(list);

        hashSet.Count.Should().Be(sortedSet.Count);
        sortedSet.Should().BeEquivalentTo(hashSet);
    }

    // CHALLENGE 3: IOptions Binding Challenge

    [Fact]
    public void Challenge3_IOptionsBinding_ServicesConfigure_PropagatesIntoIOptions()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();

        // Consumer configures IdempotencyOptions via standard services.Configure
        services.Configure<IdempotencyOptions>(opt =>
        {
            opt.HeaderName = "X-Adversarial-Key";
            opt.DefaultLeaseDuration = TimeSpan.FromMinutes(15);
            opt.AllowEmptyTenant = true;
        });

        services.AddAspNetCoreIdempotency();

        var sp = services.BuildServiceProvider();
        var ioptions = sp.GetRequiredService<IOptions<IdempotencyOptions>>();

        // EMPIRICAL CHALLENGE: Does services.Configure propagate to IOptions<IdempotencyOptions>?
        ioptions.Value.HeaderName.Should().Be("X-Adversarial-Key");
        ioptions.Value.DefaultLeaseDuration.Should().Be(TimeSpan.FromMinutes(15));
        ioptions.Value.AllowEmptyTenant.Should().BeTrue();
    }

    [Fact]
    public void Challenge3_IOptionsBinding_PostConfigure_PropagatesIntoIOptions()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();

        services.AddAspNetCoreIdempotency();

        // Consumer configures IdempotencyOptions AFTER AddAspNetCoreIdempotency
        services.Configure<IdempotencyOptions>(opt =>
        {
            opt.HeaderName = "X-Post-Configured-Key";
            opt.AllowEmptyTenant = true;
        });

        var sp = services.BuildServiceProvider();
        var ioptions = sp.GetRequiredService<IOptions<IdempotencyOptions>>();

        ioptions.Value.HeaderName.Should().Be("X-Post-Configured-Key");
        ioptions.Value.AllowEmptyTenant.Should().BeTrue();
    }

    [Fact]
    public async Task Challenge3_Middleware_WithServicesConfigure_UsesConfiguredHeader()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();

        services.Configure<IdempotencyOptions>(opt =>
        {
            opt.HeaderName = "X-External-Header";
            opt.AllowEmptyTenant = true;
        });

        services.AddAspNetCoreIdempotency();

        var sp = services.BuildServiceProvider();
        var store = sp.GetRequiredService<IIdempotencyStore>();
        var optionsAccessor = sp.GetRequiredService<IOptions<IdempotencyOptions>>();

        var executed = false;
        var middleware = new IdempotencyMiddleware(ctx =>
        {
            executed = true;
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/test";
        context.Request.Headers["X-External-Header"] = "key-123";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context, store, optionsAccessor);
        executed.Should().BeTrue();

        // When the bug is present: middleware looks for "Idempotency-Key", does NOT find it,
        // and does NOT record idempotency in the store. So on replay:
        var replayContext = new DefaultHttpContext();
        replayContext.Request.Method = "POST";
        replayContext.Request.Path = "/api/test";
        replayContext.Request.Headers["X-External-Header"] = "key-123";
        replayContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        replayContext.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(replayContext, store, optionsAccessor);

        replayContext.Response.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true",
            "Middleware must recognize the custom header configured via services.Configure<IdempotencyOptions>");
    }

    // CHALLENGE 4: Context Accessor Challenge

    [Fact]
    public async Task Challenge4_ContextAccessor_PopulatesDuringExecution_AndClearsOnExceptionInFinally()
    {
        var store = new InMemoryIdempotencyStore();
        var options = Options.Create(new IdempotencyOptions { AllowEmptyTenant = true });
        var contextAccessor = new AsyncLocalIdempotencyContextAccessor();

        IdempotencyContext? capturedContext = null;
        var key = new IdempotencyKey("context-err-key");

        var middleware = new IdempotencyMiddleware(ctx =>
        {
            capturedContext = contextAccessor.IdempotencyContext;
            throw new InvalidOperationException("Business failure inside handler");
        });

        var httpContext = new DefaultHttpContext();
        httpContext.Items["TenantId"] = Guid.NewGuid();
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/api/v1/fail";
        httpContext.Request.Headers["Idempotency-Key"] = key.Value;
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        httpContext.Response.Body = new MemoryStream();

        var act = () => middleware.InvokeAsync(httpContext, store, options, contextAccessor);
        await act.Should().ThrowAsync<InvalidOperationException>();

        capturedContext.Should().NotBeNull("Context must be present during handler execution even if it later throws");
        capturedContext!.Key.Should().Be(key);
        capturedContext.Scope.Should().Be("/api/v1/fail");

        contextAccessor.IdempotencyContext.Should().BeNull("Context accessor MUST be cleared in finally block even on unhandled exception");
    }

    [Fact]
    public async Task Challenge4_ContextAccessor_EndpointFilter_ClearsOnExceptionInFinally()
    {
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions { AllowEmptyTenant = true };
        var contextAccessor = new AsyncLocalIdempotencyContextAccessor();

        IdempotencyContext? capturedContext = null;
        var key = new IdempotencyKey("filter-err-key");

        var filter = new IdempotentEndpointFilter(store, options, contextAccessor);

        var httpContext = new DefaultHttpContext();
        httpContext.Items["TenantId"] = Guid.NewGuid();
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/api/v1/endpoint-err";
        httpContext.Request.Headers["Idempotency-Key"] = key.Value;
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        httpContext.Response.Body = new MemoryStream();

        var endpointContext = new DefaultEndpointFilterInvocationContext(httpContext);

        var act = () => filter.InvokeAsync(endpointContext, ctx =>
        {
            capturedContext = contextAccessor.IdempotencyContext;
            throw new InvalidOperationException("Filter handler crash");
        }).AsTask();

        await act.Should().ThrowAsync<InvalidOperationException>();

        capturedContext.Should().NotBeNull();
        contextAccessor.IdempotencyContext.Should().BeNull("Endpoint filter must clear context in finally block on exception");
    }

    // CHALLENGE 5: Socket Disconnect Invariant Challenge

    [Fact]
    public async Task Challenge5_SocketDisconnect_DuringResponseStreaming_DoesNotMutateToFailed()
    {
        var recordingStore = new RecordingTestStore();
        var options = Options.Create(new IdempotencyOptions { AllowEmptyTenant = true });
        var tenant = Guid.NewGuid();
        var key = new IdempotencyKey("socket-drop-key");

        var handlerExecuted = false;
        var middleware = new IdempotencyMiddleware(async ctx =>
        {
            handlerExecuted = true;
            ctx.Response.StatusCode = 200;
            ctx.Response.Headers["X-Custom-Result"] = "success-value";
            await ctx.Response.WriteAsync("{\"orderId\":999,\"status\":\"Paid\"}");
        });

        // Request 1: Client disconnects during response stream copy
        var cts = new CancellationTokenSource();
        var ctx1 = new DefaultHttpContext();
        ctx1.Items["TenantId"] = tenant;
        ctx1.Request.Method = "POST";
        ctx1.Request.Path = "/api/v1/checkout";
        ctx1.Request.Headers["Idempotency-Key"] = key.Value;
        ctx1.RequestAborted = cts.Token;
        ctx1.Response.Body = new CancellingStream(cts);

        // Execute middleware - must swallow socket cancellation and not mark failed
        await middleware.InvokeAsync(ctx1, recordingStore, options);

        handlerExecuted.Should().BeTrue("Downstream handler completed successfully");
        recordingStore.MarkCompletedCalls.Should().Be(1, "Record was successfully committed to store");
        recordingStore.MarkFailedCalls.Should().Be(0, "CRITICAL INVARIANT: Client socket drop must NOT call MarkFailedAsync");

        // Verify the stored record is completed
        var stored = recordingStore.StoredResponses[key.Value];
        stored.StatusCode.Should().Be(200);
        Encoding.UTF8.GetString(stored.Body.Span).Should().Be("{\"orderId\":999,\"status\":\"Paid\"}");
        stored.Headers.Should().ContainKey("X-Custom-Result");

        // Request 2: Reconnection retry with the same key
        handlerExecuted = false;
        var ctx2 = new DefaultHttpContext();
        ctx2.Items["TenantId"] = tenant;
        ctx2.Request.Method = "POST";
        ctx2.Request.Path = "/api/v1/checkout";
        ctx2.Request.Headers["Idempotency-Key"] = key.Value;
        using var bodyStream2 = new MemoryStream();
        ctx2.Response.Body = bodyStream2;

        await middleware.InvokeAsync(ctx2, recordingStore, options);

        handlerExecuted.Should().BeFalse("Business logic must NOT be re-executed on reconnect replay");
        ctx2.Response.StatusCode.Should().Be(200);
        ctx2.Response.Headers["X-Idempotency-Replayed"].ToString().Should().Be("true");
        ctx2.Response.Headers["X-Custom-Result"].ToString().Should().Be("success-value");
        Encoding.UTF8.GetString(bodyStream2.ToArray()).Should().Be("{\"orderId\":999,\"status\":\"Paid\"}");
    }

    [Fact]
    public async Task Challenge5_BusinessCancellation_BeforeCompletion_DoesMarkFailed()
    {
        var recordingStore = new RecordingTestStore();
        var options = Options.Create(new IdempotencyOptions { AllowEmptyTenant = true });
        var tenant = Guid.NewGuid();
        var key = new IdempotencyKey("business-cancel-key");

        var middleware = new IdempotencyMiddleware(ctx =>
        {
            // Business logic itself is cancelled before completion
            throw new OperationCanceledException("Upstream service timed out");
        });

        var httpContext = new DefaultHttpContext();
        httpContext.Items["TenantId"] = tenant;
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/api/v1/checkout";
        httpContext.Request.Headers["Idempotency-Key"] = key.Value;
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        httpContext.Response.Body = new MemoryStream();

        var act = () => middleware.InvokeAsync(httpContext, recordingStore, options);
        await act.Should().ThrowAsync<OperationCanceledException>();

        recordingStore.MarkFailedCalls.Should().Be(1, "When business logic aborts before completion, record must be marked failed");
        recordingStore.MarkCompletedCalls.Should().Be(0);
    }

    // Test Helpers

    private sealed class CancellingStream : MemoryStream
    {
        private readonly CancellationTokenSource _cts;

        public CancellingStream(CancellationTokenSource cts) => _cts = cts;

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

    private sealed class RecordingTestStore : IIdempotencyStore
    {
        public int MarkCompletedCalls { get; private set; }
        public int MarkFailedCalls { get; private set; }
        public Dictionary<string, CachedIdempotencyResponse> StoredResponses { get; } = new();

        private readonly Guid _owner = Guid.NewGuid();
        private const int Version = 1;

        public Task<IdempotencyClaimResult> TryAcquireAsync(
            Guid tenantId,
            string scope,
            IdempotencyKey key,
            string fingerprint,
            TimeSpan leaseDuration,
            TimeSpan retentionDuration,
            CancellationToken cancellationToken = default)
        {
            if (StoredResponses.TryGetValue(key.Value, out var cached))
            {
                return Task.FromResult(new IdempotencyClaimResult(
                    ClaimResultStatus.CompletedReplay,
                    null,
                    null,
                    cached,
                    fingerprint));
            }

            return Task.FromResult(new IdempotencyClaimResult(
                ClaimResultStatus.AcquiredNew,
                _owner,
                Version,
                null,
                fingerprint));
        }

        public Task<bool> MarkCompletedAsync(
            Guid tenantId,
            string scope,
            IdempotencyKey key,
            Guid ownerToken,
            int concurrencyVersion,
            int statusCode,
            IReadOnlyDictionary<string, string[]> headers,
            ReadOnlyMemory<byte> responseBody,
            TimeSpan retentionDuration,
            CancellationToken cancellationToken = default)
        {
            MarkCompletedCalls++;
            StoredResponses[key.Value] = new CachedIdempotencyResponse(
                statusCode,
                headers,
                responseBody.ToArray());
            return Task.FromResult(true);
        }

        public Task<bool> MarkFailedAsync(
            Guid tenantId,
            string scope,
            IdempotencyKey key,
            Guid ownerToken,
            int concurrencyVersion,
            CancellationToken cancellationToken = default)
        {
            MarkFailedCalls++;
            return Task.FromResult(true);
        }

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }

    private sealed class DefaultEndpointFilterInvocationContext : EndpointFilterInvocationContext
    {
        public DefaultEndpointFilterInvocationContext(HttpContext httpContext) => HttpContext = httpContext;
        public override HttpContext HttpContext { get; }
        public override IList<object?> Arguments { get; } = new List<object?>();
        public override T GetArgument<T>(int index) => (T)Arguments[index]!;
    }
}
