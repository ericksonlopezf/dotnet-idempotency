// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading.Tasks;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using EricksonLopez.Idempotency.MariaDb;
using MySqlConnector;
using Xunit;

namespace EricksonLopez.Idempotency.IntegrationTests;

[Trait("Category", "DockerIntegration")]
public sealed class RealMariaDbContainerIntegrationTests : IAsyncLifetime
{
    private IContainer? _container;
    private string _connectionString = string.Empty;

    public async Task InitializeAsync()
    {
        _container = new ContainerBuilder("mariadb:10.11")
            .WithEnvironment("MARIADB_ROOT_PASSWORD", "mariadb")
            .WithEnvironment("MARIADB_DATABASE", "idempotency_db")
            .WithPortBinding(3306, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(3306))
            .Build();

        await _container.StartAsync();

        var hostPort = _container.GetMappedPublicPort(3306);
        _connectionString = $"Server={_container.Hostname};Port={hostPort};Database=idempotency_db;User ID=root;Password=mariadb;";

        // Wait briefly for MariaDB socket initialization after TCP port opens
        Exception? lastException = null;
        for (var attempt = 0; attempt < 30; attempt++)
        {
            try
            {
                await using var probe = new MySqlConnection(_connectionString);
                await probe.OpenAsync();
                await using var cmd = probe.CreateCommand();
                cmd.CommandText = MariaDbScripts.CreateTableScript;
                await cmd.ExecuteNonQueryAsync();
                return;
            }
            catch (MySqlException ex)
            {
                lastException = ex;
                await Task.Delay(500);
            }
        }

        throw new InvalidOperationException("Failed to initialize MariaDB container schema.", lastException);
    }

    public async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    [Fact]
    public async Task MariaDbStore_CoreAndConcurrencyContract_SatisfiesRealEngineInvariants()
    {
        await using var dataSource = new MySqlDataSource(_connectionString);
        var store = new MariaDbIdempotencyStore(dataSource);
        await ContainerStoreContractVerifier.VerifyCoreAndConcurrencyContractAsync(store);
    }

    [Fact]
    public async Task MariaDbStore_TransactionalOutbox_AtomicallyCommitsAndRollsBack()
    {
        await using var dataSource = new MySqlDataSource(_connectionString);
        var store = new MariaDbIdempotencyStore(dataSource);
        await ContainerStoreContractVerifier.VerifyTransactionalOutboxContractAsync(
            store,
            async ct => await dataSource.OpenConnectionAsync(ct));
    }
}
