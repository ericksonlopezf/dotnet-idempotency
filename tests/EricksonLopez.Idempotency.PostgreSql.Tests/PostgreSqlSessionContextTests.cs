// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace EricksonLopez.Idempotency.PostgreSql.Tests;

public sealed class PostgreSqlSessionContextTests
{
    [Fact]
    public void PostgreSqlStorageOptions_DefaultValues_Should_EnforceTransactionLocalHygiene()
    {
        var options = new PostgreSqlStorageOptions();

        options.EnableSessionContextPropagation.Should().BeTrue();
        options.SessionContextSettingName.Should().Be("app.current_tenant_id");
        options.CompanyContextSettingName.Should().Be("app.current_company_id");
        options.PlaneContextSettingName.Should().Be("app.current_plane");
        options.SessionContextIsLocal.Should().BeTrue();
        options.CommandTimeout.Should().Be(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void AddPostgreSqlIdempotencyStore_With_Options_Should_Register_Context_And_Store()
    {
        var services = new ServiceCollection();
        var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=test;Username=postgres;Password=postgres");
        services.AddSingleton(dataSource);

        services.AddPostgreSqlIdempotencyStore(opts =>
        {
            opts.SessionContextSettingName = "app.custom_tenant_id";
            opts.CompanyContextSettingName = "app.custom_company_id";
            opts.PlaneContextSettingName = "app.custom_plane";
            opts.SessionContextIsLocal = true;
        });

        var provider = services.BuildServiceProvider();

        var sessionContext = provider.GetService<IPostgreSqlSessionContext>();
        sessionContext.Should().NotBeNull();
        sessionContext.Should().BeOfType<PostgreSqlSessionContext>();

        var optionsAccessor = provider.GetService<IOptions<PostgreSqlStorageOptions>>();
        optionsAccessor.Should().NotBeNull();
        optionsAccessor!.Value.SessionContextSettingName.Should().Be("app.custom_tenant_id");
        optionsAccessor.Value.CompanyContextSettingName.Should().Be("app.custom_company_id");
        optionsAccessor.Value.PlaneContextSettingName.Should().Be("app.custom_plane");
        optionsAccessor.Value.SessionContextIsLocal.Should().BeTrue();

        var store = provider.GetService<PostgreSqlIdempotencyStore>();
        store.Should().NotBeNull();
    }

    [Fact]
    public async Task PostgreSqlSessionContext_NullConnection_ThrowsArgumentNullException()
    {
        var context = new PostgreSqlSessionContext();
        await Assert.ThrowsAsync<ArgumentNullException>(() => context.SetSessionContextAsync(null!, "tenant-123").AsTask());
    }

    [Fact]
    public async Task PostgreSqlSessionContext_EmptyTenantId_ReturnsCompletedTaskWithoutExecuting()
    {
        var context = new PostgreSqlSessionContext();
        var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=test;Username=postgres;Password=postgres");
        var connection = dataSource.CreateConnection();

        // When tenantId is empty or whitespace, it must short-circuit without attempting to execute on the connection
        await context.SetSessionContextAsync(connection, "");
        await context.SetSessionContextAsync(connection, "   ");
    }

    [Fact]
    public void PostgreSqlIdempotencyStore_With_TransactionLocalOptions_InitializesCorrectly()
    {
        var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=test;Username=postgres;Password=postgres");
        var options = new PostgreSqlStorageOptions
        {
            CommandTimeout = TimeSpan.FromSeconds(15),
            EnableSessionContextPropagation = true,
            SessionContextSettingName = "app.current_tenant_id",
            CompanyContextSettingName = "app.current_company_id",
            PlaneContextSettingName = "app.current_plane",
            SessionContextIsLocal = true
        };
        var recordingContext = new RecordingPostgreSqlSessionContext();

        var store = new PostgreSqlIdempotencyStore(dataSource, options, recordingContext);
        store.Should().NotBeNull();
    }
}
