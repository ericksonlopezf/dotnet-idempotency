// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading.Tasks;
using EricksonLopez.Idempotency.Sqlite;
using Microsoft.Data.Sqlite;

namespace EricksonLopez.Idempotency.E2ETests.Harness;

public static class SqliteHarness
{
    public static async Task<(string ConnectionString, SqliteConnection MasterConnection)> CreateDatabaseAsync()
    {
        var connectionString = $"Data Source=file:memdb_e2e_{Guid.NewGuid():N}?mode=memory&cache=shared";
        var master = new SqliteConnection(connectionString);
        await master.OpenAsync();

        using var cmd = master.CreateCommand();
        cmd.CommandText = SqliteScripts.CreateTableScript;
        await cmd.ExecuteNonQueryAsync();

        return (connectionString, master);
    }
}
