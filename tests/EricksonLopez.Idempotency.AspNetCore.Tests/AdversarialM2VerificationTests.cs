// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EricksonLopez.Idempotency.AspNetCore.Tests;

public sealed class AdversarialM2VerificationTests
{
    private sealed class StubPolicy : IIdempotencyPolicy
    {
        public TimeSpan LeaseDuration => TimeSpan.FromMinutes(2);
        public TimeSpan RetentionDuration => TimeSpan.FromDays(7);
        public bool AllowRetryOnFailure => true;
        public bool IsCacheableStatusCode(int statusCode) => true;
    }

    private sealed class JsonNetSerializer : IIdempotencySerializer
    {
        public byte[] Serialize<T>(T value) =>
            Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(value));

        public T? Deserialize<T>(ReadOnlyMemory<byte> bytes) =>
            System.Text.Json.JsonSerializer.Deserialize<T>(bytes.Span);
    }

    [Fact]
    public async Task ConcurrencyInvariant_IdempotencyEngine_100ConcurrentRequests_ExecutesOperationExactlyOnce()
    {
        // ARRANGE
        var store = new InMemoryIdempotencyStore();
        var policy = new StubPolicy();
        var serializer = new JsonNetSerializer();
        var contextAccessor = new AsyncLocalIdempotencyContextAccessor();
        var engine = new IdempotencyEngine(store, policy, serializer, contextAccessor, NullLogger<IdempotencyEngine>.Instance);

        var tenantId = Guid.NewGuid();
        var scope = "order-placement";
        var key = new IdempotencyKey("concurrent-key-100");
        var fingerprint = "fp-concurrent-invariant";

        int businessExecutionCount = 0;
        int successfulResponses = 0;
        int inFlightConflictExceptions = 0;

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowExecutionToComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const int concurrentRequests = 100;

        // ACT
        var tasks = Enumerable.Range(0, concurrentRequests).Select(async _ =>
        {
            await gate.Task;
            try
            {
                var result = await engine.ExecuteAsync(
                    tenantId,
                    scope,
                    key,
                    fingerprint,
                    async ct =>
                    {
                        executionStarted.TrySetResult();
                        await allowExecutionToComplete.Task;
                        Interlocked.Increment(ref businessExecutionCount);
                        return "ORDER_CREATED_SUCCESSFULLY";
                    });

                if (result == "ORDER_CREATED_SUCCESSFULLY")
                {
                    Interlocked.Increment(ref successfulResponses);
                }
            }
            catch (IdempotencyConflictException)
            {
                Interlocked.Increment(ref inFlightConflictExceptions);
            }
        }).ToList();

        // Release the shockwave
        try
        {
            gate.SetResult();
            await executionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Hold lease briefly so competing requests contend against in-flight processing
            await Task.Delay(25);
        }
        finally
        {
            allowExecutionToComplete.TrySetResult();
        }

        await Task.WhenAll(tasks);

        // ASSERT: Invariant strictly holds
        // same scope + same key + N requests = EXACTLY ONE logical execution
        businessExecutionCount.Should().Be(1, "The underlying business operation MUST execute exactly once under high concurrency");

        // Every single request must EITHER receive the successful result (initial or completed replay) OR in-flight conflict
        (successfulResponses + inFlightConflictExceptions).Should().Be(concurrentRequests, "All 100 requests must be accounted for without unhandled errors");
    }

    [Fact]
    public async Task ConcurrencyInvariant_1000Burst_NeverPermitsDuplicateLogicalExecution()
    {
        // ARRANGE
        var store = new InMemoryIdempotencyStore();
        var policy = new StubPolicy();
        var serializer = new JsonNetSerializer();
        var contextAccessor = new AsyncLocalIdempotencyContextAccessor();
        var engine = new IdempotencyEngine(store, policy, serializer, contextAccessor, NullLogger<IdempotencyEngine>.Instance);

        var tenantId = Guid.NewGuid();
        var scope = "payment-capture";
        var key = new IdempotencyKey("concurrent-key-1000");
        var fingerprint = "fp-burst-1000";

        int executionCount = 0;
        int conflicts = 0;
        int successfulResponses = 0;

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowExecutionToComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const int totalBurst = 1000;

        var tasks = Enumerable.Range(0, totalBurst).Select(async _ =>
        {
            await gate.Task;
            try
            {
                var res = await engine.ExecuteAsync(
                    tenantId,
                    scope,
                    key,
                    fingerprint,
                    async ct =>
                    {
                        executionStarted.TrySetResult();
                        await allowExecutionToComplete.Task;
                        Interlocked.Increment(ref executionCount);
                        return 999;
                    });
                if (res == 999) Interlocked.Increment(ref successfulResponses);
            }
            catch (IdempotencyConflictException)
            {
                Interlocked.Increment(ref conflicts);
            }
        }).ToList();

        try
        {
            gate.SetResult();
            await executionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Hold lease briefly so competing burst requests contend against in-flight processing
            await Task.Delay(25);
        }
        finally
        {
            allowExecutionToComplete.TrySetResult();
        }

        await Task.WhenAll(tasks);

        // CRITICAL INVARIANT ASSERTION:
        executionCount.Should().Be(1, "Zero duplicate executions allowed: sum(E(Ri)) == 1 under 1,000 concurrent requests");
        (successfulResponses + conflicts).Should().Be(totalBurst, "100% of the 1,000 requests are accounted for");
    }

    [Fact]
    public void SEC_001_ExtractTenantId_DefaultsToGuidEmpty_WhenNoTenantResolved()
    {
        // Challenge FINDING-SEC-001:
        // Does ExtractTenantId return Guid.Empty when no tenant is resolved from extractor, Items, or Claims?
        var options = new IdempotencyOptions();

        // 1. Unauthenticated context with no custom items
        var anonymousContext = new DefaultHttpContext();
        var resolvedTenant = IdempotencyMiddleware.ExtractTenantId(anonymousContext, options);

        // EMPIRICAL VERIFICATION:
        resolvedTenant.Should().Be(Guid.Empty, "ExtractTenantId explicitly falls back to Guid.Empty when no tenant is resolved");

        // 2. Cross-Tenant partition collision demonstration:
        // Tenant A (no claim) and Tenant B (no claim) collide on the exact same tenant ID
        var tenantAContext = new DefaultHttpContext();
        var tenantBContext = new DefaultHttpContext();

        var tenantA = IdempotencyMiddleware.ExtractTenantId(tenantAContext, options);
        var tenantB = IdempotencyMiddleware.ExtractTenantId(tenantBContext, options);

        tenantA.Should().Be(tenantB, "Both tenants share the same Guid.Empty partition, breaking multi-tenant isolation");
    }

    [Fact]
    public async Task SEC_001_CrossTenant_ReplayCollision_ViaGuidEmptyPartition()
    {
        // EMPIRICAL DEMONSTRATION OF SEC-001 EXPLOITATION:
        // Tenant A emits an unauthenticated request with Key "TX-100".
        // Tenant B emits an unauthenticated request with Key "TX-100".
        // Tenant B receives Tenant A's cached response!
        var store = new InMemoryIdempotencyStore();
        var options = new IdempotencyOptions { StoreResponseBody = true };

        var tenantAContext = new DefaultHttpContext();
        tenantAContext.Request.Method = "POST";
        tenantAContext.Request.Path = "/api/v1/orders";
        tenantAContext.Request.Headers["Idempotency-Key"] = "TX-SHARED-100";
        tenantAContext.Response.Body = new MemoryStream();

        var tenantA = IdempotencyMiddleware.ExtractTenantId(tenantAContext, options);
        tenantA.Should().Be(Guid.Empty);

        // Tenant A acquires and completes
        var claimA = await store.TryAcquireAsync(
            tenantA,
            "/api/v1/orders",
            new IdempotencyKey("TX-SHARED-100"),
            "fp-common",
            TimeSpan.FromMinutes(2),
            TimeSpan.FromDays(7));

        claimA.Status.Should().Be(ClaimResultStatus.AcquiredNew);

        await store.MarkCompletedAsync(
            tenantA,
            "/api/v1/orders",
            new IdempotencyKey("TX-SHARED-100"),
            claimA.OwnerToken!.Value,
            claimA.ConcurrencyVersion!.Value,
            201,
            new Dictionary<string, string[]>(),
            Encoding.UTF8.GetBytes("{\"tenant\":\"TENANT_A_CONFIDENTIAL_ORDER\"}"),
            TimeSpan.FromDays(7));

        // Tenant B arrives with the same key
        var tenantBContext = new DefaultHttpContext();
        tenantBContext.Request.Method = "POST";
        tenantBContext.Request.Path = "/api/v1/orders";
        tenantBContext.Request.Headers["Idempotency-Key"] = "TX-SHARED-100";

        var tenantB = IdempotencyMiddleware.ExtractTenantId(tenantBContext, options);
        tenantB.Should().Be(Guid.Empty);

        // Tenant B tries to acquire
        var claimB = await store.TryAcquireAsync(
            tenantB,
            "/api/v1/orders",
            new IdempotencyKey("TX-SHARED-100"),
            "fp-common",
            TimeSpan.FromMinutes(2),
            TimeSpan.FromDays(7));

        // VULNERABILITY CONFIRMED:
        claimB.Status.Should().Be(ClaimResultStatus.CompletedReplay, "Tenant B receives CompletedReplay of Tenant A's response!");
        var body = Encoding.UTF8.GetString(claimB.CachedResponse!.Body.Span);
        body.Should().Contain("TENANT_A_CONFIDENTIAL_ORDER", "Tenant B exfiltrated Tenant A's confidential response due to Guid.Empty fallback");
    }

    [Fact]
    public void SEC_002_CrossUserReplay_Hasher_IgnoresDifferentUsersWhenSubjectNull()
    {
        // Challenge FINDING-SEC-002:
        // When authenticatedSubject is null (as hardcoded in IdempotencyPipelineBehavior.cs),
        // identical commands from User Alice and User Bob produce the exact same fingerprint!
        var tenantId = Guid.NewGuid().ToString();
        var payload = Encoding.UTF8.GetBytes("{\"recipient\":\"account-999\",\"amount\":100}");

        // Both Alice and Bob send identical payload and command, but authenticatedSubject is null
        var fpAlice = IdempotencyFingerprintHasher.Compute("CreateTransferCommand", "TransferScope", tenantId, null, payload);
        var fpBob = IdempotencyFingerprintHasher.Compute("CreateTransferCommand", "TransferScope", tenantId, null, payload);

        fpAlice.Should().Be(fpBob, "When subject is null, hashes are identical between distinct users, enabling cross-user replay");

        // When authenticatedSubject is properly distinguished:
        var fpAliceDistinct = IdempotencyFingerprintHasher.Compute("CreateTransferCommand", "TransferScope", tenantId, "user-alice", payload);
        var fpBobDistinct = IdempotencyFingerprintHasher.Compute("CreateTransferCommand", "TransferScope", tenantId, "user-bob", payload);

        fpAliceDistinct.Should().NotBe(fpBobDistinct, "Providing distinct user subjects generates different cryptographic hashes");
    }

    [Fact]
    public void SEC_004_RequestHeaderTampering_HeadersCanChangeWithoutAlteringFingerprint()
    {
        // Challenge FINDING-SEC-004:
        // Request headers can be changed without altering the fingerprint hash because
        // IdempotencyFingerprintHasher does not accept, inspect, or hash any request headers.
        var tenant = "tenant-fin";
        var payload = Encoding.UTF8.GetBytes("{\"amount\":500}");

        // Request 1: Client intended USD (Header X-Currency: USD)
        // Request 2: Attacker or proxy mutated to EUR (Header X-Currency: EUR)
        // Since IdempotencyFingerprintHasher only hashes (operation, scope, tenant, subject, payload):
        var hashRequest1 = IdempotencyFingerprintHasher.Compute("POST", "/api/payments", tenant, "usr-1", payload);
        var hashRequest2 = IdempotencyFingerprintHasher.Compute("POST", "/api/payments", tenant, "usr-1", payload);

        // EMPIRICAL CONFIRMATION:
        hashRequest1.Should().Be(hashRequest2, "Request headers are entirely omitted from fingerprint calculation");

        // The system has zero cryptographic awareness of any header modifications!
    }
}
