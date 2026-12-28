// Copyright © Erickson Lopez. MIT License.
using System;
using EricksonLopez.Idempotency;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EricksonLopez.Idempotency.MySql;

/// <summary>
/// Provides extension methods for <see cref="IServiceCollection"/> to register MySQL idempotency persistence store.
/// </summary>
public static class MySqlServiceCollectionExtensions
{
    /// <summary>
    /// Registers the MySQL implementation of <see cref="IIdempotencyStore"/> and <see cref="ITransactionalIdempotencyStore"/>
    /// in the specified service collection.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection"/> to add the store to.</param>
    /// <returns>The same service collection instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddMySqlIdempotencyStore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(sp => new MySqlIdempotencyStore(
            sp.GetRequiredService<MySqlConnector.MySqlDataSource>(),
            sp.GetService<IdempotencyOptions>()));
        services.TryAddSingleton<IIdempotencyStore>(sp => sp.GetRequiredService<MySqlIdempotencyStore>());
        services.TryAddSingleton<ITransactionalIdempotencyStore>(sp => sp.GetRequiredService<MySqlIdempotencyStore>());
        return services;
    }
}
