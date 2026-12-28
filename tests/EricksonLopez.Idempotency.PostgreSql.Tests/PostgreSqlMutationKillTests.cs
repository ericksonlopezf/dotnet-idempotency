// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Xunit;

namespace EricksonLopez.Idempotency.PostgreSql.Tests;

public sealed class PostgreSqlMutationKillTests
{
    private const string DummyConnString = "Host=0.0.0.0;Port=1;Database=test;Username=postgres;Password=postgres;Timeout=1";

    [Fact]
    public void AddPostgreSqlIdempotencyStore_OptionsAndValidation_InheritsCoreTimeoutAndValidatesFailClosed()
    {
        var actNullServices = () => PostgreSqlServiceCollectionExtensions.AddPostgreSqlIdempotencyStore(null!);
        actNullServices.Should().Throw<ArgumentNullException>().WithParameterName("services");

        var services = new ServiceCollection();
        var ds = NpgsqlDataSource.Create(DummyConnString);
        services.AddSingleton(ds);
        services.AddOptions();
        services.Configure<IdempotencyOptions>(o => o.CommandTimeout = TimeSpan.FromSeconds(22));
        services.AddPostgreSqlIdempotencyStore();

        using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<PostgreSqlIdempotencyStore>();
        store.Should().NotBeNull();
        provider.GetRequiredService<IIdempotencyStore>().Should().BeSameAs(store);
        provider.GetRequiredService<ITransactionalIdempotencyStore>().Should().BeSameAs(store);
        provider.GetRequiredService<IPostgreSqlSessionContext>().Should().BeOfType<PostgreSqlSessionContext>();
        provider.GetRequiredService<IOptions<PostgreSqlStorageOptions>>().Value.CommandTimeout.Should().Be(TimeSpan.FromSeconds(22));

        // Pre-configured non-default pgOptions.CommandTimeout must NOT be overwritten by coreOptions when configure is null
        var servicesPrePg = new ServiceCollection();
        servicesPrePg.AddSingleton(ds);
        servicesPrePg.Configure<IdempotencyOptions>(o => o.CommandTimeout = TimeSpan.FromSeconds(22));
        servicesPrePg.Configure<PostgreSqlStorageOptions>(pg => pg.CommandTimeout = TimeSpan.FromSeconds(35));
        servicesPrePg.AddPostgreSqlIdempotencyStore();
        using var providerPrePg = servicesPrePg.BuildServiceProvider();
        providerPrePg.GetRequiredService<IOptions<PostgreSqlStorageOptions>>().Value.CommandTimeout.Should().Be(TimeSpan.FromSeconds(35));

        // Explicit configure callback that leaves CommandTimeout at default 10s must NOT inherit coreOptions
        var servicesCustomDefaultTimeout = new ServiceCollection();
        servicesCustomDefaultTimeout.AddSingleton(ds);
        servicesCustomDefaultTimeout.Configure<IdempotencyOptions>(o => o.CommandTimeout = TimeSpan.FromSeconds(22));
        servicesCustomDefaultTimeout.AddPostgreSqlIdempotencyStore(_ => { });
        using var providerCustomDefault = servicesCustomDefaultTimeout.BuildServiceProvider();
        providerCustomDefault.GetRequiredService<PostgreSqlIdempotencyStore>().Should().NotBeNull();
        providerCustomDefault.GetRequiredService<IOptions<PostgreSqlStorageOptions>>().Value.CommandTimeout.Should().Be(TimeSpan.FromSeconds(10));

        // Explicit configure: null WITHOUT coreOptions registered -> keeps default 10s without NullReferenceException
        var servicesNoCore = new ServiceCollection();
        servicesNoCore.AddSingleton(ds);
        servicesNoCore.AddPostgreSqlIdempotencyStore();
        using var providerNoCore = servicesNoCore.BuildServiceProvider();
        providerNoCore.GetRequiredService<PostgreSqlIdempotencyStore>().Should().NotBeNull();
        providerNoCore.GetRequiredService<IOptions<PostgreSqlStorageOptions>>().Value.CommandTimeout.Should().Be(TimeSpan.FromSeconds(10));

        // Explicit configure callback overrides core timeout inheritance
        var servicesCustom = new ServiceCollection();
        servicesCustom.AddSingleton(ds);
        servicesCustom.Configure<IdempotencyOptions>(o => o.CommandTimeout = TimeSpan.FromSeconds(22));
        servicesCustom.AddPostgreSqlIdempotencyStore(pg => pg.CommandTimeout = TimeSpan.FromSeconds(15));
        using var providerCustom = servicesCustom.BuildServiceProvider();
        providerCustom.GetRequiredService<IOptions<PostgreSqlStorageOptions>>().Value.CommandTimeout.Should().Be(TimeSpan.FromSeconds(15));

        // Existing TryAdd preservation
        var servicesTryAdd = new ServiceCollection();
        var sentinel = new PostgreSqlIdempotencyStore(ds);
        servicesTryAdd.AddSingleton(ds);
        servicesTryAdd.AddSingleton<IIdempotencyStore>(sentinel);
        servicesTryAdd.AddSingleton<ITransactionalIdempotencyStore>(sentinel);
        servicesTryAdd.AddPostgreSqlIdempotencyStore();
        using var providerTryAdd = servicesTryAdd.BuildServiceProvider();
        providerTryAdd.GetRequiredService<IIdempotencyStore>().Should().BeSameAs(sentinel);
        providerTryAdd.GetRequiredService<ITransactionalIdempotencyStore>().Should().BeSameAs(sentinel);

        // Validator exhaustive branches
        var validator = new PostgreSqlStorageOptionsValidator();
        validator.Validate(null, null!).Failed.Should().BeTrue();
        validator.Validate(null, null!).FailureMessage.Should().Contain("cannot be null");

        var badOptions = new PostgreSqlStorageOptions
        {
            SessionContextIsLocal = false,
            EnableSessionContextPropagation = true,
            SessionContextSettingName = " ",
            CompanyContextSettingName = " ",
            PlaneContextSettingName = " ",
            CommandTimeout = TimeSpan.Zero
        };
        var res = validator.Validate(null, badOptions);
        res.Failed.Should().BeTrue();
        res.Failures.Should().HaveCount(5);
        res.Failures.Should().Contain(f => f.Contains("CommandTimeout"));

        var disabledPropagationOk = new PostgreSqlStorageOptions
        {
            SessionContextIsLocal = true,
            EnableSessionContextPropagation = false,
            SessionContextSettingName = " ",
            CompanyContextSettingName = " ",
            PlaneContextSettingName = " ",
            CommandTimeout = TimeSpan.FromMilliseconds(1)
        };
        validator.Validate(null, disabledPropagationOk).Succeeded.Should().BeTrue();

        var actEnsureBadLocal = () => new PostgreSqlStorageOptions { SessionContextIsLocal = false }.EnsureValid();
        actEnsureBadLocal.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("Row Level Security");
        res.Failures.Should().Contain(f => f.Contains("Row Level Security"));
        res.Failures.Should().Contain(f => f.Contains("SessionContextSettingName cannot be null"));
        res.Failures.Should().Contain(f => f.Contains("CompanyContextSettingName cannot be null"));
        res.Failures.Should().Contain(f => f.Contains("PlaneContextSettingName cannot be null"));

        // PostgreSqlSessionVariables.HasAnyValue exhaustive truth table
        default(PostgreSqlSessionVariables).HasAnyValue.Should().BeFalse();
        new PostgreSqlSessionVariables(TenantId: " ").HasAnyValue.Should().BeFalse();
        new PostgreSqlSessionVariables(TenantId: "t1").HasAnyValue.Should().BeTrue();
        new PostgreSqlSessionVariables(CompanyId: "c1").HasAnyValue.Should().BeTrue();
        new PostgreSqlSessionVariables(Plane: "p1").HasAnyValue.Should().BeTrue();
        new PostgreSqlSessionVariables(AdditionalSettings: new Dictionary<string, string?> { [" "] = "v", ["k"] = " " }).HasAnyValue.Should().BeFalse();
        new PostgreSqlSessionVariables(AdditionalSettings: new Dictionary<string, string?> { [" "] = "v", ["app.k"] = "v" }).HasAnyValue.Should().BeTrue();
        var actEnsureBadTenant = () => new PostgreSqlStorageOptions { SessionContextSettingName = " " }.EnsureValid();
        actEnsureBadTenant.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("SessionContextSettingName");
        var actEnsureBadComp = () => new PostgreSqlStorageOptions { CompanyContextSettingName = " " }.EnsureValid();
        actEnsureBadComp.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("CompanyContextSettingName");
        var actEnsureBadPlane = () => new PostgreSqlStorageOptions { PlaneContextSettingName = " " }.EnsureValid();
        actEnsureBadPlane.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("PlaneContextSettingName");
    }

    [Fact]
    public async Task PostgreSqlSessionContext_AndDefaultInterfaceImplementation_EnforceGuardsAndSetConfigSql()
    {
        var recorder = new RecordingDbConnection();
        var tx = recorder.BeginTransaction();
        var sessionContext = new PostgreSqlSessionContext(new PostgreSqlStorageOptions
        {
            CommandTimeout = TimeSpan.FromSeconds(14),
            EnableSessionContextPropagation = true
        });

        await sessionContext.SetSessionVariablesAsync(
            recorder,
            tx,
            new PostgreSqlSessionVariables(
                TenantId: "t-1",
                CompanyId: "c-1",
                Plane: "control",
                AdditionalSettings: new Dictionary<string, string?> { ["app.extra"] = "v1", [" "] = "skip", ["app.empty"] = " " }));

        recorder.ExecutedCommands.Should().ContainSingle();
        var cmd = recorder.ExecutedCommands[0];
        cmd.CommandTimeout.Should().Be(14);
        cmd.CommandText.Should().Contain("set_config(@SettingName0, @SettingValue0, true)");
        cmd.CommandText.Should().Contain("set_config(@SettingName3, @SettingValue3, true)");
        cmd.Parameters["@SettingName0"].Should().Be("app.current_plane");
        cmd.Parameters["@SettingValue0"].Should().Be("control");
        cmd.Parameters["@SettingName1"].Should().Be("app.current_tenant_id");
        cmd.Parameters["@SettingValue1"].Should().Be("t-1");
        cmd.Parameters["@SettingName2"].Should().Be("app.current_company_id");
        cmd.Parameters["@SettingValue2"].Should().Be("c-1");
        cmd.Parameters["@SettingName3"].Should().Be("app.extra");
        cmd.Parameters["@SettingValue3"].Should().Be("v1");
        cmd.CommandText.Should().NotContain("@SettingName4");
        cmd.Parameters.Should().NotContainKey("@SettingName4");

        // AdditionalSettings with ONLY whitespace key or ONLY whitespace value must execute 0 SQL commands
        recorder.ExecutedCommands.Clear();
        await sessionContext.SetSessionVariablesAsync(recorder, tx, new PostgreSqlSessionVariables(AdditionalSettings: new Dictionary<string, string?> { ["app.onlyempty"] = " " }));
        recorder.ExecutedCommands.Should().BeEmpty();
        await sessionContext.SetSessionVariablesAsync(recorder, tx, new PostgreSqlSessionVariables(AdditionalSettings: new Dictionary<string, string?> { [" "] = "onlyval" }));
        recorder.ExecutedCommands.Should().BeEmpty();

        // No variables on closed connection -> must return early BEFORE opening connection (kills L93)
        var closedSkipConn = new RecordingDbConnection { SimulatedState = ConnectionState.Closed };
        await sessionContext.SetSessionVariablesAsync(closedSkipConn, tx, default);
        closedSkipConn.OpenAsyncCallCount.Should().Be(0);

        // Closed connection with non-empty variables gets opened automatically inside SetSessionVariablesAsync
        var closedConn = new RecordingDbConnection { SimulatedState = ConnectionState.Closed };
        await sessionContext.SetSessionVariablesAsync(closedConn, tx, new PostgreSqlSessionVariables(TenantId: "t-closed"));
        closedConn.OpenAsyncCallCount.Should().Be(1);
        closedConn.ExecutedCommands.Should().ContainSingle();

        // Mutating PostgreSqlStorageOptions after PostgreSqlSessionContext creation must fail closed in SetSessionVariablesAsync (kills L89)
        var mutCtxOpts = new PostgreSqlStorageOptions();
        var mutCtx = new PostgreSqlSessionContext(mutCtxOpts);
        mutCtxOpts.SessionContextIsLocal = false;
        var actMutCtx = () => mutCtx.SetSessionVariablesAsync(recorder, tx, new PostgreSqlSessionVariables(TenantId: "t1")).AsTask();
        (await actMutCtx.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Row Level Security");

        // Null guards & SetSessionContextAsync guards
        var actNullConn = () => sessionContext.SetSessionContextAsync(null!, "t1").AsTask();
        await actNullConn.Should().ThrowAsync<ArgumentNullException>();

        await using var dummyNpgConn = new NpgsqlConnection(DummyConnString);
        var actNotLocal = () => sessionContext.SetSessionContextAsync(dummyNpgConn, "t1", isLocal: false).AsTask();
        (await actNotLocal.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("cross-tenant RLS context contamination");

        await sessionContext.SetSessionContextAsync(dummyNpgConn, "   ", isLocal: true).AsTask();

        var actNullTxNpg = () => sessionContext.SetSessionContextAsync(dummyNpgConn, "t1", isLocal: true, transaction: null).AsTask();
        (await actNullTxNpg.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("reset deterministically");

        var actNullVarConn = () => sessionContext.SetSessionVariablesAsync(null!, tx, new PostgreSqlSessionVariables(TenantId: "t1")).AsTask();
        await actNullVarConn.Should().ThrowAsync<ArgumentNullException>();

        var actNullVarTx = () => sessionContext.SetSessionVariablesAsync(recorder, null!, new PostgreSqlSessionVariables(TenantId: "t1")).AsTask();
        await actNullVarTx.Should().ThrowAsync<ArgumentNullException>();

        // Default interface implementation on IPostgreSqlSessionContext: when HasAnyValue == false returns synchronously even if it were Npgsql, and when true skips non-Npgsql
        var spyIface = new SpySessionContext();
        IPostgreSqlSessionContext ifaceMock = spyIface;
        var actIfaceNullConn = () => ifaceMock.SetSessionVariablesAsync(null!, tx, new PostgreSqlSessionVariables(TenantId: "t")).AsTask();
        await actIfaceNullConn.Should().ThrowAsync<ArgumentNullException>();
        var actIfaceNullTx = () => ifaceMock.SetSessionVariablesAsync(recorder, null!, new PostgreSqlSessionVariables(TenantId: "t")).AsTask();
        await actIfaceNullTx.Should().ThrowAsync<ArgumentNullException>();
        await ifaceMock.SetSessionVariablesAsync(recorder, tx, default);
        await ifaceMock.SetSessionVariablesAsync(recorder, tx, new PostgreSqlSessionVariables(TenantId: "t"));
        spyIface.SetSessionContextCalls.Should().Be(0);
    }

    private sealed class SpySessionContext : IPostgreSqlSessionContext
    {
        public int SetSessionContextCalls { get; private set; }
        public ValueTask SetSessionContextAsync(NpgsqlConnection connection, string tenantId, bool? isLocal = null, NpgsqlTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            SetSessionContextCalls++;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task PostgreSqlIdempotencyStore_SessionResolverGuardsAndCommandValidation_EnforceAllInvariants()
    {
        var actNullFactory = () => PostgreSqlIdempotencyStore.CreateForTesting(null!);
        actNullFactory.Should().Throw<ArgumentNullException>();

        var actBadCtorOptions = () => PostgreSqlIdempotencyStore.CreateForTesting(
            _ => ValueTask.FromResult<DbConnection>(new RecordingDbConnection()),
            new PostgreSqlStorageOptions { SessionContextIsLocal = false });
        actBadCtorOptions.Should().Throw<InvalidOperationException>();

        var recorder = new RecordingDbConnection();
        // Custom IPostgreSqlSessionContext + both Provider & SessionVariablesResolver (Provider wins!)
        var customCtxSpy = Substitute.For<IPostgreSqlSessionContext>();
        var resolverOptions = new PostgreSqlStorageOptions
        {
            CommandTimeout = TimeSpan.FromSeconds(18),
            SessionVariablesResolver = _ => new PostgreSqlSessionVariables(CompanyId: "comp-delegate")
        };
        var providerMock = Substitute.For<IPostgreSqlSessionVariablesProvider>();
        var tid = Guid.NewGuid();
        providerMock.ResolveSessionVariables(tid).Returns(new PostgreSqlSessionVariables(CompanyId: "comp-provider"));
        var storeWithCustomCtx = PostgreSqlIdempotencyStore.CreateForTesting(
            _ => ValueTask.FromResult<DbConnection>(recorder),
            resolverOptions,
            sessionContext: customCtxSpy,
            sessionVariablesProvider: providerMock);
        await storeWithCustomCtx.MarkFailedAsync(tid, "orders", new IdempotencyKey("k-ctx"), Guid.NewGuid(), 1);
        await customCtxSpy.Received(1).SetSessionVariablesAsync(
            Arg.Any<DbConnection>(),
            Arg.Any<DbTransaction>(),
            Arg.Is<PostgreSqlSessionVariables>(v => v.TenantId == tid.ToString("D") && v.CompanyId == "comp-provider"),
            Arg.Any<CancellationToken>());

        // Non-whitespace custom TenantId != tid must NOT be overwritten by tid (kills resolved.TenantId != "")
        recorder.ExecutedCommands.Clear();
        var customTenantStore = PostgreSqlIdempotencyStore.CreateForTesting(
            _ => ValueTask.FromResult<DbConnection>(recorder),
            new PostgreSqlStorageOptions { SessionVariablesResolver = _ => new PostgreSqlSessionVariables(TenantId: "custom-tenant-99") });
        await customTenantStore.MarkFailedAsync(tid, "orders", new IdempotencyKey("k-custom-tid"), Guid.NewGuid(), 1);
        recorder.ExecutedCommands[0].Parameters["@SettingValue0"].Should().Be("custom-tenant-99");

        // Whitespace TenantId from resolver with non-empty guid -> must auto-fill TenantId (kills resolved.TenantId != "")
        recorder.ExecutedCommands.Clear();
        var wsTenantStore = PostgreSqlIdempotencyStore.CreateForTesting(
            _ => ValueTask.FromResult<DbConnection>(recorder),
            new PostgreSqlStorageOptions { SessionVariablesResolver = _ => new PostgreSqlSessionVariables(TenantId: "   ", CompanyId: "c-ws") });
        await wsTenantStore.MarkFailedAsync(tid, "orders", new IdempotencyKey("k-ws"), Guid.NewGuid(), 1);
        recorder.ExecutedCommands[0].Parameters["@SettingValue0"].Should().Be(tid.ToString("D"));

        // Empty tenantId + empty CleanupSessionVariables -> must NOT set TenantId to Guid.Empty string (kills L259/L261)
        recorder.ExecutedCommands.Clear();
        var emptyTenantStore = PostgreSqlIdempotencyStore.CreateForTesting(
            _ => ValueTask.FromResult<DbConnection>(recorder),
            new PostgreSqlStorageOptions { SessionVariablesResolver = _ => default });
        await emptyTenantStore.CleanupExpiredRecordsAsync(DateTimeOffset.UtcNow, 10);
        recorder.ExecutedCommands.Should().ContainSingle("No set_config should run for Guid.Empty with empty session variables");

        // Mutating options to invalid after construction must fail closed inside ExecuteInAutonomousTransactionAsync (L219)
        var mutatingOpts = new PostgreSqlStorageOptions();
        var mutatingStore = PostgreSqlIdempotencyStore.CreateForTesting(_ => ValueTask.FromResult<DbConnection>(recorder), mutatingOpts);
        mutatingOpts.SessionContextIsLocal = false;
        var actMutated = () => mutatingStore.CleanupExpiredRecordsAsync(DateTimeOffset.UtcNow, 5);
        await actMutated.Should().ThrowAsync<InvalidOperationException>();

        // SessionVariablesResolver returning CompanyId only -> tenantId automatically filled
        recorder.ExecutedCommands.Clear();
        var storeFromResolver = PostgreSqlIdempotencyStore.CreateForTesting(
            _ => ValueTask.FromResult<DbConnection>(recorder),
            resolverOptions);

        await storeFromResolver.MarkFailedAsync(tid, "orders", new IdempotencyKey("k-res"), Guid.NewGuid(), 1);
        recorder.ExecutedCommands.Should().HaveCount(2);
        recorder.ExecutedCommands[0].Parameters["@SettingValue0"].Should().Be(tid.ToString());
        recorder.ExecutedCommands[0].Parameters["@SettingValue1"].Should().Be("comp-delegate");
        recorder.ExecutedCommands[1].CommandTimeout.Should().Be(18);

        // Non-empty tenantId must NOT trigger CleanupSessionVariables even if CleanupSessionVariables is populated
        recorder.ExecutedCommands.Clear();
        var cleanupGuardStore = PostgreSqlIdempotencyStore.CreateForTesting(
            _ => ValueTask.FromResult<DbConnection>(recorder),
            new PostgreSqlStorageOptions { CleanupSessionVariables = new PostgreSqlSessionVariables(Plane: "admin-only") });
        await cleanupGuardStore.MarkFailedAsync(tid, "orders", new IdempotencyKey("k-no-admin"), Guid.NewGuid(), 1);
        recorder.ExecutedCommands[0].Parameters["@SettingValue0"].Should().Be(tid.ToString());

        // CreateCommand guards (null conn, non-DbTransaction, foreign tx, closed conn)
        var actNullConn = () => cleanupGuardStore.MarkFailedAsync(tid, "orders", new IdempotencyKey("k"), Guid.NewGuid(), 1, null!, null);
        await actNullConn.Should().ThrowAsync<ArgumentNullException>();

        var closedConn = new RecordingDbConnection { SimulatedState = ConnectionState.Closed };
        var actClosedConn = () => cleanupGuardStore.MarkFailedAsync(tid, "orders", new IdempotencyKey("k"), Guid.NewGuid(), 1, closedConn, null);
        (await actClosedConn.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Open");

        var nonDbTx = Substitute.For<IDbTransaction>();
        var actNonDbTx = () => cleanupGuardStore.MarkFailedAsync(tid, "orders", new IdempotencyKey("k"), Guid.NewGuid(), 1, recorder, nonDbTx);
        (await actNonDbTx.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("DbTransaction");

        await using var foreignConn = new RecordingDbConnection();
        await using var foreignTx = foreignConn.BeginTransaction();
        var actForeignTx = () => cleanupGuardStore.MarkFailedAsync(tid, "orders", new IdempotencyKey("k"), Guid.NewGuid(), 1, recorder, foreignTx);
        (await actForeignTx.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("belong");

        // TimeSpan? ctor with explicit 16s timeout -> propagated to transactional MarkCompleted AND MarkFailed (kills L588)
        var ds = NpgsqlDataSource.Create(DummyConnString);
        var tsStore = new PostgreSqlIdempotencyStore(ds, TimeSpan.FromSeconds(16));
        recorder.ExecutedCommands.Clear();
        await tsStore.MarkCompletedAsync(tid, "orders", new IdempotencyKey("k-ts"), Guid.NewGuid(), 1, 200, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty, TimeSpan.FromSeconds(12), recorder, null);
        recorder.ExecutedCommands[0].CommandTimeout.Should().Be(16);
        recorder.ExecutedCommands[0].Parameters["@RetentionDurationSeconds"].Should().Be(12L);

        recorder.ExecutedCommands.Clear();
        await tsStore.MarkFailedAsync(tid, "orders", new IdempotencyKey("k-ts-fail"), Guid.NewGuid(), 7, recorder, null);
        recorder.ExecutedCommands[0].CommandTimeout.Should().Be(16);

        recorder.ExecutedCommands.Clear();
        var acqClaim = await tsStore.TryAcquireAsync(tid, "orders", new IdempotencyKey("k-ts-acq"), "fp-1", TimeSpan.FromMinutes(1), TimeSpan.FromDays(1), recorder, null);
        acqClaim.Status.Should().Be(ClaimResultStatus.AcquiredNew);
        recorder.ExecutedCommands[0].CommandTimeout.Should().Be(16);

        var defaultTsStore = new PostgreSqlIdempotencyStore(ds, (TimeSpan?)null);
        recorder.ExecutedCommands.Clear();
        await defaultTsStore.MarkCompletedAsync(tid, "orders", new IdempotencyKey("k-def"), Guid.NewGuid(), 1, 200, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty, TimeSpan.FromSeconds(10), recorder, null);
        recorder.ExecutedCommands[0].CommandTimeout.Should().Be(10);
    }

    [Fact]
    public async Task PostgreSqlIdempotencyStore_AutonomousTestingFactoryAndTransactionalParameters_WorkEndToEnd()
    {
        var recorder = new RecordingDbConnection();
        var options = new PostgreSqlStorageOptions
        {
            CommandTimeout = TimeSpan.FromSeconds(25),
            EnableSessionContextPropagation = true,
            CleanupSessionVariables = new PostgreSqlSessionVariables(Plane: "cleanup-plane")
        };
        var varsProvider = Substitute.For<IPostgreSqlSessionVariablesProvider>();
        var tenantId = Guid.NewGuid();
        varsProvider.ResolveSessionVariables(tenantId).Returns(new PostgreSqlSessionVariables(TenantId: tenantId.ToString(), CompanyId: "comp-9"));

        var store = PostgreSqlIdempotencyStore.CreateForTesting(
            _ => ValueTask.FromResult<DbConnection>(recorder),
            options,
            sessionContext: null,
            sessionVariablesProvider: varsProvider);

        var ownerToken = Guid.NewGuid();
        var key = new IdempotencyKey("pg-kill-key");

        var completed = await store.MarkCompletedAsync(
            tenantId, "orders", key, ownerToken, 2, 201,
            new Dictionary<string, string[]> { ["X-Pg"] = ["1"] },
            new byte[] { 9, 8 }, TimeSpan.FromMilliseconds(250));
        completed.Should().BeTrue();
        recorder.ExecutedCommands.Should().HaveCount(2); // set_config + MarkCompleted
        var completeCmd = recorder.ExecutedCommands[1];
        completeCmd.CommandTimeout.Should().Be(25);
        completeCmd.Parameters["@TenantId"].Should().Be(tenantId);
        completeCmd.Parameters["@Scope"].Should().Be("orders");
        completeCmd.Parameters["@Key"].Should().Be("pg-kill-key");
        completeCmd.Parameters["@OwnerToken"].Should().Be(ownerToken);
        completeCmd.Parameters["@ConcurrencyVersion"].Should().Be(2);
        completeCmd.Parameters["@StatusCode"].Should().Be(201);
        completeCmd.Parameters["@Headers"].Should().Be("{\"X-Pg\":[\"1\"]}");
        ((byte[])completeCmd.Parameters["@ResponseBody"]!).Should().Equal(9, 8);
        completeCmd.Parameters["@RetentionDurationSeconds"].Should().Be(1L);

        recorder.ExecutedCommands.Clear();
        var okEmpty = await store.MarkCompletedAsync(
            tenantId, "orders", key, ownerToken, 3, 204, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty,
            TimeSpan.FromSeconds(30), recorder, null);
        okEmpty.Should().BeTrue();
        recorder.ExecutedCommands[0].Parameters["@ResponseBody"].Should().Be(DBNull.Value);

        recorder.ExecutedCommands.Clear();
        var failed = await store.MarkFailedAsync(tenantId, "orders", key, ownerToken, 4);
        failed.Should().BeTrue();
        recorder.ExecutedCommands.Should().HaveCount(2);
        var failCmd = recorder.ExecutedCommands[1];
        failCmd.CommandTimeout.Should().Be(25);
        failCmd.Parameters["@TenantId"].Should().Be(tenantId);
        failCmd.Parameters["@Scope"].Should().Be("orders");
        failCmd.Parameters["@Key"].Should().Be("pg-kill-key");
        failCmd.Parameters["@OwnerToken"].Should().Be(ownerToken);
        failCmd.Parameters["@ConcurrencyVersion"].Should().Be(4);

        recorder.ExecutedCommands.Clear();
        var purged = await store.CleanupExpiredRecordsAsync(DateTimeOffset.UtcNow, 42);
        purged.Should().Be(1);
        recorder.ExecutedCommands.Should().HaveCount(2); // cleanup-plane set_config + CleanupBatch
        recorder.ExecutedCommands[0].Parameters["@SettingValue0"].Should().Be("cleanup-plane");
        recorder.ExecutedCommands[1].Parameters["@BatchSize"].Should().Be(42);
    }

    [Fact]
    public async Task PostgreSqlIdempotencyStore_DeadlockExceptions_WrapAsIdempotencyTransientException()
    {
        var throwing = new ThrowingDbConnection(new FakePgDeadlockException("40P01: deadlock detected"));
        var store = PostgreSqlIdempotencyStore.CreateForTesting(_ => ValueTask.FromResult<DbConnection>(throwing));

        var actCompleted = () => store.MarkCompletedAsync(
            Guid.NewGuid(), "orders", new IdempotencyKey("k1"), Guid.NewGuid(), 1,
            200, new Dictionary<string, string[]>(), ReadOnlyMemory<byte>.Empty, TimeSpan.FromMinutes(1), throwing, null);
        (await actCompleted.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().NotBeNullOrWhiteSpace();

        var actFailed = () => store.MarkFailedAsync(Guid.NewGuid(), "orders", new IdempotencyKey("k1"), Guid.NewGuid(), 1, throwing, null);
        (await actFailed.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().NotBeNullOrWhiteSpace();

        var actCleanup = () => PostgreSqlIdempotencyStore.CleanupExpiredRecordsCoreAsync(throwing, null, DateTimeOffset.UtcNow, 10);
        (await actCleanup.Should().ThrowAsync<IdempotencyTransientException>()).Which.Message.Should().NotBeNullOrWhiteSpace();

        PostgreSqlIdempotencyStore.IsDeadlock(new FakePgDeadlockException("40001 serialization failure")).Should().BeTrue();
        PostgreSqlIdempotencyStore.IsDeadlock(new FakePgDeadlockException("deadlock encountered")).Should().BeTrue();
        PostgreSqlIdempotencyStore.IsDeadlock(new FakePgDeadlockException("syntax error")).Should().BeFalse();
        PostgreSqlIdempotencyStore.IsDeadlock(new PostgresException("transient msg", "ERROR", "ERROR", "40P01")).Should().BeTrue();
        PostgreSqlIdempotencyStore.IsDeadlock(new PostgresException("transient msg", "ERROR", "ERROR", "40001")).Should().BeTrue();
        PostgreSqlIdempotencyStore.IsDeadlock(new PostgresException("unique violation", "ERROR", "ERROR", "23505")).Should().BeFalse();
    }

    [Fact]
    public async Task TransactionScopeHelper_InsideAmbientTransaction_SuppressesEnrollmentAcrossAllOverloads()
    {
        using var scope = new TransactionScope(TransactionScopeOption.Required, TransactionScopeAsyncFlowOption.Enabled);
        Transaction.Current.Should().NotBeNull();

        await using var conn1 = new RecordingDbConnection();
        await TransactionScopeHelper.OpenAutonomousConnectionAsync(conn1);
        conn1.ObservedTransactionCurrentInsideOpen.Should().BeNull();

        await using var conn2 = await TransactionScopeHelper.OpenAutonomousConnectionAsync(
            new Func<CancellationToken, Task<RecordingDbConnection>>(ct =>
            {
                Transaction.Current.Should().BeNull();
                return Task.FromResult(new RecordingDbConnection());
            }));

        await using var conn3 = await TransactionScopeHelper.OpenAutonomousConnectionAsync(
            new Func<CancellationToken, ValueTask<RecordingDbConnection>>(ct =>
            {
                Transaction.Current.Should().BeNull();
                return ValueTask.FromResult(new RecordingDbConnection());
            }));

        scope.Complete();
    }

    public abstract class TestDefaultInterfaceSessionContext : IPostgreSqlSessionContext
    {
        public ValueTask SetSessionContextAsync(NpgsqlConnection connection, string tenantId, bool? isLocal = null, NpgsqlTransaction? transaction = null, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }

    private sealed class FakePgDeadlockException(string message) : DbException(message);

    private sealed record CapturedCommand(string CommandText, int CommandTimeout, Dictionary<string, object?> Parameters);

    private sealed class RecordingDbConnection : DbConnection
    {
        public Transaction? ObservedTransactionCurrentInsideOpen { get; private set; } = new CommittableTransaction();
        public List<CapturedCommand> ExecutedCommands { get; } = [];
        public ConnectionState SimulatedState { get; set; } = ConnectionState.Open;
        public int OpenAsyncCallCount { get; private set; }

        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "test";
        public override string DataSource => "localhost";
        public override string ServerVersion => "17.0";
        public override ConnectionState State => SimulatedState;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { SimulatedState = ConnectionState.Open; ObservedTransactionCurrentInsideOpen = Transaction.Current; }
        public override Task OpenAsync(CancellationToken cancellationToken)
        {
            OpenAsyncCallCount++;
            SimulatedState = ConnectionState.Open;
            ObservedTransactionCurrentInsideOpen = Transaction.Current;
            return Task.CompletedTask;
        }
        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => new FakeDbTransaction(this, isolationLevel);
        protected override DbCommand CreateDbCommand() => new RecordingDbCommand(this, null);
    }

    private sealed class FakeDbTransaction(DbConnection conn, System.Data.IsolationLevel iso) : DbTransaction
    {
        public override System.Data.IsolationLevel IsolationLevel => iso;
        protected override DbConnection DbConnection => conn;
        public override void Commit() { }
        public override Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override void Rollback() { }
        public override Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ThrowingDbConnection(DbException exceptionToThrow) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "test";
        public override string DataSource => "localhost";
        public override string ServerVersion => "17.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => new FakeDbTransaction(this, isolationLevel);
        protected override DbCommand CreateDbCommand() => new RecordingDbCommand(null, exceptionToThrow);
    }

    private sealed class RecordingDbCommand(RecordingDbConnection? recorder, DbException? exceptionToThrow) : DbCommand
    {
        private readonly SimpleParameterCollection _params = new();
        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => _params;
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery()
        {
            if (exceptionToThrow is not null) throw exceptionToThrow;
            Capture();
            return 1;
        }
        public override object? ExecuteScalar()
        {
            if (exceptionToThrow is not null) throw exceptionToThrow;
            Capture();
            return 1;
        }
        private void Capture()
        {
            if (recorder is null) return;
            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (SimpleDbParameter p in _params)
            {
                dict[p.ParameterName] = p.Value;
            }
            recorder.ExecutedCommands.Add(new CapturedCommand(CommandText, CommandTimeout, dict));
        }
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new SimpleDbParameter();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();
    }

    private sealed class SimpleParameterCollection : DbParameterCollection
    {
        private readonly List<object> _items = [];
        public override int Count => _items.Count;
        public override object SyncRoot => _items;
        public override int Add(object value) { _items.Add(value); return _items.Count - 1; }
        public override void AddRange(Array values) { foreach (var v in values) { _items.Add(v); } }
        public override void Clear() => _items.Clear();
        public override bool Contains(object value) => _items.Contains(value);
        public override bool Contains(string value) => false;
        public override void CopyTo(Array array, int index) => throw new NotSupportedException();
        public override System.Collections.IEnumerator GetEnumerator() => _items.GetEnumerator();
        protected override DbParameter GetParameter(int index) => (DbParameter)_items[index];
        protected override DbParameter GetParameter(string parameterName) => throw new NotSupportedException();
        public override int IndexOf(object value) => _items.IndexOf(value);
        public override int IndexOf(string parameterName) => -1;
        public override void Insert(int index, object value) => _items.Insert(index, value);
        public override void Remove(object value) => _items.Remove(value);
        public override void RemoveAt(int index) => _items.RemoveAt(index);
        public override void RemoveAt(string parameterName) { }
        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;
        protected override void SetParameter(string parameterName, DbParameter value) { }
    }

    private sealed class SimpleDbParameter : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }
        [AllowNull]
        public override string ParameterName { get; set; } = string.Empty;
        public override int Size { get; set; }
        [AllowNull]
        public override string SourceColumn { get; set; } = string.Empty;
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }
        public override void ResetDbType() { }
    }
}
