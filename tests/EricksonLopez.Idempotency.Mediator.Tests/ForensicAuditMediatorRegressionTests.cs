// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Testing;
using EricksonLopez.Mediator;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Idempotency.Mediator.Tests;

/// <summary>
/// Regression tests verifying remediation of forensic audit findings in <see cref="EricksonLopez.Idempotency.Mediator"/>
/// (FND-MED-001, FND-MED-002).
/// </summary>
public sealed class ForensicAuditMediatorRegressionTests
{
    [Fact]
    public async Task Handle_WhenAllowEmptyTenantIsFalseAndTenantIdIsEmpty_ThrowsInvalidOperationException()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        services.AddIdempotencyCore(o => o.AllowEmptyTenant = false);
        services.AddMediatorIdempotency();

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var behavior = scope.ServiceProvider.GetRequiredService<IPipelineBehavior<SampleCommand, string>>();

        var cmd = new SampleCommand(Guid.Empty, new IdempotencyKey("k-empty-tenant"));
        var next = new DelegateNext<string>(() => ValueTask.FromResult("ok"));

        var act = async () => await behavior.Handle(cmd, next, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*TenantId cannot be Guid.Empty*SampleCommand*AllowEmptyTenant is false*");
    }

    [Fact]
    public async Task Handle_WhenIdempotencyOptionsEnabledIsFalse_BypassesIdempotencyStoreCompletely()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        services.AddIdempotencyCore(o =>
        {
            o.Enabled = false;
            o.AllowEmptyTenant = true;
        });
        services.AddMediatorIdempotency();

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var behavior = scope.ServiceProvider.GetRequiredService<IPipelineBehavior<SampleCommand, string>>();

        var calls = 0;
        var cmd = new SampleCommand(Guid.NewGuid(), new IdempotencyKey("k-disabled"));
        var next = new DelegateNext<string>(() =>
        {
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult($"run-{calls}");
        });

        var r1 = await behavior.Handle(cmd, next, CancellationToken.None);
        var r2 = await behavior.Handle(cmd, next, CancellationToken.None);

        calls.Should().Be(2);
        r1.Should().Be("run-1");
        r2.Should().Be("run-2");
    }

    [Fact]
    public async Task Handle_ClosedGenericRequestWithoutExplicitScope_UsesVersionInvariantScopeWithoutAssemblyVersionMetadata()
    {
        var spyStore = new ScopeSpyStore();
        var services = new ServiceCollection();
        services.AddSingleton<IIdempotencyStore>(spyStore);
        services.AddIdempotencyCore(o =>
        {
            o.AllowEmptyTenant = true;
            o.UseVersionInvariantGenericRequestScopes = true;
        });
        services.AddMediatorIdempotency();

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var behavior = scope.ServiceProvider.GetRequiredService<IPipelineBehavior<GenericBatchCommand<List<string>>, int>>();

        var cmd = new GenericBatchCommand<List<string>>(Guid.NewGuid(), new IdempotencyKey("k-gen"), ["a", "b"]);
        var next = new DelegateNext<int>(() => ValueTask.FromResult(2));

        await behavior.Handle(cmd, next, CancellationToken.None);

        var brittleClrFullNameHash = ScopeHasher.Normalize(typeof(GenericBatchCommand<List<string>>).FullName!);
        spyStore.LastScope.Should().NotBeNull();
        spyStore.LastScope.Should().NotBe(brittleClrFullNameHash,
            "Closed generic request scope must strip assembly Version/Culture/PublicKeyToken so BCL or assembly version bumps do not invalidate live idempotency keys");
    }

    [Fact]
    public async Task Handle_GenericArrayAndNestedGenericRequests_ProduceDistinctCollisionFreeVersionInvariantScopes()
    {
        var spyStore = new ScopeSpyStore();
        var services = new ServiceCollection();
        services.AddSingleton<IIdempotencyStore>(spyStore);
        services.AddIdempotencyCore(o =>
        {
            o.AllowEmptyTenant = true;
            o.UseVersionInvariantGenericRequestScopes = true;
        });
        services.AddMediatorIdempotency();

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();

        var intArrBehavior = scope.ServiceProvider.GetRequiredService<IPipelineBehavior<GenericBatchCommand<List<int>[]>, int>>();
        var strArrBehavior = scope.ServiceProvider.GetRequiredService<IPipelineBehavior<GenericBatchCommand<List<string>[]>, int>>();

        await intArrBehavior.Handle(new GenericBatchCommand<List<int>[]>(Guid.NewGuid(), new IdempotencyKey("k-arr-1"), []), new DelegateNext<int>(() => ValueTask.FromResult(1)), CancellationToken.None);
        var intArrScope = spyStore.LastScope;

        await strArrBehavior.Handle(new GenericBatchCommand<List<string>[]>(Guid.NewGuid(), new IdempotencyKey("k-arr-2"), []), new DelegateNext<int>(() => ValueTask.FromResult(1)), CancellationToken.None);
        var strArrScope = spyStore.LastScope;

        intArrScope.Should().NotBeNullOrWhiteSpace();
        strArrScope.Should().NotBeNullOrWhiteSpace();
        intArrScope.Should().NotBe(strArrScope, "Generic element types inside array arguments must preserve distinct scope identities");
    }

    [Fact]
    public void BuildVersionInvariantTypeName_ComplexClrTypes_FormatsDeterministically()
    {
        IdempotencyPipelineBehavior<object, object>.BuildVersionInvariantTypeName(typeof(int))
            .Should().Be("System.Int32");

        IdempotencyPipelineBehavior<object, object>.BuildVersionInvariantTypeName(typeof(int[]))
            .Should().Be("System.Int32[]");

        IdempotencyPipelineBehavior<object, object>.BuildVersionInvariantTypeName(typeof(int[,]))
            .Should().Be("System.Int32[,]");

        IdempotencyPipelineBehavior<object, object>.BuildVersionInvariantTypeName(typeof(int[,,]))
            .Should().Be("System.Int32[,,]");

        IdempotencyPipelineBehavior<object, object>.BuildVersionInvariantTypeName(typeof(int).MakeByRefType())
            .Should().Be("System.Int32&");

        IdempotencyPipelineBehavior<object, object>.BuildVersionInvariantTypeName(typeof(int).MakePointerType())
            .Should().Be("System.Int32*");

        var anonType = new { Id = 1 }.GetType();
        anonType.Namespace.Should().BeNull();
        IdempotencyPipelineBehavior<object, object>.BuildVersionInvariantTypeName(anonType)
            .Should().NotStartWith(".");

        IdempotencyPipelineBehavior<object, object>.BuildVersionInvariantTypeName(typeof(Dictionary<string, List<int>[]>))
            .Should().Be("System.Collections.Generic.Dictionary<System.String,System.Collections.Generic.List<System.Int32>[]>");

        IdempotencyPipelineBehavior<object, object>.BuildVersionInvariantTypeName(typeof(OuterPlain.InnerPlain))
            .Should().Be("EricksonLopez.Idempotency.Mediator.Tests.ForensicAuditMediatorRegressionTests+OuterPlain+InnerPlain");

        IdempotencyPipelineBehavior<object, object>.BuildVersionInvariantTypeName(typeof(OuterGen<int>.MiddlePlain.InnerGen<string, bool>))
            .Should().Be("EricksonLopez.Idempotency.Mediator.Tests.ForensicAuditMediatorRegressionTests+OuterGen<System.Int32>+MiddlePlain+InnerGen<System.String,System.Boolean>");
    }

    [Fact]
    public async Task Handle_ConfiguredBehavior_RespectsScopeFallbackAndCustomSpi()
    {
        var spyStore = new ScopeSpyStore();
        var options = new IdempotencyOptions { AllowEmptyTenant = true };
        var serializer = SystemTextJsonIdempotencySerializer.Create(options);
        var policy = new DefaultIdempotencyPolicy(options);
        var customAccessor = new TrackingContextAccessor();

        // 1. 4-arg constructor uses provided IIdempotencyContextAccessor and explicit Scope
        var fourArgBehavior = new IdempotencyPipelineBehavior<CustomScopedCommand, string>(
            spyStore,
            serializer,
            policy,
            customAccessor);

        var explicitCmd = new CustomScopedCommand(Guid.NewGuid(), new IdempotencyKey("k-explicit-scope"), "orders.custom.scope");
        var res1 = await fourArgBehavior.Handle(
            explicitCmd,
            new DelegateNext<string>(() =>
            {
                customAccessor.ObservedDuringHandler = customAccessor.IdempotencyContext;
                return ValueTask.FromResult("ok-explicit");
            }),
            CancellationToken.None);

        res1.Should().Be("ok-explicit");
        spyStore.LastScope.Should().Be("orders.custom.scope");
        customAccessor.ObservedDuringHandler.Should().NotBeNull();
        customAccessor.ObservedDuringHandler!.Key.Should().Be(new IdempotencyKey("k-explicit-scope"));

        // 2. Whitespace Scope falls back to defaultScope, and 7-arg constructor uses injected IIdempotencyFingerprintGenerator
        var engine = new IdempotencyEngine(
            spyStore,
            policy,
            serializer,
            customAccessor,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IdempotencyEngine>.Instance,
            fallbackCache: null,
            options: options);
        var customFpGen = new FixedFingerprintGenerator("CUSTOM-FP-777");
        var sevenArgBehavior = new IdempotencyPipelineBehavior<CustomScopedCommand, string>(
            engine,
            serializer,
            fingerprintGenerator: customFpGen);

        var wsCmd = new CustomScopedCommand(Guid.NewGuid(), new IdempotencyKey("k-ws-scope"), "   ");
        await sevenArgBehavior.Handle(wsCmd, new DelegateNext<string>(() => ValueTask.FromResult("ok-ws")), CancellationToken.None);

        spyStore.LastScope.Should().NotBeNullOrWhiteSpace();
        spyStore.LastScope.Should().NotBe("   ");
        spyStore.LastFingerprint.Should().Be("CUSTOM-FP-777");
    }

    internal static class OuterPlain
    {
        internal sealed class InnerPlain;
    }

    internal static class OuterGen<TOuter>
    {
        internal static class MiddlePlain
        {
            internal sealed class InnerGen<TInner1, TInner2>;
        }
    }

    private sealed record SampleCommand(Guid TenantId, IdempotencyKey IdempotencyKey) : IIdempotentRequest;

    private sealed record CustomScopedCommand(Guid TenantId, IdempotencyKey IdempotencyKey, string? Scope) : IIdempotentRequest;

    private sealed record GenericBatchCommand<TPayload>(Guid TenantId, IdempotencyKey IdempotencyKey, TPayload Items) : IIdempotentRequest;

    private sealed class FixedFingerprintGenerator(string fixedFp) : IIdempotencyFingerprintGenerator
    {
        public string GenerateFingerprint(string operation, string scope, string? tenantId, string? authenticatedSubject, ReadOnlySpan<byte> payload) =>
            fixedFp;
    }

    private sealed class TrackingContextAccessor : IIdempotencyContextAccessor
    {
        public IdempotencyContext? IdempotencyContext { get; set; }
        public IdempotencyContext? ObservedDuringHandler { get; set; }
    }

    private readonly struct DelegateNext<T>(Func<ValueTask<T>> callback) : INext<T>
    {
        public ValueTask<T> InvokeAsync() => callback();
    }

    private sealed class ScopeSpyStore : IIdempotencyStore
    {
        private readonly InMemoryIdempotencyStore _inner = new();
        public string? LastScope { get; private set; }
        public string? LastFingerprint { get; private set; }

        public Task<IdempotencyClaimResult> TryAcquireAsync(Guid tenantId, string scope, IdempotencyKey key, string fingerprint, TimeSpan leaseDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default)
        {
            LastScope = scope;
            LastFingerprint = fingerprint;
            return _inner.TryAcquireAsync(tenantId, scope, key, fingerprint, leaseDuration, retentionDuration, cancellationToken);
        }

        public Task<bool> MarkCompletedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, int statusCode, IReadOnlyDictionary<string, string[]> headers, ReadOnlyMemory<byte> responseBody, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            _inner.MarkCompletedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, statusCode, headers, responseBody, retentionDuration, cancellationToken);

        public Task<bool> MarkFailedAsync(Guid tenantId, string scope, IdempotencyKey key, Guid ownerToken, int concurrencyVersion, CancellationToken cancellationToken = default) =>
            _inner.MarkFailedAsync(tenantId, scope, key, ownerToken, concurrencyVersion, cancellationToken);

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default) =>
            _inner.CleanupExpiredRecordsAsync(utcNow, batchSize, cancellationToken);
    }
}
