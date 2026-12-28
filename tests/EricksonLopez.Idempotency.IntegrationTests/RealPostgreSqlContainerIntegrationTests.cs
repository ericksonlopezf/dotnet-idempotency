// Copyright © Erickson Lopez. MIT License.
using System.Threading.Tasks;
using EricksonLopez.Idempotency.PostgreSql;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace EricksonLopez.Idempotency.IntegrationTests;

[Trait("Category", "DockerIntegration")]
public sealed class RealPostgreSqlContainerIntegrationTests : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    private NpgsqlDataSource? _dataSource;

    public async Task InitializeAsync()
    {
        _container = new PostgreSqlBuilder("postgres:17-alpine")
            .WithDatabase("idempotency_db")
            .WithUsername("postgres")
            .WithPassword("postgres")
            .Build();

        await _container.StartAsync();

        _dataSource = NpgsqlDataSource.Create(_container.GetConnectionString());
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = PostgreSqlScripts.CreateTableScript;
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
        }

        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    [Fact]
    public async Task PostgreSqlStore_CoreAndConcurrencyContract_SatisfiesRealEngineInvariants()
    {
        var store = new PostgreSqlIdempotencyStore(_dataSource!);
        await ContainerStoreContractVerifier.VerifyCoreAndConcurrencyContractAsync(store);
    }

    [Fact]
    public async Task PostgreSqlStore_TransactionalOutbox_AtomicallyCommitsAndRollsBack()
    {
        var store = new PostgreSqlIdempotencyStore(_dataSource!);
        await ContainerStoreContractVerifier.VerifyTransactionalOutboxContractAsync(
            store,
            async ct => await _dataSource!.OpenConnectionAsync(ct));
    }
}
