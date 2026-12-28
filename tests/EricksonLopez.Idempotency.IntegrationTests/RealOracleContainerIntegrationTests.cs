// Copyright © Erickson Lopez. MIT License.
using System.Threading.Tasks;
using EricksonLopez.Idempotency.Oracle;
using Oracle.ManagedDataAccess.Client;
using Testcontainers.Oracle;
using Xunit;

namespace EricksonLopez.Idempotency.IntegrationTests;

[Trait("Category", "DockerIntegration")]
public sealed class RealOracleContainerIntegrationTests : IAsyncLifetime
{
    private OracleContainer? _container;
    private string _connectionString = string.Empty;

    public async Task InitializeAsync()
    {
        _container = new OracleBuilder("gvenzl/oracle-free:23-slim-faststart").Build();
        await _container.StartAsync();
        _connectionString = _container.GetConnectionString();

        await using var conn = new OracleConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = OracleScripts.CreateTableScript;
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
    public async Task OracleStore_CoreAndConcurrencyContract_SatisfiesRealEngineInvariants()
    {
        var store = new OracleIdempotencyStore(_connectionString);
        await ContainerStoreContractVerifier.VerifyCoreAndConcurrencyContractAsync(store);
    }

    [Fact]
    public async Task OracleStore_TransactionalOutbox_AtomicallyCommitsAndRollsBack()
    {
        var store = new OracleIdempotencyStore(_connectionString);
        await ContainerStoreContractVerifier.VerifyTransactionalOutboxContractAsync(
            store,
            async ct =>
            {
                var conn = new OracleConnection(_connectionString);
                await conn.OpenAsync(ct);
                return conn;
            });
    }
}
