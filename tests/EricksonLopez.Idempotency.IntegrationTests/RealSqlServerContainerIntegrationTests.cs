// Copyright © Erickson Lopez. MIT License.
using System.Threading.Tasks;
using EricksonLopez.Idempotency.SqlServer;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;
using Xunit;

namespace EricksonLopez.Idempotency.IntegrationTests;

[Trait("Category", "DockerIntegration")]
public sealed class RealSqlServerContainerIntegrationTests : IAsyncLifetime
{
    private MsSqlContainer? _container;
    private string _connectionString = string.Empty;

    public async Task InitializeAsync()
    {
        _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
        await _container.StartAsync();
        _connectionString = _container.GetConnectionString();

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = SqlServerScripts.CreateTableScript;
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    [Fact]
    public async Task SqlServerStore_CoreAndConcurrencyContract_SatisfiesRealEngineInvariants()
    {
        var store = new SqlServerIdempotencyStore(_connectionString);
        await ContainerStoreContractVerifier.VerifyCoreAndConcurrencyContractAsync(store);
    }

    [Fact]
    public async Task SqlServerStore_TransactionalOutbox_AtomicallyCommitsAndRollsBack()
    {
        var store = new SqlServerIdempotencyStore(_connectionString);
        await ContainerStoreContractVerifier.VerifyTransactionalOutboxContractAsync(
            store,
            async ct =>
            {
                var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync(ct);
                return conn;
            });
    }
}
