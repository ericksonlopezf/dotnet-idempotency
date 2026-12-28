// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace EricksonLopez.Idempotency.PostgreSql.Tests;

public sealed class PostgreSqlRlsPoolHygieneAdversarialTests
{
    [Fact]
    public void EnsureValid_WhenSessionContextIsLocalIsFalse_ThrowsInvalidOperationException()
    {
        var options = new PostgreSqlStorageOptions { SessionContextIsLocal = false };

        var act = () => options.EnsureValid();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*SessionContextIsLocal = false*strictly prohibited*");
    }

    [Fact]
    public void Validator_WhenSessionContextIsLocalIsFalse_ReturnsFailure()
    {
        var validator = new PostgreSqlStorageOptionsValidator();
        var options = new PostgreSqlStorageOptions { SessionContextIsLocal = false };

        var result = validator.Validate(Options.DefaultName, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("SessionContextIsLocal = false");
    }

    [Fact]
    public void PostgreSqlSessionContext_Constructor_WhenSessionContextIsLocalIsFalse_FailsClosed()
    {
        var options = new PostgreSqlStorageOptions { SessionContextIsLocal = false };

        var act = () => new PostgreSqlSessionContext(options);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*SessionContextIsLocal = false*");
    }

    [Fact]
    public void PostgreSqlIdempotencyStore_Constructor_WhenSessionContextIsLocalIsFalse_FailsClosed()
    {
        var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=test;Username=postgres;Password=postgres");
        var options = new PostgreSqlStorageOptions { SessionContextIsLocal = false };

        var act = () => new PostgreSqlIdempotencyStore(dataSource, options);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*SessionContextIsLocal = false*");
    }

    [Fact]
    public async Task SetSessionContextAsync_WhenIsLocalExplicitlyFalse_FailsClosed()
    {
        var context = new PostgreSqlSessionContext();
        var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=test;Username=postgres;Password=postgres");
        await using var connection = dataSource.CreateConnection();

        var act = () => context.SetSessionContextAsync(connection, Guid.NewGuid().ToString("D"), isLocal: false, transaction: null).AsTask();

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*is_local = false*strictly prohibited*");
    }

    [Fact]
    public async Task SetSessionContextAsync_WithoutActiveTransaction_FailsClosed()
    {
        var context = new PostgreSqlSessionContext();
        var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=test;Username=postgres;Password=postgres");
        await using var connection = dataSource.CreateConnection();

        var act = () => context.SetSessionContextAsync(connection, Guid.NewGuid().ToString("D"), isLocal: true, transaction: null).AsTask();

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*non-null NpgsqlTransaction*");
    }

    [Fact]
    public async Task AutonomousOperations_WrapSetConfigTrueAndIdempotencySqlInsideExplicitTransaction_AndPropagatePlaneTenantCompany()
    {
        var tenantId = Guid.NewGuid();
        var companyId = Guid.NewGuid();
        var connections = new List<TestDbConnection>();

        var options = new PostgreSqlStorageOptions
        {
            EnableSessionContextPropagation = true,
            SessionContextIsLocal = true,
            SessionVariablesResolver = tid => new PostgreSqlSessionVariables(
                TenantId: tid.ToString("D"),
                CompanyId: companyId.ToString("D"),
                Plane: "TENANT",
                AdditionalSettings: new Dictionary<string, string?>
                {
                    ["app.current_user_id"] = "00000000-0000-0000-0000-000000000099"
                })
        };

        var store = PostgreSqlIdempotencyStore.CreateForTesting(
            _ =>
            {
                var conn = new TestDbConnection(onExecuteNonQuery: _ => 1);
                connections.Add(conn);
                return ValueTask.FromResult<DbConnection>(conn);
            },
            options);

        var key = new IdempotencyKey("idem-pool-hygiene-001");

        // 1. Autonomous TryAcquireAsync
        var claim = await store.TryAcquireAsync(
            tenantId,
            "POST:/api/v1/sales",
            key,
            "fp-hash-1",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(24));

        claim.IsAcquired.Should().BeTrue();
        connections.Should().HaveCount(1);

        var acquireConn = connections[0];
        acquireConn.BegunTransactions.Should().ContainSingle();
        var acquireTx = acquireConn.BegunTransactions[0];
        acquireTx.IsCommitted.Should().BeTrue();
        acquireTx.IsDisposed.Should().BeTrue();

        acquireConn.ExecutedCommands.Should().HaveCount(2);

        var setConfigCmd = acquireConn.ExecutedCommands[0];
        setConfigCmd.AssignedTransaction.Should().BeSameAs(acquireTx);
        setConfigCmd.CommandText.Should().Be(
            "SELECT set_config(@SettingName0, @SettingValue0, true), " +
            "set_config(@SettingName1, @SettingValue1, true), " +
            "set_config(@SettingName2, @SettingValue2, true), " +
            "set_config(@SettingName3, @SettingValue3, true);");
        setConfigCmd.CommandText.Should().NotContain("false");

        var paramMap = setConfigCmd.Parameters.Cast<DbParameter>()
            .ToDictionary(p => p.ParameterName, p => (string)p.Value!);

        paramMap["@SettingName0"].Should().Be("app.current_plane");
        paramMap["@SettingValue0"].Should().Be("TENANT");
        paramMap["@SettingName1"].Should().Be("app.current_tenant_id");
        paramMap["@SettingValue1"].Should().Be(tenantId.ToString("D"));
        paramMap["@SettingName2"].Should().Be("app.current_company_id");
        paramMap["@SettingValue2"].Should().Be(companyId.ToString("D"));
        paramMap["@SettingName3"].Should().Be("app.current_user_id");
        paramMap["@SettingValue3"].Should().Be("00000000-0000-0000-0000-000000000099");

        var insertCmd = acquireConn.ExecutedCommands[1];
        insertCmd.AssignedTransaction.Should().BeSameAs(acquireTx);
        insertCmd.CommandText.Should().Contain("INSERT INTO idempotency_records");

        // 2. Autonomous MarkCompletedAsync
        var completed = await store.MarkCompletedAsync(
            tenantId,
            "POST:/api/v1/sales",
            key,
            claim.OwnerToken!.Value,
            claim.ConcurrencyVersion!.Value,
            201,
            new Dictionary<string, string[]>(),
            ReadOnlyMemory<byte>.Empty,
            TimeSpan.FromHours(24));

        completed.Should().BeTrue();
        connections.Should().HaveCount(2);
        var completeConn = connections[1];
        completeConn.BegunTransactions.Should().ContainSingle();
        completeConn.BegunTransactions[0].IsCommitted.Should().BeTrue();
        completeConn.ExecutedCommands[0].CommandText.Should().Contain("set_config(@SettingName0, @SettingValue0, true)");
        completeConn.ExecutedCommands[0].CommandText.Should().NotContain("false");
        completeConn.ExecutedCommands[1].AssignedTransaction.Should().BeSameAs(completeConn.BegunTransactions[0]);

        // 3. Autonomous MarkFailedAsync
        var failed = await store.MarkFailedAsync(
            tenantId,
            "POST:/api/v1/sales",
            key,
            claim.OwnerToken!.Value,
            claim.ConcurrencyVersion!.Value);

        failed.Should().BeTrue();
        connections.Should().HaveCount(3);
        var failConn = connections[2];
        failConn.BegunTransactions.Should().ContainSingle();
        failConn.BegunTransactions[0].IsCommitted.Should().BeTrue();
        failConn.ExecutedCommands[0].CommandText.Should().Contain("set_config(@SettingName0, @SettingValue0, true)");
        failConn.ExecutedCommands[0].CommandText.Should().NotContain("false");
        failConn.ExecutedCommands[1].AssignedTransaction.Should().BeSameAs(failConn.BegunTransactions[0]);
    }

    [Fact]
    public async Task AutonomousOperation_WhenSqlThrows_DisposesTransactionWithoutCommitting()
    {
        TestDbConnection? capturedConnection = null;
        var store = PostgreSqlIdempotencyStore.CreateForTesting(
            _ =>
            {
                capturedConnection = new TestDbConnection(onExecuteNonQuery: cmd =>
                {
                    if (cmd.CommandText.Contains("UPDATE idempotency_records", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("Simulated storage write failure.");
                    }

                    return 1;
                });
                return ValueTask.FromResult<DbConnection>(capturedConnection);
            },
            new PostgreSqlStorageOptions());

        var act = () => store.MarkFailedAsync(
            Guid.NewGuid(),
            "POST:/api/v1/orders",
            new IdempotencyKey("idem-fail-tx"),
            Guid.NewGuid(),
            1);

        await act.Should().ThrowAsync<InvalidOperationException>();
        capturedConnection.Should().NotBeNull();
        capturedConnection!.BegunTransactions.Should().ContainSingle();
        capturedConnection.BegunTransactions[0].IsCommitted.Should().BeFalse();
        capturedConnection.BegunTransactions[0].IsDisposed.Should().BeTrue();
    }

    [Fact]
    public void DependencyInjection_OptionsValidation_RejectsSessionScopedConfigurationOnResolve()
    {
        var services = new ServiceCollection();
        services.AddSingleton(NpgsqlDataSource.Create("Host=localhost;Database=test;Username=postgres;Password=postgres"));
        services.AddPostgreSqlIdempotencyStore(opts => opts.SessionContextIsLocal = false);

        using var provider = services.BuildServiceProvider();

        var act = () => _ = provider.GetRequiredService<IOptions<PostgreSqlStorageOptions>>().Value;

        act.Should().Throw<OptionsValidationException>()
            .WithMessage("*SessionContextIsLocal = false*");
    }
}
