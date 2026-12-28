// Copyright © Erickson Lopez. MIT License.
using System.Threading.Tasks;
using EricksonLopez.Idempotency.MySql;
using MySqlConnector;
using Testcontainers.MySql;
using Xunit;

namespace EricksonLopez.Idempotency.IntegrationTests;

[Trait("Category", "DockerIntegration")]
public sealed class RealMySqlContainerIntegrationTests : IAsyncLifetime
{
    private MySqlContainer? _container;
    private string _connectionString = string.Empty;

    public async Task InitializeAsync()
    {
        _container = new MySqlBuilder("mysql:8.0").Build();
        await _container.StartAsync();
        _connectionString = _container.GetConnectionString();

        await using var dataSource = new MySqlDataSource(_connectionString);
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = MySqlScripts.CreateTableScript;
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
    public async Task MySqlStore_CoreAndConcurrencyContract_SatisfiesRealEngineInvariants()
    {
        await using var dataSource = new MySqlDataSource(_connectionString);
        var store = new MySqlIdempotencyStore(dataSource);
        await ContainerStoreContractVerifier.VerifyCoreAndConcurrencyContractAsync(store);
    }

    [Fact]
    public async Task MySqlStore_TransactionalOutbox_AtomicallyCommitsAndRollsBack()
    {
        await using var dataSource = new MySqlDataSource(_connectionString);
        var store = new MySqlIdempotencyStore(dataSource);
        await ContainerStoreContractVerifier.VerifyTransactionalOutboxContractAsync(
            store,
            async ct => await dataSource.OpenConnectionAsync(ct));
    }
}
